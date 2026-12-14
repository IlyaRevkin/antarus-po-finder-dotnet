using System;
using System.Text;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace AntarusPoFinder.Core.Services;

/// <summary>Постоянный адрес файла прошивки; QR инструкции остаётся отдельным.</summary>
public static class FirmwareBinaryQr
{
    internal static readonly byte[] Placeholder = Encoding.UTF8.GetBytes("Finder firmware placeholder v1\nПрошивка пока не опубликована. Попробуйте позже.\n");
    public sealed record Address(string Key, string Url);
    public sealed record StoredObject(string Revision, bool IsPlaceholder);
    public enum Result { Created, ReplacedPlaceholder, AlreadyExists, Conflict, Unavailable }

    /// <summary>Отдельный ID для тестовой копии, когда исходная запись не подтверждена.
    /// Не является идентификатором рабочей прошивки и не переносится в общую базу.</summary>
    public static string SandboxId(string root, string folder, bool isOpc, string execution, string config)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(folder))
            throw new ArgumentException("Не указан путь тестовой версии.");
        var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var folderPath = Path.GetFullPath(folder);
        var relative = Path.GetRelativePath(rootPath, folderPath);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Версия находится вне тестовой папки.");
        var identity = string.Join("\n", "finder-sandbox-firmware-v1", relative.Replace('\\', '/').Normalize().ToUpperInvariant(),
            isOpc ? "opc" : "firmware", (execution ?? "").Trim().Normalize().ToUpperInvariant(),
            (config ?? "").Trim().Normalize().ToUpperInvariant());
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return new Guid(hash.AsSpan(0, 16)).ToString();
    }

    /// <summary>Атомарные операции хранилища. Создание не перезаписывает существующий объект;
    /// замена допускается только при совпадении версии прочитанной заглушки.</summary>
    public interface IStore
    {
        Task<StoredObject?> ReadAsync(string key, CancellationToken ct);
        Task<bool> CreateIfMissingAsync(string key, byte[] bytes, string contentType, CancellationToken ct);
        Task<bool> ReplaceIfRevisionAsync(string key, string revision, byte[] bytes, string contentType, CancellationToken ct);
    }

    public interface IFileStore : IStore
    {
        Task<bool> ReplaceFileIfRevisionAsync(string key, string revision, string localPath,
            string sha256Hex, string downloadName, string contentType, CancellationToken ct);
    }

    /// <summary>SyncId привязан к конкретной записи и одинаков на разных машинах; номер версии,
    /// путь и имя файла могут измениться. ОПЦ использует тот же механизм с собственным SyncId.</summary>
    public static Address ForVersion(S3Settings settings, string syncId)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!Guid.TryParse(syncId, out var id) || id == Guid.Empty)
            throw new ArgumentException("У версии нет постоянного идентификатора.", nameof(syncId));
        if (!Uri.TryCreate(settings.WebUrl, UriKind.Absolute, out var web) ||
            (web.Scheme != Uri.UriSchemeHttps && web.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException("Не задан публичный адрес хранилища.", nameof(settings));
        var key = settings.KeyFor($"firmware-files/{id:N}/download");
        return new Address(key, S3Client.PublicUrl(settings, key));
    }

    /// <summary>Создаёт заглушку, только если объекта ещё нет. Не подменяет настоящую прошивку.</summary>
    public static async Task<Result> EnsurePlaceholderAsync(IStore store, Address address, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(address);
        var current = await store.ReadAsync(address.Key, ct).ConfigureAwait(false);
        if (current is not null) return Result.AlreadyExists;
        return await store.CreateIfMissingAsync(address.Key, Placeholder, "text/plain", ct).ConfigureAwait(false)
            ? Result.Created : Result.Conflict;
    }

    /// <summary>Заменяет исключительно проверенную заглушку. Существующую прошивку или объект,
    /// изменившийся после чтения, не перезаписывает.</summary>
    public static async Task<Result> PublishAsync(IStore store, Address address, byte[] firmware,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(firmware);
        if (firmware.Length == 0) throw new ArgumentException("Файл прошивки пуст.", nameof(firmware));
        var current = await store.ReadAsync(address.Key, ct).ConfigureAwait(false);
        if (current is null) return Result.Unavailable;
        if (!current.IsPlaceholder || string.IsNullOrWhiteSpace(current.Revision)) return Result.AlreadyExists;
        return await store.ReplaceIfRevisionAsync(address.Key, current.Revision, firmware,
            "application/octet-stream", ct).ConfigureAwait(false)
            ? Result.ReplacedPlaceholder : Result.Conflict;
    }
}
