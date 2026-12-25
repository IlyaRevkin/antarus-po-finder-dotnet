using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AntarusPoFinder.Core.Services;

/// <summary>Коды ошибок служб платформы — общие для каталога, Лоадера и всех, кто подключится
/// позже. Прежде это звалось «кодами каталога», потому что служба была одна; имя исправлено,
/// когда их стало больше. Код — машинный, по нему внешняя сторона и принимает решение;
/// сообщение — человеку в журнал. Ни в коде, ни в сообщении не бывает ни путей, ни содержимого
/// настроек: ответ уходит наружу, в чужую программу.</summary>
public static class ServiceErrorCode
{
    public const string BadJson = "bad_json";
    public const string BadRequest = "bad_request";
    public const string UnsupportedSchema = "unsupported_schema";
    public const string UnknownMethod = "unknown_method";
    public const string PathRejected = "path_rejected";
    public const string NotFound = "not_found";
    public const string FilesUnavailable = "files_unavailable";
    public const string VerifyFailed = "verify_failed";

    /// <summary>Просьба законная, но отвечать на неё таким объёмом нельзя. Отдельно от
    /// <see cref="BadRequest"/>: запрос правильный, и повторять его в другом виде бессмысленно —
    /// файл надо брать другим способом.</summary>
    public const string TooLarge = "too_large";
    public const string Internal = "internal_error";
}

/// <summary>Отказ с кодом. Бросается там, где отвечать частично нельзя (см.
/// <see cref="ServiceProtocol"/>), и превращается в <c>error</c> ответа одним местом.</summary>
public sealed class CatalogException : Exception
{
    public CatalogException(string code, string message) : base(message) => Code = code;
    public string Code { get; }
}

/// <summary>Разобранный запрос. <see cref="Params"/> — сырой элемент: параметры у каждого метода
/// свои, и разбирать их должен метод, а не общий разбор строки.</summary>
public sealed record CatalogRequest(int SchemaVersion, string RequestId, string Method, JsonElement Params);

/// <summary>Протокол каталога: одна входная строка — один запрос JSON, одна выходная — один ответ
/// (JSON Lines, UTF-8). Конец входного потока завершает процесс.
///
/// Манера взята у <c>SegneticsLoaderBackend</c>, и главное в ней — <b>политика «непонятое — не
/// успех»</b>. Неизвестная схема, неизвестный метод, битый JSON, лишний параметр, поле с путём — это
/// ЯВНАЯ ошибка с кодом, а не частичный ответ и не молчаливое игнорирование. Молча проглоченный
/// запрос выглядит снаружи как «в каталоге этого нет» — то есть враньё, которое никто не заметит.
///
/// Ошибка одного запроса не роняет процесс: следующая строка обрабатывается как обычно. Это и есть
/// разница между «у Лаб не прочиталась одна прошивка» и «интеграция отвалилась целиком».</summary>
public static class ServiceProtocol
{
    /// <summary>Версия схемы. Растёт, когда меняется СМЫСЛ полей; добавление нового поля в ответ
    /// версию не меняет — читающая сторона обязана игнорировать незнакомые поля ответа.</summary>
    public const int SchemaVersion = 1;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Кириллица в ответе остаётся кириллицей: ответы читают глазами в журнале, а \u0418\u0441…
        // читать невозможно. Экранирование по умолчанию нужно для HTML, а здесь его нет.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Имена полей, встретив которые во входе мы запрос отклоняем. Путей в запросах нет
    /// ВООБЩЕ: корень задаётся один раз при запуске (<c>--root</c>), и любой путь снаружи — это уже
    /// не «каталог прошивок», а «прочитай мне файл по этому адресу».</summary>
    private static readonly string[] PathLikeNames =
    {
        "path", "paths", "dir", "dirs", "directory", "folder", "folders", "root", "rootpath",
        "diskpath", "localpath", "sourcepath", "filepath", "fullpath", "cwd", "basedir",
    };

    public static string Error(string requestId, string code, string message) =>
        JsonSerializer.Serialize(new CatalogResponse(SchemaVersion, requestId, null,
            new CatalogErrorBody(code, message)), Json);

    public static string Result(string requestId, object result) =>
        JsonSerializer.Serialize(new CatalogResponse(SchemaVersion, requestId, result, null), Json);

