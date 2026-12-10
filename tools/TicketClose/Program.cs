// Закрыть тикеты в хранилище на хостинге.
//
// Зачем отдельный инструмент. Закрывает тикеты обычно человек на странице «Тикеты», но тот, кто их
// чинит, до сетевого диска конторы не достаёт (ровно об этом и заведена TicketStorageSync). Способ,
// описанный в её doc-комментарии, — положить в бакет объект тикета со status: closed и более
// поздним updatedAt — здесь и делается, только не руками, а тем же кодом, которым это делает само
// приложение: Serialize/RelativeKeyFor/S3TicketStorage. Рабочие машины подтянут закрытие сами.
//
// Запуск:
//   dotnet run --project tools/TicketClose -- <путь к базе> <id тикета> [<id> …]
//   dotnet run --project tools/TicketClose -- <путь к базе> --list
//
// База нужна как ИСТОЧНИК двух вещей: реквизитов хранилища и самих тикетов (текст, автор, даты) —
// объект в бакете обязан быть целым тикетом, а не огрызком «id + статус», иначе машина, у которой
// этого тикета ещё нет, получит пустышку.
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

if (args.Length < 2)
{
    Console.Error.WriteLine("Использование: TicketClose <путь к базе> <id тикета> [<id> …] | --list");
    return 2;
}

var dbPath = args[0];
if (!File.Exists(dbPath)) { Console.Error.WriteLine($"Базы нет: {dbPath}"); return 2; }

using var db = new Database(dbPath);
var cfg = new ConfigService(db);

if (args[1] == "--list")
{
    foreach (var t in db.GetTickets().Where(TicketBoard.IsActive))
        Console.WriteLine($"{t.Id} | {t.Type} | {t.CreatedBy} | {t.CreatedAt} | {Head(t.Text)}");
    return 0;
}

var s3 = cfg.S3();
if (!s3.CanPublish) { Console.Error.WriteLine("Реквизиты хранилища не настроены — закрывать нечем."); return 3; }
var storage = new S3TicketStorage(s3);

var failed = 0;
foreach (var id in args.Skip(1))
{
    var ticket = db.GetTickets().FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
    if (ticket is null) { Console.Error.WriteLine($"НЕТ ТАКОГО: {id}"); failed++; continue; }

    // Время местное и БЕЗ часового пояса — как во всей программе (см. предупреждение в
    // TicketStorageSync). Берём заведомо более позднее, иначе правку сочтут устаревшей.
    var at = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff");
    ticket.Status = TicketStatus.Closed;
    ticket.UpdatedAt = at;
    db.ApplyTicketStatusIfNewer(ticket.Id, TicketStatus.Closed, at);

    var comments = db.GetTicketComments(ticket.Id);
    var error = await storage.PutAsync(TicketStorageSync.RelativeKeyFor(ticket),
        TicketStorageSync.Serialize(ticket, comments));
    if (error is not null) { Console.Error.WriteLine($"НЕ УШЁЛ {id}: {error}"); failed++; continue; }
    Console.WriteLine($"закрыт {id} | {Head(ticket.Text)}");
}

Console.WriteLine(failed == 0 ? "Готово." : $"Готово, с ошибками: {failed}");
return failed == 0 ? 0 : 1;

static string Head(string text)
{
    var line = (text ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
    return line.Length <= 70 ? line : line[..70] + "…";
}
