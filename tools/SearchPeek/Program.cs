using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;

// ПОЧЕМУ ЭТА ВЕРСИЯ НЕ НАХОДИТСЯ.
//
//   search-peek "ПЖ 2.0" [--db <база>] [--all] [--exact] [--rolled-back] [--opc|--no-opc]
//
// Жалоба «залил прошивку, а она не ищется» повторяется месяцами, и разбирается она всегда одним и
// тем же способом: сесть за машину человека, открыть программу, пощёлкать. Здесь то же самое
// делается одной командой и БЕЗ программы: тот же самый поиск по снимку базы плюс запись трассы —
// сколько строк было, сколько выбыло на фильтрах, сколько спрятали слова-исключения и кого
// выбросило схлопывание.
//
// Поиск идёт тем же путём, что и в окне (SearchService.Search), а не повторяет его на SQL:
// повторённая логика расходится с настоящей ровно в тот день, когда это важнее всего.
//
// Работает по СНИМКУ базы в памяти: рабочую базу не блокирует и записать в неё ничего не может.

static int Usage()
{
    Console.Error.WriteLine("search-peek \"запрос\" [--db <база>] [--all] [--exact] [--rolled-back] [--opc|--no-opc]");
    return 2;
}

string? query = null, dbPath = null;
bool showAll = false, exact = false, rolledBack = false;
bool? opcOnly = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--db":
            if (++i == args.Length) return Usage();
            dbPath = args[i];
            break;
        case "--all": showAll = true; break;
        case "--exact": exact = true; break;
        case "--rolled-back": rolledBack = true; break;
        case "--opc": opcOnly = true; break;
        case "--no-opc": opcOnly = false; break;
        default:
            if (query is not null) return Usage();
            query = args[i];
            break;
    }
}

if (string.IsNullOrWhiteSpace(query)) return Usage();

var path = Path.GetFullPath(dbPath ?? ConfigService.DbPath);
if (!File.Exists(path))
{
    Console.Error.WriteLine($"Базы нет: {path}");
    return 2;
}

try
{
    using var db = Database.OpenMemorySnapshot(path);
    var filters = new FirmwareSearchFilters { ShowRolledBack = rolledBack, Opc = opcOnly };
    var found = SearchService.Search(db, query, exact, filters, showAllVersions: showAll);

    Console.WriteLine($"Запрос: «{query}»   точный={exact}  все версии={showAll}  откатанные={rolledBack}" +
                      $"  сборки под шкаф={opcOnly switch { true => "только они", false => "скрыты", _ => "показаны" }}");
    Console.WriteLine($"Нашлось строк: {found.Count}");
    Console.WriteLine();

    foreach (var row in found.Take(40))
        Console.WriteLine($"  {row.EquipmentType} / {row.SubtypeName} / {row.Controller} / {row.DisplayVersion}" +
                          $"{(row.IsOpc ? "  [ОПЦ]" : "")}{(row.IsOnModeration ? "  [на модерации]" : "")}" +
                          $"{(row.IsRolledBack ? "  [откатана]" : "")}");
    if (found.Count > 40) Console.WriteLine($"  … и ещё {found.Count - 40}");

    var trace = db.LastSearchTrace;
    if (trace is null)
    {
        Console.WriteLine();
        Console.WriteLine("Трассы нет: запрос до поиска по прошивкам не дошёл (пустой или только фильтры).");
        return 0;
    }

    Console.WriteLine();
    Console.WriteLine("── Куда делись остальные ──");
    Console.WriteLine($"  всего в индексе:        {trace.IndexRows}");
    Console.WriteLine($"  прошло фильтры:         {trace.PassedFilters}   (выбыло {trace.DroppedByFilters})");
    Console.WriteLine($"  прошло правило слов:    {trace.PassedWords}     (спрятано {trace.HiddenByWordCount})");
    Console.WriteLine($"  совпало с запросом:     {trace.MatchedQuery}    (выбыло {trace.DroppedByQuery})");
    Console.WriteLine($"  показано после схлопывания: {trace.Shown}       (схлопнуто {trace.CollapsedCount})");
    if (trace.FresherLost)
        Console.WriteLine("  ВНИМАНИЕ: при схлопывании выбыла версия СВЕЖЕЕ показанной.");

    if (trace.HiddenByWord.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine("Спрятано словами-исключениями:");
        foreach (var row in trace.HiddenByWord)
            Console.WriteLine($"  {row.Subtype} / {row.Controller} / {row.Version} — слово «{row.Word}» в поле «{row.Field}»");
    }

    if (trace.Collapsed.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine("Выбыло при схлопывании:");
        foreach (var row in trace.Collapsed)
            Console.WriteLine($"  {row.Subtype} / {row.Controller} / {row.Version} — {row.Reason}");
    }

    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("Ошибка: " + ex.Message);
    return 1;
}
