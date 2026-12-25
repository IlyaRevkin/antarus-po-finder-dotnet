using System.Text;
using AntarusPoFinder.Core.Services;

// БАЗА ЗНАНИЙ НАРУЖУ, ПО STDIO. ТОЛЬКО ЧТЕНИЕ.
//
//   knowledge-host [--db <путь к po_finder.db>] [--folder <папка базы знаний>]
//
// Пятая служба Финдера. Отдаёт вики предприятия всем частям Лаб: перечень статей, текст статьи и
// поиск. Писать не умеет вовсе — правка идёт через Финдер, где видно, что именно затираешь.
//
// Папка берётся так же, как её видит сама страница базы знаний: настройка knowledge_folder, а если
// она пуста — подпапка общего диска. База читается своим соединением в режиме ReadOnly, чтобы хост
// новой версии не перенёс вперёд схему базы установленного рядом Финдера постарше.

Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });

static int Usage()
{
    Console.Error.WriteLine("knowledge-host [--db <путь к po_finder.db>] [--folder <папка базы знаний>]");
    return 2;
}

var databasePath = ConfigService.DbPath;
string? folder = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--db":
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i])) return Usage();
            databasePath = args[i];
            break;
        case "--folder":
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i])) return Usage();
            folder = args[i];
            break;
        default: return Usage();
    }
}

var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
Console.SetOut(output);
Console.InputEncoding = Encoding.UTF8;

var service = new KnowledgeService(() =>
{
    if (folder is { Length: > 0 }) return folder;

    // Папка вычисляется на каждый запрос, а не один раз на запуске: общий диск отваливается и
    // возвращается, и служба, решившая на старте «папки нет», была бы неправа до перезапуска.
    try
    {
        var settings = SettingsPeek.Read(Path.GetFullPath(databasePath), "root_path", "knowledge_folder");
        return KnowledgeBase.FolderFor(settings?["root_path"], settings?["knowledge_folder"]);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex);
        return null;
    }
})
{
    OnInternalError = ex => Console.Error.WriteLine(ex),
};

string? line;
while ((line = Console.In.ReadLine()) is not null)
{
    if (line.Trim().Length == 0) continue;
    Console.Out.WriteLine(service.Handle(line));
}
return 0;
