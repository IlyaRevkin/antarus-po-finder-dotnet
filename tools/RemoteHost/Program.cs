using System.Text;
using AntarusPoFinder.Core.Services;

// УДАЛЁННАЯ ПОМОЩЬ НАРУЖУ, ПО STDIO. ТОЛЬКО СОСТОЯНИЕ.
//
//   remote-host [--db <путь к po_finder.db>] [--rustdesk <путь к RustDesk.exe>]
//
// Четвёртая служба Финдера. Отвечает: установлен ли клиент, какой версии и заполнены ли реквизиты.
// Ни идентификатора машины, ни адресов сервера, ни ключа в ответах нет — подробности в
// RemoteAccessStatusService. Начать сеанс отсюда нельзя: согласие даёт человек за тем компьютером.

Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });

static int Usage()
{
    Console.Error.WriteLine("remote-host [--db <путь к po_finder.db>] [--rustdesk <путь к RustDesk.exe>]");
    return 2;
}

var databasePath = ConfigService.DbPath;
string? rustDeskPath = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--db":
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i])) return Usage();
            databasePath = args[i];
            break;
        case "--rustdesk":
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i])) return Usage();
            rustDeskPath = args[i];
            break;
        default: return Usage();
    }
}

var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
Console.SetOut(output);
Console.InputEncoding = Encoding.UTF8;

var service = new RemoteAccessStatusService(
    () => rustDeskPath,
    () =>
    {
        // Нечитаемая база — это «реквизиты неизвестны», а не поломка службы.
        try { return RemoteAccessSettings.Read(databasePath); }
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
