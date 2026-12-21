using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;

static int Usage()
{
    Console.Error.WriteLine("opc-renumber [--db <база>] [--apply] [--working-db]");
    Console.Error.WriteLine("Без --apply выполняется только просмотр по снимку в памяти.");
    return 2;
}

string? dbPath = null;
var seen = new HashSet<string>();
for (int i = 0; i < args.Length; i++)
{
    if (!seen.Add(args[i])) return Usage();
    switch (args[i])
    {
        case "--apply": case "--working-db": break;
        case "--db":
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--"))
                return Usage();
            dbPath = args[i];
            break;
        default: return Usage();
    }
}

try
{
    var apply = seen.Contains("--apply");
    var path = Path.GetFullPath(dbPath ?? ConfigService.DbPath);
    if (!File.Exists(path))
    {
        Console.Error.WriteLine($"Базы нет: {path}");
        return 2;
    }
    var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    var profiles = new[]
    {
        ConfigService.DbPath,
        Path.Combine(local, "AntarusPOFinder", "po_finder.db"),
        Path.Combine(local, "AntarusPOFinderBeta", "po_finder.db")
    };
    if (apply && !seen.Contains("--working-db") &&
        profiles.Any(p => string.Equals(path, Path.GetFullPath(p), StringComparison.OrdinalIgnoreCase)))
    {
        Console.Error.WriteLine("Это рабочая база. Закройте приложение и повторите с ключом --working-db.");
        return 2;
    }

    Console.WriteLine($"База {path}");
    using var db = apply ? Database.OpenExisting(path, readOnly: false) : Database.OpenMemorySnapshot(path);
    var lines = db.RenumberOpc(apply);
    foreach (var line in lines.Where(l => l.Mismatches.Count > 0))
    {
        Console.WriteLine($"{line.Name} → sw={line.TargetSw}, расхождений {line.Mismatches.Count} из {line.Total}");
        foreach (var row in line.Mismatches.Where(r => r.SkipReason == null).Take(3))
            Console.WriteLine($"  #{row.Id}  {row.OldRaw} → {row.NewRaw}  {line.CabinetDetails[row.Id]}");
        foreach (var row in line.Mismatches.Where(r => r.SkipReason != null))
            Console.WriteLine($"  #{row.Id}  {row.OldRaw}  {line.CabinetDetails[row.Id]} — пропуск: {row.SkipReason}");
    }
    foreach (var line in lines.Where(l => l.Collisions.Count > 0 || l.RemainingDuplicates.Count > 0))
    {
        Console.WriteLine($"Совпадения ОПЦ — {line.Name}");
        foreach (var c in line.Collisions)
            Console.WriteLine($"  {c.Raw} остаётся у #{c.OccupiedBy} {line.CabinetDetails[c.OccupiedBy]}, " +
                $"#{c.Id} {line.CabinetDetails[c.Id]} → {c.AssignedRaw}");
        foreach (var duplicate in line.RemainingDuplicates)
            Console.WriteLine($"  Остался дубль среди пропущенных записей: {duplicate}");
    }
    var total = lines.Sum(l => l.Total);
    var rows = lines.SelectMany(l => l.Mismatches).ToList();
    var ready = rows.Count(r => r.SkipReason is null);
    Console.WriteLine($"Всего ОПЦ {total}, расхождений {rows.Count}.");
    Console.WriteLine(apply ? $"Изменено {ready}." : $"Пробный проход. Изменено 0, к изменению {ready}.");
    Console.WriteLine($"Пропущено {total - ready}, из них номер уже совпадает у {total - rows.Count}.");
    foreach (var group in rows.Where(r => r.SkipReason != null).GroupBy(r => r.SkipReason))
        Console.WriteLine($"  {group.Key} — {group.Count()}");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
