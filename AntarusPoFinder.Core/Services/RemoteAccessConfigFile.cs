using System.Text;
using System.Text.Json;

namespace AntarusPoFinder.Core.Services;

/// <summary>Разбор внешнего файла настроек удалённого доступа. Сначала ищем подписи полей,
/// затем пробуем порядок: rendezvous, relay, key, target ID, необязательный пароль.</summary>
public sealed record RemoteAccessConfigFile(
    string RendezvousServer,
    string RelayServer,
    string Key,
    string TargetId,
    string Password,
    string? Error)
{
    public bool Ok => Error is null;
    public const int MaxReasonableBytes = S3SecretsFile.MaxReasonableBytes;

    // Запись может попасть в диагностику — ключ и пароль печатать нельзя.
    public override string ToString() =>
        $"RemoteAccessConfigFile {{ RendezvousServer = {RendezvousServer}, RelayServer = {RelayServer}, " +
        $"Key = <скрыт>, TargetId = {TargetId}, Password = <скрыт>, Error = {Error} }}";

    private static RemoteAccessConfigFile Fail(string error) => new("", "", "", "", "", error);

    public static RemoteAccessConfigFile Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return Fail("Файл пустой.");
        if (Encoding.UTF8.GetByteCount(content) > MaxReasonableBytes)
            return Fail("Файл слишком большой для настроек удалённого доступа (не больше 1 МБ).");

        var text = content.TrimStart('\uFEFF').Trim();
        if (text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            return Fail("Это не текстовый файл. Нужен конфиг удалённого доступа: txt, env, csv или json.");

        var found = new Dictionary<Field, string>();
        if (!CollectFromJson(text, found))
        {
            CollectFromLines(text, found);
            CollectFromCsv(text, found);
            // Именованные поля не дополняем догадками: подпись может оказаться принята за значение.
            if (found.Count == 0) CollectByPosition(text, found);
        }

        if (Value(Field.Target).Length == 0)
            return Fail("В файле не найден RustDesk ID целевой машины. Укажите target_id или id; " +
                        "без подписей нужны сервер, relay, ключ и ID, затем необязательный пароль.");

        return new(Value(Field.Rendezvous), Value(Field.Relay), Value(Field.Key),
            Value(Field.Target), Value(Field.Password), null);

        string Value(Field field) => found.TryGetValue(field, out var value) ? value : "";
    }

    private enum Field { Rendezvous, Relay, Key, Target, Password }

    private static Field? FieldForName(string name)
    {
        var normalized = new string(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        if (normalized.StartsWith("rustdesk", StringComparison.Ordinal)) normalized = normalized[8..];
        return normalized switch
        {
            "rendezvous" or "rendezvousserver" or "customrendezvousserver" or "server" => Field.Rendezvous,
            "relay" or "relayserver" => Field.Relay,
            "key" or "publickey" => Field.Key,
            "id" or "target" or "targetid" or "machine" or "machineid" => Field.Target,
            "password" or "pass" or "pwd" or "targetpassword" => Field.Password,
            _ => null
        };
    }

    private static void Remember(Dictionary<Field, string> found, Field field, string value)
    {
        if (!found.ContainsKey(field)) found[field] = value.Trim();
    }

    private static bool CollectFromJson(string text, Dictionary<Field, string> found)
    {
        if (text.Length == 0 || text[0] is not ('{' or '[')) return false;
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            Walk(doc.RootElement);
            return true;
        }
        catch (JsonException) { return false; }

        void Walk(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    if (FieldForName(property.Name) is { } field &&
                        property.Value.ValueKind == JsonValueKind.String)
                        Remember(found, field, property.Value.GetString() ?? "");
                    else if (FieldForName(property.Name) == Field.Target &&
                             property.Value.ValueKind == JsonValueKind.Number)
                        Remember(found, Field.Target, property.Value.GetRawText());
                    else
                        Walk(property.Value);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (var item in element.EnumerateArray()) Walk(item);
        }
    }

    private static IEnumerable<string> Lines(string text) =>
        text.Split('\n').Select(l => l.Trim()).Where(l =>
            l.Length > 0 && !l.StartsWith('#') && !l.StartsWith("//") && !l.StartsWith(';'));

    private static void CollectFromLines(string text, Dictionary<Field, string> found)
    {
        foreach (var line in Lines(text))
        {
            var separator = line.IndexOfAny(new[] { '=', ':' });
            if (separator < 0 || FieldForName(line[..separator]) is not { } field) continue;
            Remember(found, field, CleanValue(line[(separator + 1)..]));
        }
    }

    private static string CleanValue(string value)
    {
        var trimmed = value.Trim().TrimEnd(',', ';').Trim();
        if (trimmed.Length >= 2 && trimmed[0] == trimmed[^1] && trimmed[0] is '"' or '\'')
            trimmed = trimmed[1..^1];
        return trimmed.Trim();
    }

    private static void CollectFromCsv(string text, Dictionary<Field, string> found)
    {
        var lines = Lines(text).ToArray();
        for (var i = 0; i < lines.Length - 1; i++)
        {
            var separator = lines[i].Contains(';') ? ';' : ',';
            var header = SplitCsv(lines[i], separator);
            if (header.Length < 2) continue;
            var fields = header.Select(FieldForName).ToArray();
            if (fields.All(f => f is null)) continue;

            var values = SplitCsv(lines[i + 1], separator);
            for (var column = 0; column < fields.Length && column < values.Length; column++)
                if (fields[column] is { } field) Remember(found, field, values[column]);
            return;
        }
    }

    private static string[] SplitCsv(string line, char separator)
    {
        var values = new List<string>();
        var value = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                {
                    value.Append('"');
                    i++;
                }
                else quoted = !quoted;
            }
            else if (c == separator && !quoted)
            {
                values.Add(value.ToString().Trim());
                value.Clear();
            }
            else value.Append(c);
        }
        values.Add(value.ToString().Trim());
        return values.ToArray();
    }

    private static void CollectByPosition(string text, Dictionary<Field, string> found)
    {
        var lines = Lines(text).ToArray();
        var values = lines.Length == 1
            ? lines[0].Contains(';') || lines[0].Contains(',')
                ? SplitCsv(lines[0], lines[0].Contains(';') ? ';' : ',')
                : lines[0].Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : lines.Select(CleanValue).ToArray();
        if (values.Length is not (4 or 5)) return;

        // Без подписей принимаем только похожие на серверы адреса и числовой RustDesk ID.
        if (!LooksLikeServer(values[0]) || !LooksLikeServer(values[1]) ||
            values[2].Length == 0 || values[2].Any(char.IsWhiteSpace) ||
            values[3].Length < 6 || !values[3].All(char.IsAsciiDigit)) return;

        Remember(found, Field.Rendezvous, values[0]);
        Remember(found, Field.Relay, values[1]);
        Remember(found, Field.Key, values[2]);
        Remember(found, Field.Target, values[3]);
        if (values.Length == 5) Remember(found, Field.Password, values[4]);
    }

    private static bool LooksLikeServer(string value) =>
        value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '[' or ']') &&
        (value.Contains('.') || value.Contains(':') || value.Equals("localhost", StringComparison.OrdinalIgnoreCase));
}
