using System.Text;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;

// КАТАЛОГ ПРОШИВОК НАРУЖУ, ПО STDIO. ТОЛЬКО ЧТЕНИЕ.
//
//   catalog-host [--root <корень ПО>] [--db <база>]
//
// Первый шаг интеграции с «Амперус Лаб»: Лаб читает каталог Finder через этот процесс, а не лезет
// в базу напрямую. Одна входная строка — один запрос JSON, одна выходная — один ответ (JSON Lines,
// UTF-8). Конец входного потока завершает процесс.
//
// Методы: catalog.list, catalog.get, catalog.verify. Протокол, коды ошибок и то, почему наружу не
// уходит ни одного пути, — в AntarusPoFinder.Core/Services/ServiceProtocol.cs и CatalogSubject.cs.
//
// Здесь НАМЕРЕННО нет никакой логики, кроме чтения stdin и записи stdout: всё остальное живёт в
// Core и проверяется тестами (тестовый проект ссылается на Core и не ссылается на tools).
//
// Корень файлов задаётся ОДИН РАЗ, ключом --root. В запросах путей нет вовсе, и запрос с путём
// отклоняется с кодом path_rejected: иначе процесс превратился бы в «прочитай мне вот этот файл».

// stderr настраивается ПЕРВЫМ делом, до любого вывода: отказы разбора ключей и «корня нет»
// печатаются раньше всего остального, и именно они нужны вызывающей стороне читаемыми. На первом
// живом рукопожатии с рамой платформы жалоба про недоступный корень пришла кашей — потому что
// кодировка ставилась ниже по файлу, уже после этих проверок.
Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });

static int Usage()
{
    Console.Error.WriteLine("catalog-host [--root <корень ПО>] [--db <база>]");
    return 2;
}

string? root = null, dbPath = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--root": case "--db":
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i])) return Usage();
            if (args[i - 1] == "--root") root = args[i]; else dbPath = args[i];
            break;
        default: return Usage();
    }
}

// Корень не задан — берём тот же, которым пользуется сам Финдер на этой машине. Раньше ключ был
// обязательным, и рама, не знающая чужой раскладки дисков, запустить службу не могла вовсе:
// у каждой машины корень свой, а знает его база Финдера. Читаем её тем же способом, что и прочие
// службы (SettingsPeek) — своим соединением и без переноса схемы вперёд.
root ??= SettingsPeek.Read(Path.GetFullPath(dbPath ?? ConfigService.DbPath), "root_path")?["root_path"];

if (string.IsNullOrWhiteSpace(root))
{
    Console.Error.WriteLine("Корень не задан и в настройках Финдера его нет.");
    return 2;
}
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

// stdout — строго UTF-8 без BOM: на другом конце потока не обязательно Windows, а кодовая страница
// консоли превратила бы кириллицу в вопросительные знаки ещё до разбора JSON.
var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
Console.SetOut(output);
Console.InputEncoding = Encoding.UTF8;


try
{
    // Снимок в памяти: рабочую базу не блокирует и записать в неё не может даже при желании —
    // ровно то свойство, ради которого агент и отдаёт каталог «только на чтение».
    using var snapshot = Database.OpenMemorySnapshot(db);
    var configuredRoot = new ConfigService(snapshot, createDirectories: false).RootPath();
    var service = new CatalogService(
        () => snapshot.GetAllFwVersionsWithNames(includeArchived: true),
        new CatalogFiles(root!, configuredRoot))
    {
        // Наружу уходит только тип исключения, а разбираться потом надо по тексту — пишем его в
        // stderr: этот поток наш, внешняя сторона читает stdout.
        OnInternalError = ex => Console.Error.WriteLine("Внутренняя ошибка: " + ex),
    };

    while (Console.ReadLine() is { } line)
    {
        if (string.IsNullOrWhiteSpace(line)) continue;
        Console.WriteLine(service.Handle(line));
    }
    return 0;
}
catch (Exception ex)
{
    // Сюда попадает только то, что случилось ДО цикла (не открылась база) или с самим потоком:
    // ошибку отдельного запроса обрабатывает CatalogService и отвечает на неё строкой-отказом.
    Console.Error.WriteLine("Ошибка: " + ex.Message);
    return 1;
}
