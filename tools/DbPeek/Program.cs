using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;

// ПОСМОТРЕТЬ В БАЗУ ГЛАЗАМИ, НЕ ОТКРЫВАЯ ПРОГРАММУ.
//
//   db-peek --sql "SELECT ..." [--db <база>]
//
// Зачем: вопросы вида «почему у этой версии такой номер» и «почему её нет в списке» решаются
// одним взглядом на строки, а не чтением кода по кругу. Работает по СНИМКУ базы в памяти:
// рабочую базу не блокирует и записать в неё ничего не может даже при желании.
//
// Разрешён только SELECT — ровно один оператор, без точки с запятой внутри. Это не «защита от
// злоумышленника» (кто запускает утилиту, тот и так всё может), а защита от опечатки в длинной
// строке, которая в снимке прошла бы молча, а в привычке осталась бы.

static int Usage()
{
    Console.Error.WriteLine("db-peek --sql \"SELECT ...\" [--db <база>]");
    return 2;
}

string? sql = null, dbPath = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--sql": case "--db":
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i])) return Usage();
            if (args[i - 1] == "--sql") sql = args[i]; else dbPath = args[i];
            break;
        default: return Usage();
    }
}

if (string.IsNullOrWhiteSpace(sql)) return Usage();
var trimmed = sql.Trim().TrimEnd(';');
if (!trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) || trimmed.Contains(';'))
{
    Console.Error.WriteLine("Разрешён ровно один SELECT.");
    return 2;
}

var path = Path.GetFullPath(dbPath ?? ConfigService.DbPath);
if (!File.Exists(path))
{
    Console.Error.WriteLine($"Базы нет: {path}");
    return 2;
}

try
{
    using var db = Database.OpenMemorySnapshot(path);
    using var reader = db.ExecuteSelect(trimmed);
    var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
    Console.WriteLine(string.Join(" | ", names));
    var rows = 0;
    while (reader.Read())
    {
        var values = Enumerable.Range(0, reader.FieldCount)
            .Select(i => reader.IsDBNull(i) ? "" : reader.GetValue(i)?.ToString() ?? "");
        Console.WriteLine(string.Join(" | ", values));
        rows++;
    }
    Console.WriteLine($"строк: {rows}");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("Ошибка: " + ex.Message);
    return 1;
}
