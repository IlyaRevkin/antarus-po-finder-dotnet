using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http.Headers;
using System.Collections.Generic;
using AntarusPoFinder.Core.Infrastructure;

namespace AntarusPoFinder.Core.Services;

/// <summary>Условная запись постоянного файла прошивки в S3. Не перезаписывает неизвестные данные.</summary>
public sealed class FirmwareBinaryQrS3Store : FirmwareBinaryQr.IFileStore
{
    private static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromHours(1) };
    private readonly S3Settings _settings;
    private readonly HttpClient _http;
    public FirmwareBinaryQrS3Store(S3Settings settings, HttpClient? http = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _http = http ?? Shared;
    }

    private void Check(string key)
    {
        if (!_settings.CanPublish) throw new InvalidOperationException("S3 не настроен для публикации.");
        var prefix = _settings.KeyFor("firmware-files").TrimEnd('/') + "/";
        if (string.IsNullOrEmpty(key) || !key.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidOperationException("Объект вне хранилища файлов прошивок.");
        var sandbox = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX") == "1";
        if (!S3Client.SandboxWriteAllowed(_settings, key, sandbox))
            throw new InvalidOperationException("Объект вне тестового префикса.");
    }

    public async Task<FirmwareBinaryQr.StoredObject?> ReadAsync(string key, CancellationToken ct)
    {
        Check(key);
        using var request = S3Client.BuildRequest(_settings, HttpMethod.Get, key, Array.Empty<byte>(), null, DateTimeOffset.UtcNow);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var revision = response.Headers.ETag?.ToString() ?? "";
        var length = response.Content.Headers.ContentLength;
        if (length != FirmwareBinaryQr.Placeholder.Length || revision.Length == 0)
            return new FirmwareBinaryQr.StoredObject(revision, false);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return new FirmwareBinaryQr.StoredObject(revision, bytes.SequenceEqual(FirmwareBinaryQr.Placeholder));
    }

    public Task<bool> CreateIfMissingAsync(string key, byte[] bytes, string contentType, CancellationToken ct) =>
        ConditionalPut(key, bytes, contentType, "If-None-Match", "*", ct);

    public Task<bool> ReplaceIfRevisionAsync(string key, string revision, byte[] bytes, string contentType, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(revision)) throw new ArgumentException("Не указан ETag заглушки.", nameof(revision));
        // Timeweb требует ETag без кавычек, хотя возвращает его с кавычками. Для других S3
        // сохраняем стандартное значение; повторять после 412 нельзя — объект мог измениться.
        if (Uri.TryCreate(_settings.Endpoint, UriKind.Absolute, out var endpoint) &&
            endpoint.Host.Equals("s3.twcstorage.ru", StringComparison.OrdinalIgnoreCase))
            revision = revision.Trim('"');
        return ConditionalPut(key, bytes, contentType, "If-Match", revision, ct);
    }

    private async Task<bool> ConditionalPut(string key, byte[] bytes, string contentType, string header, string condition, CancellationToken ct)
    {
        Check(key);
        using var request = S3Client.BuildRequest(_settings, HttpMethod.Put, key, bytes, contentType, DateTimeOffset.UtcNow);
        if (!request.Headers.TryAddWithoutValidation(header, condition)) throw new InvalidOperationException("Не удалось задать условие записи.");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PreconditionFailed || response.StatusCode == HttpStatusCode.Conflict) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    public async Task<bool> ReplaceFileIfRevisionAsync(string key, string revision, string localPath,
        string sha256Hex, string downloadName, string contentType, CancellationToken ct)
    {
        Check(key);
        if (string.IsNullOrWhiteSpace(revision) || sha256Hex.Length != 64 || !sha256Hex.All(Uri.IsHexDigit))
            throw new ArgumentException("Не задан ETag или SHA-256 файла.");
        var when = DateTimeOffset.UtcNow;
        var endpoint = new Uri(_settings.Endpoint.TrimEnd('/'));
        var canonicalPath = AwsV4Signer.CanonicalPath($"{_settings.Bucket}/{key}");
        var amzDate = AwsV4Signer.AmzDate(when);
        var headers = new Dictionary<string, string> {
            ["host"] = endpoint.IsDefaultPort ? endpoint.Host : $"{endpoint.Host}:{endpoint.Port}",
            ["x-amz-content-sha256"] = sha256Hex.ToLowerInvariant(), ["x-amz-date"] = amzDate };
        var canonical = AwsV4Signer.CanonicalRequest("PUT", canonicalPath, "", headers, sha256Hex.ToLowerInvariant());
        using var request = new HttpRequestMessage(HttpMethod.Put, endpoint.GetLeftPart(UriPartial.Authority) + canonicalPath);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", sha256Hex.ToLowerInvariant());
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("Authorization", AwsV4Signer.AuthorizationHeader(_settings.AccessKey,
            _settings.SecretKey, when, _settings.Region, "s3", headers, canonical));
        if (endpoint.Host.Equals("s3.twcstorage.ru", StringComparison.OrdinalIgnoreCase)) revision = revision.Trim('"');
        request.Headers.TryAddWithoutValidation("If-Match", revision);
        var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
        request.Content = new StreamContent(stream, 131072);
        request.Content.Headers.ContentLength = stream.Length;
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        request.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = downloadName };
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PreconditionFailed || response.StatusCode == HttpStatusCode.Conflict) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }
}