    /// <summary>Разбор входной строки. Возвращает запрос либо готовую строку отказа — в таком
    /// порядке, чтобы <c>requestId</c> был известен раньше всех прочих проверок: отказ без него
    /// невозможно сопоставить с запросом, а именно отказы и разбирают потом по журналу.</summary>
    public static bool TryParse(string line, out CatalogRequest request, out string errorLine)
    {
        request = null!;
        errorLine = "";
        JsonDocument document;
        try
        {
            // BOM в начале строки — обычное дело, когда другую сторону писали на Windows.
            document = JsonDocument.Parse(line.TrimStart('\uFEFF'));
        }
        catch (JsonException)
        {
            errorLine = Error("", ServiceErrorCode.BadJson, "Строка не является корректным JSON.");
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errorLine = Error("", ServiceErrorCode.BadRequest, "Запрос должен быть объектом JSON.");
                return false;
            }

            if (!TryString(root, "requestId", out var requestId) || requestId.Length == 0)
            {
                errorLine = Error("", ServiceErrorCode.BadRequest, "Нет обязательного поля requestId.");
                return false;
            }

            if (!root.TryGetProperty("schemaVersion", out var schema) ||
                schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var schemaVersion))
            {
                errorLine = Error(requestId, ServiceErrorCode.BadRequest, "Нет обязательного поля schemaVersion.");
                return false;
            }
            if (schemaVersion != SchemaVersion)
            {
                errorLine = Error(requestId, ServiceErrorCode.UnsupportedSchema,
                    $"Поддерживается только schemaVersion {SchemaVersion}.");
                return false;
            }

            if (FindPathLike(root) is { } offending)
            {
                errorLine = Error(requestId, ServiceErrorCode.PathRejected,
                    $"Пути в запросах не принимаются (поле «{offending}»).");
                return false;
            }

            if (!TryString(root, "method", out var method) || method.Length == 0)
            {
                errorLine = Error(requestId, ServiceErrorCode.BadRequest, "Нет обязательного поля method.");
                return false;
            }

            var parameters = root.TryGetProperty("params", out var p) ? p.Clone() : default;
            if (parameters.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
            {
                errorLine = Error(requestId, ServiceErrorCode.BadRequest, "Поле params должно быть объектом.");
                return false;
            }

            request = new CatalogRequest(schemaVersion, requestId, method, parameters);
            return true;
        }
    }

    /// <summary>Поле с путём где угодно в запросе — по ИМЕНИ поля и по ВИДУ значения. Имени мало:
    /// назвать поле <c>name</c> и положить в него <c>Z:\Software\…</c> ничего не стоит. Вида
    /// значения мало тоже: пустая строка в поле <c>diskPath</c> — всё равно попытка говорить с нами
    /// о путях, и отвечать на неё надо отказом, а не молчанием.</summary>
    public static string? FindPathLike(JsonElement element, string name = "")
    {
        if (name.Length > 0 && PathLikeNames.Contains(name.ToLowerInvariant())) return name;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                    if (FindPathLike(property.Value, property.Name) is { } found) return found;
                return null;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (FindPathLike(item, name) is { } found) return found;
                return null;
            case JsonValueKind.String:
                return LooksLikePath(element.GetString()) ? (name.Length > 0 ? name : "значение") : null;
            default:
                return null;
        }
    }

    /// <summary>Значение выглядит путём: диск с двоеточием, UNC-шара, абсолютный путь со слэша или
    /// выход наверх. Имя файла с разделителем внутри сюда же: имена в манифесте разделителей не
    /// содержат вовсе (см. <see cref="CatalogFiles"/>), поэтому такое значение пришло не от нас.</summary>
    public static bool LooksLikePath(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (value.Contains('\\') || value.StartsWith('/')) return true;
        if (value.Length >= 2 && char.IsLetter(value[0]) && value[1] == ':') return true;
        return value.Contains("../", StringComparison.Ordinal);
    }

    public static bool TryString(JsonElement element, string name, out string value)
    {
        value = "";
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var property)) return false;
        if (property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString() ?? "";
        return true;
    }

    /// <summary>Лишний параметр — ошибка, а не «игнорируем незнакомое». Опечатка в имени фильтра
    /// иначе возвращала бы ПОЛНЫЙ список молча, и внешняя сторона считала бы, что отфильтровала.</summary>
    public static void RejectUnknownParams(JsonElement parameters, params string[] allowed)
    {
        if (parameters.ValueKind != JsonValueKind.Object) return;
        foreach (var property in parameters.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
                throw new CatalogException(ServiceErrorCode.BadRequest,
                    $"Неизвестный параметр «{property.Name}».");
    }

    private sealed record CatalogResponse(
        [property: JsonPropertyOrder(0)] int SchemaVersion,
        [property: JsonPropertyOrder(1)] string RequestId,
        [property: JsonPropertyOrder(2)] object? Result,
        [property: JsonPropertyOrder(3)] CatalogErrorBody? Error);

    private sealed record CatalogErrorBody(string Code, string Message);
}
