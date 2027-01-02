using System.Text;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;

// ВСЕ СЛУЖБЫ ФИНДЕРА ОДНИМ ФАЙЛОМ, ПО STDIO.
//
//   finder-host --service catalog|loader|storage|remote|knowledge [ключи службы]
//
// Зачем один файл вместо пяти. Каждый отдельный хост тянул за собой полную копию Core и всех её
// зависимостей — пять исполняемых файлов на одну программу и пятикратный вес поставки. Служб
// будет больше, не меньше, поэтому развилка сделана сейчас, пока их пять.
//
// Поведение каждой службы НЕ МЕНЯЕТСЯ ни на букву: те же методы, те же ключи, тот же договор.
// Меняется только то, каким файлом она запускается. Старые имена (catalog-host и прочие) рама
// по-прежнему понимает — обновлять раму и Финдер можно порознь.
//
// Здесь намеренно нет никакой логики, кроме разбора ключей и цикла stdin→stdout: всё остальное
// живёт в Core и проверяется тестами (тестовый проект ссылается на Core и не ссылается на tools).

// stderr настраивается ПЕРВЫМ делом, до любого вывода: отказы разбора ключей печатаются раньше
// всего остального, и именно они нужны вызывающей стороне читаемыми. На первом живом рукопожатии
// с рамой жалоба про недоступный корень пришла кашей — потому что кодировка ставилась ниже по
// файлу, уже после этих проверок.
Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });

static int Usage(string? problem = null)
{
    if (problem is { Length: > 0 }) Console.Error.WriteLine(problem);
    Console.Error.WriteLine("finder-host --service catalog|loader|storage|remote|knowledge [ключи службы]");
    Console.Error.WriteLine("  catalog   [--root <корень ПО>] [--db <база>]");
    Console.Error.WriteLine("  loader    [--loader <путь к SegneticsLoader.Automation.exe>]");
    Console.Error.WriteLine("  storage   [--db <база>]");
    Console.Error.WriteLine("  remote    [--db <база>] [--rustdesk <путь к RustDesk.exe>]");
    Console.Error.WriteLine("  knowledge [--db <база>] [--folder <папка базы знаний>]");
    return 2;
}

string? service = null, root = null, dbPath = null, loaderPath = null, rustDeskPath = null, folder = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--service": case "--root": case "--db": case "--loader": case "--rustdesk": case "--folder":
            var key = args[i];
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i])) return Usage($"У ключа {key} нет значения.");
            switch (key)
            {
                case "--service": service = args[i].Trim().ToLowerInvariant(); break;
                case "--root": root = args[i]; break;
                case "--db": dbPath = args[i]; break;
                case "--loader": loaderPath = args[i]; break;
                case "--rustdesk": rustDeskPath = args[i]; break;
                case "--folder": folder = args[i]; break;
            }
            break;
        default: return Usage($"Неизвестный ключ: {args[i]}");
    }
}

if (service is null) return Usage("Не сказано, какую службу запускать.");

// stdout — строго UTF-8 без BOM: на другом конце потока не обязательно Windows, а кодовая страница
// консоли превратила бы кириллицу в вопросительные знаки ещё до разбора JSON.
var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
Console.SetOut(output);
Console.InputEncoding = Encoding.UTF8;

var database = Path.GetFullPath(dbPath ?? ConfigService.DbPath);

// Снимок базы нужен только каталогу, но закрыть его надо в любом случае — поэтому он объявлен
// здесь и освобождается в finally, а не внутри ветки.
IDisposable? snapshot = null;
try
{
    Func<string, string> handle;
    switch (service)
    {
        case "catalog":
        {
            // Корень не задан — берём тот же, которым пользуется сам Финдер на этой машине:
            // у каждой машины он свой, а рама чужой раскладки дисков не знает.
            root ??= SettingsPeek.Read(database, "root_path")?["root_path"];
            if (string.IsNullOrWhiteSpace(root))
                return Usage("Корень не задан и в настройках Финдера его нет.");
            if (!Directory.Exists(root))
            {
                Console.Error.WriteLine($"Корня нет или он недоступен: {root}");
                return 2;
            }
            if (!File.Exists(database))
            {
                Console.Error.WriteLine($"Базы нет: {database}");
                return 2;
            }

            // Снимок в памяти: рабочую базу не блокирует и записать в неё не может даже при
            // желании — ровно то свойство, ради которого каталог отдаётся «только на чтение».
            var memory = Database.OpenMemorySnapshot(database);
            snapshot = memory;
            var configuredRoot = new ConfigService(memory, createDirectories: false).RootPath();
            var catalog = new CatalogService(
                () => memory.GetAllFwVersionsWithNames(includeArchived: true),
                new CatalogFiles(root!, configuredRoot))
            {
                OnInternalError = ex => Console.Error.WriteLine("Внутренняя ошибка: " + ex),
            };
            handle = catalog.Handle;
            break;
        }

        case "loader":
        {
            var loader = new LoaderStatusService(() => loaderPath)
            {
                // Полный текст исключения почти всегда содержит путь, а наружу пути не уходят: он
                // идёт в свой stderr, который вызывающая сторона читает только при поломке.
                OnInternalError = ex => Console.Error.WriteLine(ex),
            };
            handle = loader.Handle;
            break;
        }

        case "storage":
        {
            var storage = new StorageStatusService(() =>
            {
                // Нечитаемая база — это «настроек нет», а не поломка службы: рама покажет
                // «хранилище не настроено», и человек пойдёт на нужную страницу, а не искать
                // отказавшую службу.
                try { return StorageFacts.Read(database); }
                catch (Exception ex) { Console.Error.WriteLine(ex); return null; }
            })
            {
                OnInternalError = ex => Console.Error.WriteLine(ex),
            };
            handle = storage.Handle;
            break;
        }

        case "remote":
        {
            var remote = new RemoteAccessStatusService(
                () => rustDeskPath,
                () =>
                {
                    // Нечитаемая база — это «реквизиты неизвестны», а не поломка службы.
                    try { return RemoteAccessSettings.Read(database); }
                    catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name); return null; }
                })
            {
                ConfirmHelp = LocalHelp.Confirm,
                LaunchClient = LocalHelp.Launch,
                OnInternalError = ex => Console.Error.WriteLine(ex.GetType().Name),
            };
            handle = remote.Handle;
            break;
        }

        case "knowledge":
        {
            var knowledge = new KnowledgeService(() =>
            {
                if (folder is { Length: > 0 }) return folder;

                // Папка вычисляется на каждый запрос, а не один раз на запуске: общий диск
                // отваливается и возвращается, и служба, решившая на старте «папки нет», была бы
                // неправа до перезапуска.
                try
                {
                    var settings = SettingsPeek.Read(database, "root_path", "knowledge_folder");
                    return KnowledgeBase.FolderFor(settings?["root_path"], settings?["knowledge_folder"]);
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); return null; }
            })
            {
                OnInternalError = ex => Console.Error.WriteLine(ex),
            };
            handle = knowledge.Handle;
            break;
        }

        default:
            return Usage($"Неизвестная служба: {service}");
    }

    while (Console.In.ReadLine() is { } line)
    {
        if (line.Trim().Length == 0) continue;
        Console.Out.WriteLine(handle(line));
    }
    return 0;
}
catch (Exception ex)
{
    // Сюда попадает только то, что случилось ДО цикла (не открылась база) или с самим потоком:
    // ошибку отдельного запроса обрабатывает сама служба и отвечает на неё строкой-отказом.
    Console.Error.WriteLine("Ошибка: " + ex.Message);
    return 1;
}
finally
{
    snapshot?.Dispose();
}
