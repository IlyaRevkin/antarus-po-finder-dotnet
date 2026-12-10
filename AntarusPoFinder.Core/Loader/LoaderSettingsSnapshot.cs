using System.Text.Json;
using System.Text.Json.Nodes;

namespace AntarusPoFinder.Core.Loader;

/// <summary>Содержимое именно прочитанного settings.json, а не повторное чтение после заливки.
/// Сохраняем всю структуру. Значения раскрываем только для режима подключения (строка либо
/// проверенная галочка UseUsbConnection); остальные
/// скаляры и целые секции учётных данных скрыты, в том числе в массивах и неизвестных схемах.</summary>
public sealed record LoaderSettingsSnapshot(
    string Path, JsonNode? Content, IReadOnlyList<LoaderModeField> ModeFields, string? Error = null)
{
    public string Stage { get; init; } = "";
    private const string Redacted = "[REDACTED]";

    internal static bool IsSensitiveName(string key)
    {
        var name = LoaderConnectionSettings.NormalizeName(key);
        return name is "user" or "username" or "login" or "key" or "auth" or "pwd" or "pass" or "sshuser"
            || new[] { "password", "passwd", "passphrase", "secret", "token", "credential",
                "privatekey", "publickey", "apikey", "accesskey", "authorization", "authentication", "username", "login" }
                .Any(name.Contains);
    }

    internal static LoaderSettingsSnapshot Unavailable(string path, string error) =>
        new(path, null, Array.Empty<LoaderModeField>(), error);

    internal static LoaderSettingsSnapshot FromParsed(string path, JsonNode? root)
    {
        var fields = new List<LoaderModeField>();
        var content = Sanitize(root, "$", fields);
        return new(path, content, fields);
    }

    private static JsonNode? Sanitize(JsonNode? node, string path, List<LoaderModeField> fields)
    {
        if (node is JsonObject obj)
        {
            var clean = new JsonObject();
            foreach (var (key, value) in obj)
            {
                // Никогда не разбираем секреты как режим, даже если пароль случайно равен "usb".
                if (IsSensitiveName(key))
                {
                    clean[key] = Redacted;
                    continue;
                }
                var fieldPath = path + "[" + JsonSerializer.Serialize(key) + "]";
                if (LoaderConnectionSettings.IsUsbModeField(obj, key)
                    && value is JsonValue flag && flag.TryGetValue<bool>(out var usb))
                {
                    fields.Add(new(fieldPath, key, value.GetValueKind().ToString(), value.ToJsonString(), true));
                    clean[key] = usb;
                    continue;
                }
                var named = LoaderConnectionSettings.IsModeField(obj, key);
                var raw = value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
                var mode = LoaderConnectionSettings.ParseMode(raw);
                var recognizedValue = mode != PlcConnectionMode.Unspecified;
                if (named || recognizedValue)
                {
                    var safeValue = recognizedValue ? raw
                        : named && value?.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False
                            ? value.ToJsonString() : Redacted;
                    fields.Add(new(fieldPath, key, value?.GetValueKind().ToString() ?? "Null", safeValue,
                        named && value is JsonValue && (recognizedValue ||
                            (raw is not null && string.IsNullOrWhiteSpace(raw) && LoaderConnectionSettings.CanWriteEmptyMode(key)))));
                }
                clean[key] = recognizedValue ? JsonValue.Create(raw) : Sanitize(value, fieldPath, fields);
            }
            return clean;
        }
        if (node is JsonArray array)
        {
            var clean = new JsonArray();
            for (var i = 0; i < array.Count; i++)
                clean.Add(Sanitize(array[i], $"{path}[{i}]", fields));
            return clean;
        }
        return node is null ? null : JsonValue.Create(Redacted);
    }
}

/// <summary>Известные поля режима и кандидаты с узнаваемым значением, включая неизвестные имена.
/// Writable=false не даёт оснований менять файл, но позволяет разобрать схему по журналу.</summary>
public sealed record LoaderModeField(string Path, string Name, string ValueKind, string? Value, bool Writable);
