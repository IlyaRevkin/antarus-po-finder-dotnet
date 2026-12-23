using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;

// ВЕРНУТЬ ПРОШИВКАМ ИХ ИСХОДНЫЕ НАЗВАНИЯ.
//
//   source-name-restore --root <корень Software> [--db <база>] [--apply] [--limit N]
//
// Разбор задачи и почему это вообще возможно — в Matcher.cs. Коротко: файлы в первоначальном виде
// лежат в корне «Software» рядом с папкой «Antarus Finder», подбор идёт по содержимому.
//
// По умолчанию РЕЖИМ ПРОБЫ: печатается, что было бы записано, база не трогается. Запись — только
// с --apply, и только там, где source_name сейчас пуст: уже заполненное имя могло быть исправлено
// человеком через модерацию, и перебивать его подбором нельзя.
//
// Вывод — таблица с разделителем табуляцией, чтобы её можно было открыть в Excel и отдать глазами:
//   итог <tab> версия <tab> файл в «ПО» <tab> имя или кандидаты

static int Usage()
{
    Console.Error.WriteLine("source-name-restore --root <корень Software> [--db <база>] [--apply] [--limit N]");
    return 2;
}

string? root = null, dbPath = null;
var apply = false;
var limit = int.MaxValue;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--apply": apply = true; break;
        case "--root": case "--db": case "--limit":
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i])) return Usage();
            if (args[i - 1] == "--root") root = args[i];
            else if (args[i - 1] == "--db") dbPath = args[i];
            else if (!int.TryParse(args[i], out limit) || limit <= 0) return Usage();
            break;
        default: return Usage();
    }
}

if (string.IsNullOrWhiteSpace(root)) return Usage();
if (!Directory.Exists(root))
{
    Console.Error.WriteLine($"Корня нет или он недоступен: {root}");
    return 2;
}

var db = Path.GetFullPath(dbPath ?? ConfigService.DbPath);
if (!File.Exists(db))
{
    Console.Error.WriteLine($"Базы нет: {db}");
    return 2;
}

// Папка самого Finder из индекса исключается: там лежат уже переименованные копии, и подбор по ним
// вернул бы номер версии вместо исходного имени — то есть ровно то, от чего избавляемся.
var library = Path.Combine(root, "Antarus Finder");
var matcher = new SourceNameMatcher();
var scanErrors = 0;
void Index(string dir)
{
    string[] files, dirs;
    try
    {
        files = Directory.GetFiles(dir);
        dirs = Directory.GetDirectories(dir);
    }
    catch (Exception ex)
    {
        scanErrors++;
        Console.Error.WriteLine($"обход: {dir} — {ex.Message}");
        return;
    }
    foreach (var f in files)
    {
        try
        {
            var info = new FileInfo(f);
            matcher.Add(new SourceFile(f, info.Name, info.Length));
        }
        catch (Exception ex)
        {
            scanErrors++;
            Console.Error.WriteLine($"файл: {f} — {ex.Message}");
        }
    }
    foreach (var d in dirs)
    {
        if (string.Equals(d, library, StringComparison.OrdinalIgnoreCase)) continue;
        Index(d);
    }
}

Console.Error.WriteLine($"Индексирую исходники: {root} (без «Antarus Finder»)…");
Index(root);
Console.Error.WriteLine($"В индексе файлов: {matcher.Indexed}");

using var database = new Database(db);
var versions = database.GetAllFwVersionsWithNames(includeArchived: true);
Console.WriteLine("итог\tверсия\tфайл в «ПО»\tимя или кандидаты");

int matched = 0, ambiguous = 0, mismatch = 0, none = 0, noFile = 0, hadName = 0, written = 0;
foreach (var v in versions)
{
    if (!string.IsNullOrWhiteSpace(v.SourceName)) { hadName++; continue; }
    if (string.IsNullOrWhiteSpace(v.DiskPath) || string.IsNullOrWhiteSpace(v.Filename)) { noFile++; continue; }

    // Папка прошивки зависит от того, перестроена версия или нет — знает об этом только VersionLayout.
    var path = Path.Combine(VersionLayout.FirmwareWriteFolder(v.DiskPath), v.Filename);
    long length;
    try
    {
        var info = new FileInfo(path);
        if (!info.Exists) { noFile++; continue; }
        length = info.Length;
    }
    catch (Exception ex)
    {
        noFile++;
        Console.Error.WriteLine($"версия {v.VersionRaw}: {ex.Message}");
        continue;
    }

    var result = matcher.Match(path, length, SourceNameMatcher.HashFile);
    switch (result.Kind)
    {
        case MatchKind.Matched:
            matched++;
            Console.WriteLine($"ВОССТАНОВЛЕНО\t{v.VersionRaw}\t{v.Filename}\t{result.Name}");
            if (apply && v.Id is { } id)
            {
                database.UpdateFwVersion(id, sourceName: result.Name);
                written++;
            }
            break;
        case MatchKind.Ambiguous:
            ambiguous++;
            Console.WriteLine($"НЕСКОЛЬКО\t{v.VersionRaw}\t{v.Filename}\t{string.Join(" | ", result.Candidates)}");
            break;
        case MatchKind.ContentMismatch:
            mismatch++;
            Console.WriteLine($"НЕ СОВПАЛО\t{v.VersionRaw}\t{v.Filename}\t{string.Join(" | ", result.Candidates)}");
            break;
        default:
            none++;
            break;
    }
    if (matched >= limit) break;
}

Console.WriteLine();
Console.WriteLine($"Итог: восстановлено {matched}, неоднозначных {ambiguous}, не совпало по содержимому {mismatch}, " +
                  $"без кандидата {none}, файла нет {noFile}, имя уже было {hadName}, ошибок обхода {scanErrors}.");
Console.WriteLine(apply ? $"В базу записано: {written}." : "Проба: в базу ничего не записано (--apply для записи).");
return 0;
