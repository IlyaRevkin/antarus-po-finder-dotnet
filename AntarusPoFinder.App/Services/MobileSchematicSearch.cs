using System.IO;
using System.Security.Cryptography;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Services;

/// <summary>Фоновый поиск по тому же второму диску, что и настольные схемы. Ссылки содержат
/// непрозрачный краткоживущий ID, а не путь. Создаётся отдельно для мобильного сервера.</summary>
public sealed class MobileSchematicSearch : IDisposable
{
    private const int MaxFiles = 100000, MaxDirectories = 50000, MaxHits = 200;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(20);
    private readonly Dictionary<string, (string Root, string Path, DateTime Until)> _files = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private Scan? _scan;

    private sealed class Scan(string root, string key, HashSet<string> allowed)
    {
        public readonly string Root = root, Key = key;
        public readonly HashSet<string> Allowed = allowed;
        public readonly CancellationTokenSource Stop = new();
        public readonly List<SchematicHit> Hits = new();
        public bool Running = true, Incomplete;
        public string? Error;
    }

    /// <summary>Возвращает найденное на данный момент; пока идёт обход, результат помечен неполным.
    /// Повторный запрос использует тот же обход и постепенно показывает все доступные результаты.</summary>
    public MobileSite.SchematicResult Search(string root, IReadOnlyCollection<string> extensions, string query)
    {
        if (string.IsNullOrWhiteSpace(root)) return new(Array.Empty<MobileSite.SchematicItem>(), Error: "Второй диск для поиска схем не настроен.");
        if (string.IsNullOrWhiteSpace(query)) return new(Array.Empty<MobileSite.SchematicItem>());
        try
        {
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var allowed = new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase);
            var key = string.Join("|", allowed.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)).ToLowerInvariant();
            var words = SchematicService.QueryTokens(query);
            if (words.Length == 0) return new(Array.Empty<MobileSite.SchematicItem>());
            var alternative = SchematicService.QueryTokens(SearchService.ConvertLayout(query));
            lock (_lock)
            {
                if (_scan is null || !string.Equals(_scan.Root, fullRoot, StringComparison.OrdinalIgnoreCase) || _scan.Key != key)
                {
                    _scan?.Stop.Cancel();
                    var scan = new Scan(fullRoot, key, allowed);
                    _scan = scan;
                    _ = Task.Run(() => Walk(scan));
                }
                var current = _scan;
                var matches = current.Hits.Where(h => SchematicService.HitMatches(h, words, false)).ToList();
                if (matches.Count == 0)
                    matches = current.Hits.Where(h => SchematicService.HitMatches(h, alternative, false)).ToList();
                var now = DateTime.UtcNow;
                foreach (var id in _files.Where(x => x.Value.Until <= now).Select(x => x.Key).ToArray()) _files.Remove(id);
                var items = new List<MobileSite.SchematicItem>();
                foreach (var hit in matches.OrderBy(x => x.CabinetName, StringComparer.OrdinalIgnoreCase).Take(MaxHits))
                {
                    var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                    _files[id] = (fullRoot, hit.Path, now + Lifetime);
                    items.Add(new(id, hit.CabinetName, Path.GetFileName(hit.Path)));
                }
                while (_files.Count > 2000) _files.Remove(_files.First().Key);
                return new(items, current.Incomplete || matches.Count > MaxHits, current.Error, current.Running);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return new(Array.Empty<MobileSite.SchematicItem>(), Error: "Диск схем недоступен."); }
    }

    private void Walk(Scan scan)
    {
        var incomplete = false;
        try
        {
            if (!Directory.Exists(scan.Root)) { lock (_lock) scan.Error = "Диск схем недоступен."; return; }
            if ((File.GetAttributes(scan.Root) & FileAttributes.ReparsePoint) != 0)
            { lock (_lock) scan.Error = "Путь диска схем недоступен для безопасного поиска."; return; }
            var pending = new Stack<string>(); pending.Push(scan.Root);
            var files = 0; var directories = 0;
            while (pending.Count > 0 && !scan.Stop.IsCancellationRequested)
            {
                if (files >= MaxFiles || directories >= MaxDirectories) { incomplete = true; break; }
                var dir = pending.Pop(); directories++;
                try
                {
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                    {
                        if (scan.Stop.IsCancellationRequested) break;
                        if (pending.Count >= MaxDirectories) { incomplete = true; break; }
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) pending.Push(sub);
                        else incomplete = true;
                    }
                    foreach (var path in Directory.EnumerateFiles(dir))
                    {
                        if (scan.Stop.IsCancellationRequested) break;
                        if (++files > MaxFiles) { incomplete = true; break; }
                        if (!scan.Allowed.Contains(Path.GetExtension(path))) continue;
                        var parent = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        var name = string.Equals(dir, scan.Root, StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(path) : parent;
                        lock (_lock) scan.Hits.Add(new SchematicHit(name, path));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { incomplete = true; }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { lock (_lock) scan.Error = "Диск схем недоступен."; }
        finally { lock (_lock) { scan.Incomplete = incomplete; scan.Running = false; } }
    }

    /// <summary>Проверяет идентификатор, актуальный корень и конечный путь открытого файла.</summary>
    public (FileStream Stream, string FileName)? Open(string root, string id)
    {
        (string Root, string Path, DateTime Until) file;
        lock (_lock)
        {
            if (!_files.TryGetValue(id, out file) || file.Until <= DateTime.UtcNow || _scan is null ||
                !_scan.Allowed.Contains(Path.GetExtension(file.Path))) return null;
        }
        try
        {
            if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), file.Root, StringComparison.OrdinalIgnoreCase)) return null;
            if (!SchematicWebServer.IsSafePath(file.Root, file.Path, checkDefaultExtension: false)) return null;
            var stream = SchematicWebServer.OpenVerifiedFile(file.Root, file.Path);
            return stream is null ? null : (stream, Path.GetFileName(file.Path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    public void Dispose() { lock (_lock) { _scan?.Stop.Cancel(); _files.Clear(); } }
}
