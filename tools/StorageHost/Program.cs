using System.Text;
using AntarusPoFinder.Core.Services;

// ХРАНИЛИЩЕ НА ХОСТИНГЕ НАРУЖУ, ПО STDIO. ТОЛЬКО СОСТОЯНИЕ.
//
//   storage-host [--db <путь к po_finder.db>]
//
// Третья служба Финдера после каталога и Лоадера. Отвечает на единственный вопрос: можно ли
// сейчас выкладывать и, если нет, чего не хватает. Выкладки здесь нет и не предполагается —
// публикует Финдер, который знает, ЧТО публиковать; раме это знать незачем.
//
// Реквизиты наружу не уходят вовсе: служба получает не настройки, а StorageFacts — набор «да/нет»,
// в котором секрет негде хранить. База читается своим соединением в режиме ReadOnly, чтобы хост
// новой версии не перенёс вперёд схему базы установленного рядом Финдера постарше.

Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });

static int Usage()
{
    Console.Error.WriteLine("storage-host [--db <путь к po_finder.db>]");
    return 2;
}

var databasePath = ConfigService.DbPath;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--db":
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i])) return Usage();
            databasePath = args[i];
            break;
        default: return Usage();
    }
}

var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
Console.SetOut(output);
Console.InputEncoding = Encoding.UTF8;

var service = new StorageStatusService(() =>
{
    // Нечитаемая база — это «настроек нет», а не поломка службы: рама должна показать «хранилище
    // не настроено», и человек пойдёт на страницу «Хранилище», а не искать отказавшую службу.
    try { return StorageFacts.Read(databasePath); }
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
