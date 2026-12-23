using System;
using System.Text.Json.Serialization;

namespace AntarusPoFinder.Contracts;

public sealed class Request
{
    public const int CurrentSchemaVersion = 1;

    [JsonPropertyName("schema_version")] public int SchemaVersion { get; }
    [JsonPropertyName("request_id")] public string RequestId { get; }
    [JsonPropertyName("method")] public string Method { get; }

    [JsonConstructor]
    public Request(string requestId, string method, int schemaVersion = CurrentSchemaVersion)
    {
        RequestId = ContractValue.Identifier(requestId);
        Method = ContractValue.Identifier(method);
        SchemaVersion = schemaVersion;
    }
}

public sealed class ResponseError
{
    [JsonPropertyName("code")] public string Code { get; }
    [JsonPropertyName("message")] public string Message { get; }

    [JsonConstructor]
    public ResponseError(string code, string message)
    {
        Code = ContractValue.Identifier(code);
        // Текст готовит отправитель. Сырое сообщение исключения может раскрыть локальный путь.
        Message = message ?? throw new ArgumentNullException(nameof(message));
    }
}

// Для отсутствующей ветки нужен null. У значимого типа default мог бы
// оказаться корректным результатом, например нулевой ревизией.
public sealed class Response<TResult> where TResult : class
{
    [JsonPropertyName("schema_version")] public int SchemaVersion { get; }
    [JsonPropertyName("request_id")] public string RequestId { get; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("result")] public TResult? Result { get; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("error")] public ResponseError? Error { get; }

    [JsonConstructor]
    public Response(string requestId, TResult? result = null, ResponseError? error = null,
        int schemaVersion = Request.CurrentSchemaVersion)
    {
        if ((result is null) == (error is null))
            throw new ArgumentException("В ответе должен быть либо результат, либо ошибка.");

        RequestId = ContractValue.Identifier(requestId);
        SchemaVersion = schemaVersion;
        Result = result;
        Error = error;
    }

    public Response(Request request, TResult? result = null, ResponseError? error = null)
        : this(request.RequestId, result, error, request.SchemaVersion) { }
}
