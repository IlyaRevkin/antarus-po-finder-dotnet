using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;

// Переезд дерева прошивок: папку на диске переименовали, а в базе остались пути со старым
// корнем. Приложение само это чинит только при синхронизации конфига и только когда сосед
// пометил снимок своим корнем (ConfigSyncService → RemapFwPaths) — на собственный переезд
// этот путь не срабатывает вовсе, и карточки показывают «файл не найден».
//
// Правило то же, что у остальных консольных утилит: без --apply не пишется ничего, а рабочая
// база приложения требует отдельного ключа — её нельзя трогать, пока программа открыта.

static int Usage()
{
    Console.Error.WriteLine(
        "root-remap --from <старый корень> --to <новый корень> [--db <база>] [--set-root] [--apply] [--working-db]");
    Console.Error.WriteLine("  без --apply только показывает, что изменилось бы");
    Console.Error.WriteLine("  --set-root  ещё и прописать новый корень в настройки базы");
    Console.Error.WriteLine("root-remap --audit [--db <база>]  — проверить, что все пути базы есть на диске");
    return 2;
}

string? from = null, to = null, dbPath = null;
var seen = new HashSet<string>();
for (var i = 0; i < args.Length; i++)
{
    var key = args[i];
    if (!seen.Add(key)) return Usage();
    switch (key)
    {
        case "--apply": case "--set-root": case "--working-db": case "--audit": break;
        case "--from": case "--to": case "--db":
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--")) return Usage();
            if (key == "--from") from = args[i];
            else if (key == "--to") to = args[i];
            else dbPath = args[i];
            break;
        default: return Usage();
    }
}

var audit = seen.Contains("--audit");
if (!audit && (from is null || to is null)) return Usage();
var apply = seen.Contains("--apply");

var path = Path.GetFullPath(dbPath ?? ConfigService.DbPath);
if (!File.Exists(path))
{
    Console.Error.WriteLine($"Базы нет: {path}");
    return 2;
}

// Рабочая база открыта программой: запись в неё на ходу рассинхронизирует её с тем, что
// приложение уже держит в памяти, и часть правок пропадёт при следующем сохранении.
if (apply && !seen.Contains("--working-db"))
{
    var profiles = new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AntarusPOFinder", "po_finder.db"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AntarusPOFinderBeta", "po_finder.db"),
    };
    if (profiles.Any(p => string.Equals(path, Path.GetFullPath(p), StringComparison.OrdinalIgnoreCase)))
    {
        Console.Error.WriteLine("Это рабочая база приложения. Закройте программу и повторите с ключом --working-db.");
        return 2;
    }
}

if (audit)
{
    try
    {
        using var auditDb = Database.OpenMemorySnapshot(path);
        Console.WriteLine($"База: {path}");
        Console.WriteLine($"Корень в настройках: {new ConfigService(auditDb, createDirectories: false).RootPath()}");

        var total = 0;
        var missing = new List<(string Column, string Value)>();
        foreach (var (table, column, value) in auditDb.EnumerateStoredPaths())
        {
            total++;
            // Путь может быть как файлом (инструкция), так и папкой (версия) — проверяем оба.
            if (!File.Exists(value) && !Directory.Exists(value)) missing.Add(($"{table}.{column}", value));
        }

        Console.WriteLine($"Путей в базе: {total}");
        Console.WriteLine($"Нет на диске: {missing.Count}");
        foreach (var group in missing.GroupBy(m => m.Column).OrderByDescending(g => g.Count()))
        {
            Console.WriteLine($"  {group.Key}: {group.Count()}");
            foreach (var (_, value) in group.Take(5)) Console.WriteLine($"    {value}");
        }
        return missing.Count == 0 ? 0 : 1;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("Ошибка: " + ex.Message);
        return 1;
    }
}

if (from is null || to is null) return Usage();

try
{
    // Просмотр идёт по снимку в памяти: он учитывает записи из WAL, которых в самом файле
    // ещё нет, и при этом ничего не держит открытым.
    // readOnly по умолчанию true — при --apply базу надо открыть на запись явно, иначе SQLite
    // отвечает «attempt to write a readonly database» уже на самой правке.
    using var db = apply ? Database.OpenExisting(path, readOnly: false) : Database.OpenMemorySnapshot(path);

    var before = db.CountFwPathsUnder(from);
    Console.WriteLine($"База: {path}");
    Console.WriteLine($"Было путей под «{from}»: {before}");

    if (!apply)
    {
        Console.WriteLine($"Стало бы под «{to}»: {before}");
        Console.WriteLine("Пробный проход — ничего не записано. Повторите с --apply.");
        return 0;
    }

    var changed = db.RemapPathPrefix(from, to);
    Console.WriteLine($"Переписано путей: {changed}");

    if (seen.Contains("--set-root"))
    {
        var cfg = new ConfigService(db, createDirectories: false);
        cfg.SetRootPath(to);
        Console.WriteLine($"Корень в настройках: {to}");
    }

    Console.WriteLine($"Осталось под старым корнем: {db.CountFwPathsUnder(from)}");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("Ошибка: " + ex.Message);
    return 1;
}
