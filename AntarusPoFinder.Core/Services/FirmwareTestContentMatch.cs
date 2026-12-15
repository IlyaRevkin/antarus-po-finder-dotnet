using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

/// <summary>Подтверждение идентичности файлами, не номером версии. Никаких записей на диск.</summary>
public static class FirmwareTestContentMatch
{
    public sealed record Scope(int SubtypeId, int ControllerId, int HwVersion, bool IsOpc,
        string RequestNum, string CabinetSn, string Execution, string ConfigName);
    public sealed record Candidate(FwVersionRecord Record, string Folder, bool HasExternalAttachments);
    public enum MatchKind { Verified, PrimaryOnly, Unknown, Ambiguous }
    public sealed record Result(MatchKind Kind, FwVersionRecord? Record, string Reason);

    public static Result Find(Scope scope, string testFolder, IEnumerable<Candidate> candidates) =>
        FindCore(scope, testFolder, candidates, Manifest);

    /// <summary>Один проход сравнения: каждый успешно прочитанный каталог хешируется один раз.</summary>
    public sealed class Session
    {
        private readonly Dictionary<string, Dictionary<string, string>> _cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _fileHashes = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, string> CachedManifest(string folder)
        {
            var path = Path.GetFullPath(folder);
            if (_cache.TryGetValue(path, out var value)) return value;
            value = Manifest(path);
            _cache.Add(path, value);
            return value;
        }
        public Result Find(Scope scope, string testFolder, IEnumerable<Candidate> candidates) =>
            FindCore(scope, testFolder, candidates, CachedManifest);

        private string HashFile(string path)
        {
            if (_fileHashes.TryGetValue(path, out var hash)) return hash;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            hash = Convert.ToHexString(SHA256.HashData(stream));
            _fileHashes.Add(path, hash);
            return hash;
        }

        /// <summary>Сравнение только главного файла не подтверждает комплект и не разрешает заливку.</summary>
        public Result FindPrimary(Scope scope, string testFolder, string testName, IEnumerable<Candidate> candidates) =>
            FindPrimaryCore(scope, testFolder, testName, candidates, HashFile);
    }

    private enum FileKind { Missing, File, Directory, Ambiguous }

