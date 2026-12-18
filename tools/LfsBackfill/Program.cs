using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Core.Services;

static int Usage()
{
    Console.Error.WriteLine("lfs-backfill [--dry | --apply] [--root <корень диска>] [--db <база>] [--limit <число версий>]");
    return 2;
}

string? root = null, dbPath = null;
var limit = int.MaxValue;
var seen = new HashSet<string>();
for (var i = 0; i < args.Length; i++)
{
    var key = args[i];
    if (!seen.Add(key)) return Usage();
    switch (key)
    {
        case "--dry": case "--apply": break;
        case "--root": case "--db":
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--")) return Usage();
            if (key == "--root") root = args[i];
            else dbPath = args[i];
            break;
        case "--limit":
            if (++i == args.Length || !int.TryParse(args[i], out limit) || limit <= 0) return Usage();
            break;
        default: return Usage();
    }
}

var apply = seen.Contains("--apply");
if (apply && seen.Contains("--dry")) return Usage();

try
{
    string? loaderPath = null;
    // Для просмотра явно заданного дерева установка Finder вообще не нужна.
    if (root is null || dbPath is not null || apply)
    {
        dbPath = Path.GetFullPath(dbPath ?? ConfigService.DbPath);
        using var snapshot = Database.OpenMemorySnapshot(dbPath);
        var config = new ConfigService(snapshot, createDirectories: false);
        root ??= config.RootPath();
        loaderPath = config.LoaderExePath();
    }
    if (string.IsNullOrWhiteSpace(root)) return Usage();
    var tree = Path.Combine(Path.GetFullPath(root), HierarchyService.FolderPo);
    using var report = apply ? OpenReport() : null;
    void Write(string line)
    {
        report?.WriteLine(line);
        Console.WriteLine(line);
    }

    Write($"{(apply ? "Сборка" : "Просмотр")} | {tree} | база: {dbPath ?? "не используется"} | " +
          $"лимит: {(seen.Contains("--limit") ? limit.ToString() : "без ограничения")}");
    var backend = apply ? FirmwareLoaderFactory.Create(loaderPath) : null;
    return await new Backfill(tree, backend, limit, Write).RunAsync();
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Не удалось выполнить обработку: {ex.Message}");
    return 2;
}

static StreamWriter OpenReport()
{
    // Журнал должен пережить обрыв связи с диском прошивок.
    var dir = Directory.CreateDirectory(Path.Combine(ConfigService.AppData, "LfsBackfill"));
    var path = Path.Combine(dir.FullName, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log");
    var writer = new StreamWriter(path, append: true) { AutoFlush = true };
    Console.WriteLine($"Отчёт: {path}");
    return writer;
}
