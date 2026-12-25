using System.Text;
using AntarusPoFinder.Core.Services;

// ЛОАДЕР НАРУЖУ, ПО STDIO. ТОЛЬКО НАБЛЮДЕНИЕ.
//
//   loader-host [--loader <путь к SegneticsLoader.Automation.exe>]
//
// Вторая служба платформы после каталога. Segnetics Loader Automation — чужая программа, научить
// её общему приветствию нельзя, поэтому рама говорит с НАШЕЙ службой, а та уже знает, где Loader
// лежит и какой он.
//
// Методы: service.hello, loader.status. Заливки здесь НЕТ и до поры не будет: замок, который не
// даёт запустить две загрузки сразу, сегодня действует внутри одного процесса, а Loader физически
// один на машину. Подробности — в LoaderStatusService.
//
// Путь к Loader задаётся ОДИН РАЗ ключом; в запросах путей нет вовсе, и наружу они не уходят.

Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });

static int Usage()
{
    Console.Error.WriteLine("loader-host [--loader <путь к SegneticsLoader.Automation.exe>]");
    return 2;
}

string? loaderPath = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--loader":
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i])) return Usage();
            loaderPath = args[i];
            break;
        default: return Usage();
    }
}

var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
Console.SetOut(output);
Console.InputEncoding = Encoding.UTF8;

var service = new LoaderStatusService(() => loaderPath)
{
    // Полный текст исключения почти всегда содержит путь, а наружу пути не уходят: он идёт в свой
    // stderr, который вызывающая сторона читает только при поломке.
    OnInternalError = ex => Console.Error.WriteLine(ex),
};

string? line;
while ((line = Console.In.ReadLine()) is not null)
{
    if (line.Trim().Length == 0) continue;
    Console.Out.WriteLine(service.Handle(line));
}
return 0;