    /// <summary>Совпадение всего каталога не доказывает, что выбран именно тот же основной
    /// файл: сканер может взять первый из нескольких. Сохраняем статус только если с обеих
    /// сторон единственный объект прошивки имеет одно и то же имя и тип.</summary>
    public static bool SameUnambiguousPrimary(string testFolder, string testName, string sourceFolder, string sourceName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(testName) || string.IsNullOrWhiteSpace(sourceName) ||
                !string.Equals(testName.Trim(), sourceName.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
            var test = PrimaryFile(testFolder, testName);
            var source = PrimaryFile(sourceFolder, sourceName);
            return test.Kind is FileKind.File or FileKind.Directory && source.Kind == test.Kind;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static (FileKind Kind, string Path) PrimaryFile(string folder, string name)
    {
        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(name) ||
            !string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal))
            throw new IOException("Не указан безопасный главный файл.");
        var root = Path.GetFullPath(folder);
        if (!FirmwareTestReparse.SafeDirectoryChain(root)) throw new IOException("Ссылка в пути папки версии.");
        var found = new List<(FileKind Kind, string Path)>();
        foreach (var dir in VersionLayout.FirmwareFolders(root))
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) throw new IOException("Ссылка в папке прошивки.");
            foreach (var path in Directory.EnumerateFileSystemEntries(dir))
            {
                var attributes = File.GetAttributes(path);
                if (!FirmwareTestReparse.SafeEntry(path, attributes)) throw new IOException("Ссылка в папке прошивки.");
                if ((attributes & FileAttributes.Directory) != 0 &&
                    string.Equals(dir, root, StringComparison.OrdinalIgnoreCase) && VersionLayout.IsVersionOwnFolder(Path.GetFileName(path)))
                    continue;
                if ((attributes & FileAttributes.Directory) == 0 && VersionLayout.IsServiceFile(path)) continue;
                found.Add(((attributes & FileAttributes.Directory) != 0 ? FileKind.Directory : FileKind.File, path));
            }
        }
        if (found.Count == 0) return (FileKind.Missing, "");
        if (found.Count != 1 || !string.Equals(Path.GetFileName(found[0].Path), name, StringComparison.OrdinalIgnoreCase))
            return (FileKind.Ambiguous, "");
        return found[0];
    }

    private static Result FindPrimaryCore(Scope scope, string testFolder, string testName,
        IEnumerable<Candidate> candidates, Func<string, string> hashFile)
    {
        try
        {
            var test = PrimaryFile(testFolder, testName);
            if (test.Kind != FileKind.File) return new(MatchKind.Unknown, null, "Главный файл тестовой версии не определён однозначно.");
            var targetHash = hashFile(test.Path);
            var matches = new List<FwVersionRecord>();
            var incomplete = false;
            foreach (var item in candidates.Where(c => SameScope(scope, c.Record)))
            {
                try
                {
                    var source = PrimaryFile(item.Folder, item.Record.Filename);
                    if (source.Kind is FileKind.Missing or FileKind.Ambiguous) { incomplete = true; continue; }
                    // Проект-каталог может содержать тот же код: без разбора его состава
                    // нельзя доказать уникальность отдельного файла.
                    if (source.Kind == FileKind.Directory) { incomplete = true; continue; }
                    if (hashFile(source.Path) == targetHash) matches.Add(item.Record);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { incomplete = true; }
            }
            if (matches.Count > 1) return new(MatchKind.Ambiguous, null, "Главный файл совпал с несколькими исходными записями.");
            if (incomplete) return new(MatchKind.Unknown, null, "Не удалось проверить все главные файлы в области.");
            if (matches.Count != 1) return new(MatchKind.Unknown, null, "Совпадение главного файла не найдено.");
            if (matches[0].Status?.Trim() is not (FwStatus.Active or FwStatus.Disabled or FwStatus.RolledBack))
                return new(MatchKind.Unknown, null, "Статус исходной записи не подтверждён.");
            return new(MatchKind.PrimaryOnly, matches[0], "Совпал главный файл; сопутствующий комплект не подтверждён.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(MatchKind.Unknown, null, "Не удалось безопасно проверить главный файл.");
        }
    }

    private static Result FindCore(Scope scope, string testFolder, IEnumerable<Candidate> candidates,
        Func<string, Dictionary<string, string>> manifest)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(candidates);
        try
        {
            var actual = manifest(testFolder);
            if (actual.Count == 0) return new(MatchKind.Unknown, null, "Пустая папка версии.");
            var matches = new List<FwVersionRecord>();
            var incomplete = false;
            foreach (var item in candidates.Where(c => SameScope(scope, c.Record)))
            {
                // Внешние материалы в другом месте нельзя проверить хешем папки версии.
                if (item.HasExternalAttachments) { incomplete = true; continue; }
                try
                {
                    var expected = manifest(item.Folder);
                    if (actual.Count == expected.Count && actual.All(p => expected.TryGetValue(p.Key, out var h) && h == p.Value))
                        matches.Add(item.Record);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { incomplete = true; }
            }
            if (matches.Count > 1) return new(MatchKind.Ambiguous, null, "Совпало несколько записей.");
            if (incomplete) return new(MatchKind.Unknown, null, "Не все возможные исходные записи удалось проверить.");
            if (matches.Count == 0) return new(MatchKind.Unknown, null, "Полное совпадение не найдено.");
            var status = matches[0].Status?.Trim();
            if (status is not (FwStatus.Active or FwStatus.Disabled or FwStatus.RolledBack))
                return new(MatchKind.Unknown, null, "Статус исходной записи не подтверждён.");
            return new(MatchKind.Verified, matches[0], "Полный состав и содержимое файлов совпали.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(MatchKind.Unknown, null, "Не удалось прочитать все файлы версии.");
        }
    }

    private static bool SameScope(Scope scope, FwVersionRecord r) =>
        scope.SubtypeId == r.SubtypeId && scope.ControllerId == r.ControllerId && scope.HwVersion == r.HwVersion &&
        scope.IsOpc == r.IsOpc && Equal(scope.RequestNum, r.RequestNum) && Equal(scope.CabinetSn, r.CabinetSn) &&
        Equal(scope.Execution, r.Execution) && Equal(scope.ConfigName, r.ConfigName);
    private static bool Equal(string a, string b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, string> Manifest(string folder)
    {
        var root = Path.GetFullPath(folder);
        if (!FirmwareTestReparse.SafeDirectoryChain(root)) throw new IOException("Ссылка в пути версии.");
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var dir))
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) throw new IOException("Ссылка в версии.");
            foreach (var path in Directory.EnumerateFileSystemEntries(dir))
            {
                var attr = File.GetAttributes(path);
                if (!FirmwareTestReparse.SafeEntry(path, attr)) throw new IOException("Ссылка в версии.");
                if ((attr & FileAttributes.Directory) != 0) { pending.Push(path); continue; }
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                result.Add(Path.GetRelativePath(root, path), Convert.ToHexString(SHA256.HashData(stream)));
            }
        }
        return result;
    }
}
