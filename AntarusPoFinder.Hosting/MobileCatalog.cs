using System.Text.Json;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Hosting;

public sealed class MobileCatalog(string settingsPath) : IDisposable
{
    public sealed record Snapshot(HierarchyExportData Data, string SourceRoot, string Version,
        bool Authoritative, DateTime WriteUtc, long Length);

    private readonly string _path = Path.Combine(Path.GetDirectoryName(ServerSettings.ResolvePath(settingsPath))!, "catalog.db");
    // У Database одно соединение. Запрос телефона не должен попасть между импортом и заменой путей.
    private readonly object _gate = new();
    private Database? _db;
    private (DateTime, long)? _stamp;
    public string Version { get; private set; } = "—";
    public int Count { get; private set; }
    public DateTime Updated { get; private set; }

    public Snapshot? Read(string sharedConfig, bool onlyChanged = false)
    {
        var file = new FileInfo(Directory.Exists(sharedConfig)
            ? Path.Combine(sharedConfig, "po_finder_config.json") : sharedConfig);
        var stamp = (file.LastWriteTimeUtc, file.Length);
        if (onlyChanged && stamp == _stamp) return null;

        var (root, data) = ConfigSnapshot.ParseBytes(File.ReadAllBytes(file.FullName));
        if (root["fw_versions"] is not System.Text.Json.Nodes.JsonArray)
            throw new InvalidDataException("В общем конфиге нет списка прошивок. Выберите po_finder_config.json.");
        var version = root["revision"]?.ToString() ?? root["exported_at"]?.ToString() ?? file.LastWriteTime.ToString("g");
        // Маркер записывается отдельно. При гонке с экспортом не показываем номер чужого снимка.
        try
        {
            var marker = JsonSerializer.Deserialize<SyncRevisionMarker>(
                File.ReadAllText(Path.Combine(file.DirectoryName!, "revision.json")));
            if (marker is { Revision: > 0 } && marker.ExportedAt == root["exported_at"]?.ToString())
                version = marker.Revision.ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Старый экспорт обходился без маркера, для него версией служит время выгрузки.
        }
        return new(data, root["source_root_path"]?.ToString() ?? "", version,
            root["authoritative"]?.ToString().Equals("true", StringComparison.OrdinalIgnoreCase) == true,
            stamp.LastWriteTimeUtc, stamp.Length);
    }

    public void Apply(Snapshot snapshot, string firmwareRoot)
    {
        lock (_gate)
        {
            _db ??= new Database(_path) { MirrorFirmwareFileDeletes = false };
            var previousRoot = _db.GetSetting("mobile_catalog_root");
            _db.ImportHierarchyData(snapshot.Data, snapshot.Authoritative);
            if (!string.IsNullOrWhiteSpace(snapshot.SourceRoot))
                _db.RemapFwPaths(snapshot.SourceRoot, firmwareRoot);
            // Для совпавших версий импорт сохраняет локальный путь. Корень мог смениться в окне.
            if (previousRoot.Length != 0 && !previousRoot.Equals(firmwareRoot, StringComparison.OrdinalIgnoreCase))
                _db.RemapFwPaths(previousRoot, firmwareRoot);
            _db.SetSetting("mobile_catalog_root", firmwareRoot);
            Count = _db.GetFwVersions(includeArchived: true, includeRolledBack: true).Count;
            Version = snapshot.Version;
            Updated = DateTime.Now;
            _stamp = (snapshot.WriteUtc, snapshot.Length);
        }
    }

    public MobileSite.Page Render(string path, string query, string token)
    {
        lock (_gate)
            return _db is null ? new(503, "Каталог недоступен") :
                MobileSite.Render(_db, path, query, "/" + token, IoMap, catalogOnly: true);
    }

    public IoMapDoc? IoMap(int id)
    {
        lock (_gate) return _db is null ? null : IoMapDocs.For(_db, id);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _db?.Dispose();
            _db = null;
        }
    }
}
