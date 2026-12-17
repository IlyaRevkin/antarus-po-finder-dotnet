using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;

// ВЫЛОЖИТЬ ДОКУМЕНТ ИНСТРУКЦИИ НА ХОСТИНГ РУКАМИ.
//
//   dotnet run --project tools/HostingPush -- --file "<путь к файлу>" [--db <база>] [--root <корень диска>]
//   ... --file <путь> --dry — только показать адрес
//   ... --all --dry — проверить наличие и подготовить документы без записи
//   ... --all --apply — добавить только отсутствующие документы
//
// Зачем: документ, положенный на диск прошивок мимо программы, на хостинг сам не уезжает — выкладку
// запускает либо загрузка версии, либо страница «Хранилище». Этот инструмент делает то же самое для
// одного файла или всего диска, тем же кодом (InstructionPublisher), с теми же проверками HTML и тем же блоком
// сервиса в конце документа.
//
// --db по умолчанию — база установленной программы; её КОПИЯ (SQLite занят работающим приложением).
// --root по умолчанию — корень диска прошивок из этой базы; указывать руками нужно только тогда,
// когда файл лежит не на той машине, где стоит программа.

static string? Arg(string[] a, string name)
{
    var i = Array.IndexOf(a, name);
    return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
}

var all = args.Contains("--all");
var dry = args.Contains("--dry");
var apply = args.Contains("--apply");
var file = Arg(args, "--file") ?? "";
var seen = new HashSet<string>();
for (var i = 0; i < args.Length; i++)
{
    if (!seen.Add(args[i]))
    {
        Console.WriteLine("Параметр указан дважды.");
        return 2;
    }
    if (args[i] is "--all" or "--dry" or "--apply") continue;
    if (args[i] is "--root" or "--db" or "--file" && i + 1 < args.Length
        && !string.IsNullOrWhiteSpace(args[i + 1]) && !args[i + 1].StartsWith("--"))
    {
        i++;
        continue;
    }
    Console.WriteLine("Неизвестный параметр или пропущено значение.");
    return 2;
}
if (all ? file.Length > 0 || dry == apply : file.Length == 0 || apply)
{
    Console.WriteLine("Укажите --file <путь> [--dry] или --all (--dry | --apply) [--root <корень>] [--db <база>].");
    return 2;
}
if (!all && !File.Exists(file) && !Directory.Exists(file))
{
    Console.WriteLine($"Не найдено: {file}");
    return 2;
}

var dbPath = Arg(args, "--db") ?? ConfigService.DbPath;
var dbCopy = Path.Combine(Path.GetTempPath(), $"antarus-push-{Guid.NewGuid():N}.db");

S3Settings settings;
string root;
try
{
    File.Copy(dbPath, dbCopy, overwrite: true);
    using var db = new Database(dbCopy);
    var cfg = new ConfigService(db);
    root = Arg(args, "--root") ?? cfg.RootPath();
    if (!string.IsNullOrWhiteSpace(root)) root = Path.GetFullPath(root);
    settings = cfg.S3().ForInstructionRoot(root);
}
catch (Exception ex)
{
    Console.WriteLine($"Не удалось прочитать настройки программы ({dbPath}): {ex.Message}");
    return 2;
}
finally
{
    try { File.Delete(dbCopy); } catch (IOException) { /* временный файл, переживём */ }
}

if (string.IsNullOrWhiteSpace(root))
{
    Console.WriteLine("Корень диска прошивок не задан — укажите --root.");
    return 2;
}

Console.WriteLine($"База:    {dbPath}");
Console.WriteLine($"Корень:  {root}");
if (!all) Console.WriteLine($"Файл:    {file}");
Console.WriteLine($"Папка:   {(settings.KeyFor("") is { Length: > 0 } prefix ? prefix : "корень бакета")}");
Console.WriteLine($"Бакет:   {settings.Bucket} @ {settings.Endpoint}");
Console.WriteLine($"Выкладка настроена: {(settings.CanPublish ? "да" : "НЕТ — ключи или адрес не заполнены")}");

if (all) return settings.CanPublish ? new BatchPush(settings, root, dry).Run() : 1;

var planned = InstructionPublisher.PlannedUrl(settings, file, root);
Console.WriteLine($"Адрес:   {planned ?? "посчитать не от чего (файл вне диска прошивок или адрес не задан)"}");

if (dry) return 0;
if (!settings.CanPublish) return 1;

var warnings = new List<string>();
var publisher = new InstructionPublisher(settings) { Mode = InstructionPublisher.WriteMode.CreateOnly };
var url = publisher.Publish(file, file, root, warnings);

foreach (var w in warnings) Console.WriteLine($"  ! {w}");
Console.WriteLine(url is null ? "Не выложено." : $"Выложено: {url}");
return url is null ? 1 : 0;
