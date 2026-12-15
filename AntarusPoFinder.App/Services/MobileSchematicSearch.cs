using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Services;

/// <summary>Поиск по тому же второму диску, что и настольные схемы. Вызывается только после входа,
/// не из UI-потока. Путь не передаётся клиенту: ссылки ссылаются на краткоживущий случайный ID.</summary>
public sealed class MobileSchematicSearch
{
    private const int MaxFiles = 20000, MaxDirectories = 10000, MaxHits = 200;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15), Lifetime = TimeSpan.FromMinutes(20);
    private readonly Dictionary<string, (string Root, string Path, DateTime Until)> _files = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private readonly SemaphoreSlim _searchLock = new(1, 1);

    public MobileSite.SchematicResult Search(string root, IReadOnlyCollection<string> extensions, string query)
    {
        if (string.IsNullOrWhiteSpace(root)) return new(Array.Empty<MobileSite.SchematicItem>(), Error: "Второй диск для поиска схем не настроен.");
        if (string.IsNullOrWhiteSpace(query)) return new(Array.Empty<MobileSite.SchematicItem>());
        if (!_searchLock.Wait(0)) return new(Array.Empty<MobileSite.SchematicItem>(), Error: "Поиск схем уже выполняется. Повторите запрос позже.");
        try
        {
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (!Directory.Exists(fullRoot)) return new(Array.Empty<MobileSite.SchematicItem>(), Error: "Диск схем недоступен.");
            if ((File.GetAttributes(fullRoot) & FileAttributes.ReparsePoint) != 0)
                return new(Array.Empty<MobileSite.SchematicItem>(), Error: "Путь диска схем недоступен для безопасного поиска.");
            var allowed = new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase);
            var words = SchematicService.QueryTokens(query);
            if (words.Length == 0) return new(Array.Empty<MobileSite.SchematicItem>());
            var alternate = SchematicService.QueryTokens(SearchService.ConvertLayout(query));
            var matches = new List<SchematicHit>();
            var fallback = new List<SchematicHit>();
            var pending = new Stack<string>(); pending.Push(fullRoot);
            var timer = Stopwatch.StartNew();
            var count = 0; var directories = 0; var incomplete = false;
            bool Stop() => timer.Elapsed >= Limit || count >= MaxFiles || directories >= MaxDirectories;
            while (pending.Count > 0 && !Stop() && matches.Count < MaxHits)
            {
                var dir = pending.Pop(); directories++;
                try
                {
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                    {
                        if (Stop() || pending.Count >= MaxDirectories) { incomplete = true; break; }
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) pending.Push(sub);
                        else incomplete = true;
                    }
                    foreach (var path in Directory.EnumerateFiles(dir))
                    {
                        if (Stop()) { incomplete = true; break; }
                        count++;
                        if (!allowed.Contains(Path.GetExtension(path))) continue;
                        var parent = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        var name = string.Equals(dir, fullRoot, StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(path) : parent;
                        var hit = new SchematicHit(name, path);
                        if (SchematicService.HitMatches(hit, words, false)) matches.Add(hit);
                        else if (fallback.Count < MaxHits && SchematicService.HitMatches(hit, alternate, false)) fallback.Add(hit);
                        if (matches.Count >= MaxHits) { incomplete = true; break; }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { incomplete = true; }
            }
            if (Stop() || pending.Count > 0) incomplete = true;
            var result = matches.Count > 0 ? matches : fallback;
            var items = new List<MobileSite.SchematicItem>();
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                foreach (var id in _files.Where(x => x.Value.Until <= now).Select(x => x.Key).ToArray()) _files.Remove(id);
                foreach (var hit in result.OrderBy(x => x.CabinetName, StringComparer.OrdinalIgnoreCase))
                {
                    var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                    _files[id] = (fullRoot, hit.Path, now + Lifetime);
                    items.Add(new(id, hit.CabinetName, Path.GetFileName(hit.Path)));
                }
                while (_files.Count > 2000) _files.Remove(_files.First().Key);
            }
            return new(items, incomplete);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return new(Array.Empty<MobileSite.SchematicItem>(), Error: "Диск схем недоступен."); }
        finally { _searchLock.Release(); }
    }

    /// <summary>Проверяет идентификатор, актуальный корень и конечный путь открытого файла.</summary>
    public (FileStream Stream, string FileName)? Open(string root, string id)
    {
        (string Root, string Path, DateTime Until) file;
        lock (_lock) { if (!_files.TryGetValue(id, out file) || file.Until <= DateTime.UtcNow) return null; }
        try
        {
            if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), file.Root, StringComparison.OrdinalIgnoreCase)) return null;
            // Extension was selected from the desktop's configured list when this ID was issued.
            if (!SchematicWebServer.IsSafePath(file.Root, file.Path, checkDefaultExtension: false)) return null;
            var stream = SchematicWebServer.OpenVerifiedFile(file.Root, file.Path);
            return stream is null ? null : (stream, Path.GetFileName(file.Path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
}
