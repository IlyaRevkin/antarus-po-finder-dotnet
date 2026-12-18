using AntarusPoFinder.App;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;

static int Usage()
{
    Console.Error.WriteLine("moderation-release [--dry | --apply] [--db <база>] [--working-db] [--only-opc | --skip-opc] [--limit <число групп>]");
    Console.Error.WriteLine("По умолчанию только просмотр. --apply изменяет указанную копию и отправляет решения на общий диск.");
    return 2;
}

string? path = null;
bool? opc = null;
var limit = int.MaxValue;
var seen = new HashSet<string>();
for (var i = 0; i < args.Length; i++)
{
    if (!seen.Add(args[i])) return Usage();
    switch (args[i])
    {
        case "--dry": case "--apply": case "--working-db": break;
        case "--only-opc" when opc is null: opc = true; break;
        case "--skip-opc" when opc is null: opc = false; break;
        case "--db":
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--")) return Usage();
            path = args[i];
            break;
        case "--limit":
            if (++i == args.Length || !int.TryParse(args[i], out limit) || limit <= 0) return Usage();
            break;
        default: return Usage();
    }
}

var apply = seen.Contains("--apply");
if (apply && (seen.Contains("--dry") || path is null)) return Usage();

try
{
    path = Path.GetFullPath(path ?? ConfigService.DbPath);
    // Утилита одной сборки может быть запущена на машине с обеими установками.
    var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    string[] profiles = [ConfigService.DbPath, Path.Combine(local, "AntarusPOFinder", "po_finder.db"),
        Path.Combine(local, "AntarusPOFinderBeta", "po_finder.db")];
    // Выпуск на КОПИИ базы до приложения сам по себе не доедет: в рабочую базу он вернётся
    // только обменом конфигом, то есть неизвестно когда. Поэтому рабочую базу разрешаем —
    // но лишь по явному ключу, чтобы это было решением, а не опечаткой в пути. Приложение
    // при этом должно быть закрыто: SQLite занят, и запись просто не пройдёт.
    if (apply && !seen.Contains("--working-db")
        && profiles.Any(p => string.Equals(path, Path.GetFullPath(p), StringComparison.OrdinalIgnoreCase)))
    {
        Console.Error.WriteLine("Это рабочая база приложения. Закройте программу и повторите с ключом --working-db,");
        Console.Error.WriteLine("либо укажите через --db отдельную копию.");
        return 2;
    }
    Console.WriteLine($"База: {path} ({(apply ? "ВЫПУСК" : "просмотр")})");
    Console.WriteLine("При --apply решения также записываются в CHANGELOG.md и общий конфиг, если они доступны.");
    using var db = Database.OpenExisting(path, readOnly: !apply);
    var plan = ReleasePlan.Build(db, opc, limit, out var errors);
    ReleasePlan.Print(plan);
    if (!apply || plan.Count == 0)
    {
        Console.WriteLine($"Итог: запланировано групп {plan.Count}, записей {plan.Sum(p => p.Item.Ids.Count)}, выпущено 0, ошибок {errors}.");
        return errors == 0 ? 0 : 1;
    }

    // Конструктор без параметров открыл бы базу установленной программы вместо копии.
    var services = new AppServices(db, new ConfigService(db), new HierarchyService(db));
    Console.WriteLine($"Доставка: CHANGELOG.md и общий конфиг. Корень: {services.Cfg.RootPath()}");
    var released = 0;
    var records = 0;
    var pushed = 0;
    foreach (var p in plan)
    {
        try
        {
            // Лимит и фильтры проверены на показанном составе. Если копию успели
            // изменить, нельзя незаметно захватить новых родичей.
            if (!db.GetModerationGroupDeliveryIds(p.Item.Ids).SequenceEqual(p.DeliveryIds)
                || p.Item.Records.Any(r => db.GetFwVersionById(r.Id!.Value) is not { Released: false } current
                    || current.IsOpc != r.IsOpc || current.VersionRaw != r.VersionRaw))
                throw new InvalidOperationException("Состав группы изменился после подготовки плана.");
            db.ReleaseModerationGroup(p.Item.Ids);
            released++;
            records += p.Item.Ids.Count;
        }
        catch (Exception ex)
        {
            errors++;
            Console.Error.WriteLine($"Ошибка выпуска {p.Title}: {ex.Message}");
            continue;
        }

        // Запись уже совершена. Ошибка общего конфига не отменяет её и не исключает
        // того, что коллеги получат отметку через CHANGELOG.md.
        try
        {
            if (ConfigSyncService.RecordAndPushModeration(services,
                db.GetModerationGroupDeliveryIds(p.Item.Ids), services.CurrentUserName))
            {
                pushed++;
                Console.WriteLine($"Выпущено: {p.Title} — отправлено в общий конфиг.");
            }
            else
            {
                errors++;
                Console.Error.WriteLine($"Выпущено: {p.Title} — отправка в общий конфиг не подтверждена.");
            }
        }
        catch (Exception ex)
        {
            errors++;
            Console.Error.WriteLine($"Выпущено: {p.Title} — ошибка доставки: {ex.Message}");
        }
    }
    Console.WriteLine($"Итог: выпущено групп {released}, записей {records}, отправлено групп в общий конфиг {pushed}, ошибок {errors}.");
    return errors == 0 ? 0 : 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Не удалось обработать базу: {ex.Message}");
    return 2;
}
