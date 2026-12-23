// Отчёт «Чистки диска» из консоли — ровно тот же план, что строит вкладка в приложении
// (DiskCleanupScanner.Plan), и ровно теми же входными данными.
//
// Зачем отдельный инструмент: разбирать жалобу «чистка странно отрабатывает, хочет чистить
// нормальные прошивки» по описанию невозможно — нужен список находок с диска, где это видно. Через
// приложение его снимает человек кнопкой «Сохранить отчёт в файл», а это значит «дождись, пока
// попросят, объясни куда нажать, дождись файла». Здесь то же самое снимается по SSH на рабочей
// машине, не занимая чужой экран.
//
// ⚠️ ТОЛЬКО ЧИТАЕТ. Ни одной правки ни на диске, ни в базе: Plan — сухой прогон, Apply отсюда не
// вызывается вовсе. Обход сетевой папки занимает минуты.
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;

static int Usage()
{
    Console.Error.WriteLine("cleanup-peek [--db <база>] [--root <корень диска прошивок>] [--out <файл>] [--limit <N>]");
    Console.Error.WriteLine("Без --out печатает в консоль. --limit ограничивает число строк находок (по умолчанию все).");
    return 2;
}

string? dbPath = null, root = null, outPath = null;
var limit = int.MaxValue;
for (var i = 0; i < args.Length; i++)
{
    string? Next() => ++i < args.Length && !args[i].StartsWith("--") ? args[i] : null;
    switch (args[i])
    {
        case "--db": dbPath = Next(); if (dbPath is null) return Usage(); break;
        case "--root": root = Next(); if (root is null) return Usage(); break;
        case "--out": outPath = Next(); if (outPath is null) return Usage(); break;
        case "--limit":
            if (Next() is not { } raw || !int.TryParse(raw, out limit) || limit <= 0) return Usage();
            break;
        default: return Usage();
    }
}

try
{
    var path = Path.GetFullPath(dbPath ?? ConfigService.DbPath);
    if (!File.Exists(path))
    {
        Console.Error.WriteLine($"Базы нет: {path}");
        return 2;
    }

    using var db = new Database(path);
    var cfg = new ConfigService(db);
    root ??= cfg.RootPath();
    if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
    {
        Console.Error.WriteLine($"Корень диска прошивок недоступен: {root}");
        return 2;
    }

    // Те же входные данные, что собирает вкладка (DiskCleanupView.Scan_Click), включая архивные
    // версии: снятая с показа версия — это по-прежнему папка на диске, и её файлы защищены.
    var input = new DiskCleanupScanner.CleanupInput(
        root,
        db.GetAllFwVersionsWithNames(includeArchived: true),
        db.GetAllowedExtensions(),
        db.GetAllowedExtensionsHmi(),
        db.GetAllowedExtensionsSchematic(),
        db.GetParamFiles()
            .Where(pf => !string.IsNullOrWhiteSpace(pf.DiskPath) && !string.IsNullOrWhiteSpace(pf.Filename))
            .Select(pf => Path.Combine(pf.DiskPath, pf.Filename))
            .ToList());

    Console.Error.WriteLine($"Корень: {root}");
    Console.Error.WriteLine($"Версий в базе: {input.Versions.Count}. Обход диска идёт, это минуты…");

    var plan = DiskCleanupScanner.Plan(input);

    var report = new List<string>
    {
        $"Чистка диска — отчёт от {DateTime.Now:yyyy-MM-dd HH:mm}",
        $"Корень: {root}",
        $"База: {path}",
        $"Находок: {plan.Count}. Пропущено мест: {plan.Skipped.Count}.",
        "",
        "Сводка по видам:",
    };
    foreach (var g in plan.Findings.GroupBy(f => f.IssueLabel).OrderByDescending(g => g.Count()))
        report.Add($"  {g.Key}: {g.Count()}");
    report.Add("");
    report.Add("Что не так\tЧто предлагается\tФайл\tКуда\tПочему");
    report.AddRange(plan.Findings.Take(limit).Select(f =>
        $"{f.IssueLabel}\t{DiskCleanupScanner.Finding.ActionLabel(f.Action)}\t{f.Path}\t{f.Target}\t{f.Reason}"));
    if (plan.Count > limit) report.Add($"… и ещё {plan.Count - limit} — показаны первые {limit}.");
    if (plan.Skipped.Count > 0)
    {
        report.Add("");
        report.Add("Пропущено:");
        report.AddRange(plan.Skipped);
    }

    var text = string.Join(Environment.NewLine, report);
    if (outPath is null) Console.WriteLine(text);
    else
    {
        File.WriteAllText(Path.GetFullPath(outPath), text);
        Console.Error.WriteLine($"Отчёт сохранён: {Path.GetFullPath(outPath)}");
    }
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Ошибка: {ex.Message}");
    return 1;
}
