using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

/// <summary>Снимок файла или ZIP проекта для потоковой отправки. Не меняет исходное дерево.</summary>
public sealed class FirmwareBinaryQrPayload : IDisposable
{
    // Условный одночастный PUT ограничен S3 пятью гигабайтами. Multipart пока не реализован.
    public const long MaxSinglePutBytes = 5L * 1024 * 1024 * 1024;
    public string PathName { get; }
    public string DownloadName { get; }
    public string ContentType { get; }
    public string Md5 { get; }
    public string Sha256 { get; }

    private FirmwareBinaryQrPayload(string path, string name, string contentType, string md5, string sha256)
    { PathName = path; DownloadName = name; ContentType = contentType; Md5 = md5; Sha256 = sha256; }

    public static async Task<FirmwareBinaryQrPayload?> PrepareAsync(FwVersionRecord version, string testPo, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(version.Filename) || Path.IsPathRooted(version.Filename)) return null;
        var pieces = version.Filename.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (pieces.Length == 0 || pieces.Any(p => p is "." or ".." || p.Contains(':'))) return null;
        string? selected = null;
        string? project = null;
        foreach (var folder in VersionLayout.FirmwareFolders(version.DiskPath))
        {
            var candidate = FirmwareTestPath.ExistingPath(testPo, Path.Combine(folder, Path.Combine(pieces)));
            if (candidate is null) continue;
            if (Directory.Exists(candidate)) { selected = candidate; project = candidate; break; }
            if (File.Exists(candidate))
            {
                selected = candidate;
                if (pieces.Length > 1) project = FirmwareTestPath.ExistingPath(testPo, Path.Combine(folder, pieces[0]));
                break;
            }
        }
        if (selected is null) return null;
        if (project is not null && !Directory.Exists(project)) return null;
        var output = Path.Combine(Path.GetTempPath(), "finder-qr-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            if (project is not null) await CreateZipAsync(project, output, ct).ConfigureAwait(false);
            else
            {
                await using var input = new FileStream(selected, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
                if (input.Length > MaxSinglePutBytes) throw new IOException("Файл больше 5 ГиБ; нужна многочастная загрузка S3.");
                await using var copy = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, useAsync: true);
                await input.CopyToAsync(copy, ct).ConfigureAwait(false);
            }
            var info = new FileInfo(output);
            if (info.Length == 0 || info.Length > MaxSinglePutBytes) throw new IOException("Пустой или слишком большой файл для S3.");
            using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var file = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
            var buffer = new byte[131072]; int count;
            while ((count = await file.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
            { md5.AppendData(buffer, 0, count); sha.AppendData(buffer, 0, count); }
            return new FirmwareBinaryQrPayload(output, project is null ? Path.GetFileName(selected) : "firmware-project.zip",
                project is null ? "application/octet-stream" : "application/zip",
                Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant(), Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant());
        }
        catch { try { File.Delete(output); } catch { } throw; }
    }

    private static async Task CreateZipAsync(string source, string destination, CancellationToken ct)
    {
        // Рекурсивный обход выполняется вручную: EnumerateFiles с AllDirectories мог бы пройти по junction.
        var pending = new System.Collections.Generic.Stack<string>(); pending.Push(source);
        var files = new System.Collections.Generic.List<string>(); long size = 0;
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new IOException("Проект содержит ссылку.");
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attr = File.GetAttributes(entry);
                if ((attr & FileAttributes.ReparsePoint) != 0) throw new IOException("Проект содержит ссылку.");
                if ((attr & FileAttributes.Directory) != 0) pending.Push(entry);
                else { files.Add(entry); size += new FileInfo(entry).Length; if (size > MaxSinglePutBytes) throw new IOException("Проект больше 5 ГиБ; нужна многочастная загрузка S3."); }
            }
        }
        if (files.Count == 0) throw new IOException("Папка проекта пуста.");
        await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, useAsync: true);
        using var zip = new ZipArchive(target, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var path in files.OrderBy(p => p, StringComparer.Ordinal))
        {
            var name = Path.GetRelativePath(source, path).Replace('\\', '/');
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
            await using var from = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
            await using var to = entry.Open();
            await from.CopyToAsync(to, ct).ConfigureAwait(false);
        }
    }

    public void Dispose() { try { File.Delete(PathName); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
}
