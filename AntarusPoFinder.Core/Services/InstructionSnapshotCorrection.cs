using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AntarusPoFinder.Core.Services;

/// <summary>Исправление ранее напечатанной ссылки. Сначала сохраняется и сверяется отдельный
/// снимок прежних байтов, затем исходный адрес изменяется только при совпадении ETag.</summary>
public static class InstructionSnapshotCorrection
{
    public sealed record ObjectValue(byte[] Bytes, string Revision);
    public sealed record Outcome(bool Ok, string? Error, string? BackupKey, bool BackupVerified = false);
    public interface IStore
    {
        Task<ObjectValue?> ReadAsync(string key, CancellationToken ct);
        Task<bool> CreateAsync(string key, byte[] bytes, CancellationToken ct);
        Task<bool> ReplaceAsync(string key, string revision, byte[] bytes, CancellationToken ct);
    }

    public static string? KeyForPublicUrl(S3Settings settings, string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var root = S3Client.PublicUrl(settings, "");
        if (!url.StartsWith(root, StringComparison.Ordinal)) return null;
        try
        {
            var key = string.Join("/", url[root.Length..].Split('/').Select(Uri.UnescapeDataString));
            if (key.Split('/').Any(part => string.IsNullOrEmpty(part) || part == "." || part == "..")) return null;
            if (!S3Client.SandboxWriteAllowed(settings, key, true)) return null;
            return string.Equals(S3Client.PublicUrl(settings, key), url, StringComparison.Ordinal) ? key : null;
        }
        catch (UriFormatException) { return null; }
    }

    public static async Task<Outcome> CorrectAsync(IStore store, string key, byte[] replacement, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (string.IsNullOrWhiteSpace(key) || replacement is null || replacement.Length < 5 ||
            !replacement.AsSpan(0, 5).SequenceEqual("%PDF-"u8)) return new(false, "Выберите корректный PDF.", null);
        string? backup = null;
        var backupVerified = false;
        try
        {
            var old = await store.ReadAsync(key, ct).ConfigureAwait(false);
            if (old is null || string.IsNullOrWhiteSpace(old.Revision)) return new(false, "Нет исходного объекта или его ETag.", null);
            if (old.Bytes.Length < 5 || !old.Bytes.AsSpan(0, 5).SequenceEqual("%PDF-"u8)) return new(false, "По старой ссылке лежит не PDF; объект не изменён.", null);
            if (old.Bytes.SequenceEqual(replacement)) return new(true, null, null);
            backup = key + ".history/" + DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", System.Globalization.CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N") + ".pdf";
            if (!await store.CreateAsync(backup, old.Bytes, ct).ConfigureAwait(false)) return new(false, "Не удалось создать отдельный снимок.", null);
            var saved = await store.ReadAsync(backup, ct).ConfigureAwait(false);
            if (saved is null || !saved.Bytes.SequenceEqual(old.Bytes)) return new(false, "Снимок не прошёл проверку; исходная ссылка не изменена.", backup);
            backupVerified = true;
            if (!await store.ReplaceAsync(key, old.Revision, replacement, ct).ConfigureAwait(false))
                return new(false, "Документ изменился одновременно; исходная ссылка не перезаписана.", backup, true);
            var check = await store.ReadAsync(key, ct).ConfigureAwait(false);
            if (check is null || !check.Bytes.SequenceEqual(replacement)) return new(false, "Запись выполнена, но повторное чтение не подтвердило новые данные; проверьте ссылку.", backup, true);
            return new(true, null, backup, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new(false, ex.Message, backup, backupVerified); }
    }

    /// <summary>Пока используется исключительно для отдельного тестового префикса new.</summary>
    public sealed class SandboxS3Store : IStore
    {
        private readonly S3Settings _settings;
        private readonly HttpClient _http;
        public SandboxS3Store(S3Settings settings, HttpClient? http = null) { _settings = settings; _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) }; }
        private void Check(string key)
        {
            if (Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX") != "1" || !S3Client.SandboxWriteAllowed(_settings, key, true))
                throw new InvalidOperationException("Исправление доступно только внутри тестового префикса new.");
        }
        public async Task<ObjectValue?> ReadAsync(string key, CancellationToken ct)
        {
            Check(key);
            using var request = S3Client.BuildRequest(_settings, HttpMethod.Get, key, Array.Empty<byte>(), null, DateTimeOffset.UtcNow);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            return new(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false), response.Headers.ETag?.ToString() ?? "");
        }
        public Task<bool> CreateAsync(string key, byte[] bytes, CancellationToken ct) => PutAsync(key, bytes, "If-None-Match", "*", ct);
        public Task<bool> ReplaceAsync(string key, string revision, byte[] bytes, CancellationToken ct)
        {
            if (Uri.TryCreate(_settings.Endpoint, UriKind.Absolute, out var endpoint) && endpoint.Host.Equals("s3.twcstorage.ru", StringComparison.OrdinalIgnoreCase)) revision = revision.Trim('"');
            return PutAsync(key, bytes, "If-Match", revision, ct);
        }
        private async Task<bool> PutAsync(string key, byte[] bytes, string header, string condition, CancellationToken ct)
        {
            Check(key);
            using var request = S3Client.BuildRequest(_settings, HttpMethod.Put, key, bytes, "application/pdf", DateTimeOffset.UtcNow);
            if (!request.Headers.TryAddWithoutValidation(header, condition)) throw new InvalidOperationException("Не удалось задать условие записи.");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict) return false;
            response.EnsureSuccessStatusCode();
            return true;
        }
    }
}
