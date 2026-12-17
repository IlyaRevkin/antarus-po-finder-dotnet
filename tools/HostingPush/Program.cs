using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;

// ВЫЛОЖИТЬ ДОКУМЕНТ ИНСТРУКЦИИ НА ХОСТИНГ РУКАМИ.
//
//   dotnet run --project tools/HostingPush -- --file "<путь к файлу>" [--db <база>] [--root <корень диска>]
//   ... --dry — только показать, какой ключ и адрес получатся, ничего не отправлять
//
// Зачем: документ, положенный на диск прошивок мимо программы, на хостинг сам не уезжает — выкладку
// запускает либо загрузка версии, либо страница «Хранилище». Этот инструмент делает то же самое для
// одного файла, тем же кодом (InstructionPublisher), с теми же проверками HTML и тем же блоком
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

var file = Arg(args, "--file");
if (string.IsNullOrWhiteSpace(file))
{
    Console.WriteLine("Нужен --file <путь к документу инструкции>.");
    return 2;
}
if (!File.Exists(file) && !Directory.Exists(file))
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
    settings = cfg.S3();
    root = Arg(args, "--root") ?? cfg.RootPath();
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
Console.WriteLine($"Файл:    {file}");
Console.WriteLine($"Бакет:   {settings.Bucket} @ {settings.Endpoint}");
Console.WriteLine($"Выкладка настроена: {(settings.CanPublish ? "да" : "НЕТ — ключи или адрес не заполнены")}");

var planned = InstructionPublisher.PlannedUrl(settings, file, root);
Console.WriteLine($"Адрес:   {planned ?? "посчитать не от чего (файл вне диска прошивок или адрес не задан)"}");

if (args.Contains("--dry")) return 0;
if (!settings.CanPublish) return 1;

var warnings = new List<string>();
var publisher = new InstructionPublisher(settings);
var url = publisher.Publish(file, file, root, warnings);

foreach (var w in warnings) Console.WriteLine($"  ! {w}");
Console.WriteLine(url is null ? "Не выложено." : $"Выложено: {url}");
return url is null ? 1 : 0;
