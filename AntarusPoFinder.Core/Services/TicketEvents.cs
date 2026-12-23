namespace AntarusPoFinder.Core.Services;

/// <summary>Событие тикета (создание или смена статуса), одно на файл. Каждое событие — свой файл
/// в общей папке на сетевом диске (maildir-стиль), а не строки в одном общем журнале: несколько
/// компьютеров пишут независимо и одновременно, и добавление отдельных файлов не требует
/// блокировок/чтения-изменения-записи одного файла по SMB, в отличие от единого append-only лога.
/// Идемпотентно на приёме (см. Database.InsertTicketIfMissing/ApplyTicketStatusIfNewer), так что
/// повторная обработка одного и того же файла — не проблема.</summary>
public record TicketEvent(
    string EventId, string TicketId, string EventType,
    string? TicketType, string? Text, string Status,
    string CreatedBy, string CreatedByRole, string At,
    // Критичность и ссылка на прошивку — только у багов прошивок. Со значениями по умолчанию,
    // чтобы события, лежащие на диске с прошлой версии, разбирались по-прежнему, а не терялись целиком.
    string? Severity = null, string? FwSyncId = null, string? FwLabel = null, string? RustDeskId = null,
    string? MachineName = null, string? RemoteAccessPassword = null,
    string? RemoteAccessExpiresAt = null, string? RemoteAccessUpdatedAt = null, string? ManualRequestId = null)
{
    public override string ToString() => $"TicketEvent {{ TicketId = {TicketId}, EventType = {EventType}, RemoteAccessPassword = <скрыт> }}";
}

/// <summary>Имя файла события и готовые события, которые умеет строить не только приложение.
///
/// Лежит в Core, а не рядом с TicketSyncService в App, по одной причине: тикеты закрывает ещё и
/// консольный tools/TicketClose — тот, кто их чинит, сидит без офисного сетевого диска и без WPF.
/// Пока формат жил в App, закрытие из консоли доходило только до локальной базы, а у коллег тикет
/// оставался открытым (S3-канал для тикетов выключен, см. S3TicketStorage.CanSync).</summary>
public static class TicketEvents
{
    public static string FileNameFor(TicketEvent ev) =>
        $"{DateTime.UtcNow:yyyyMMdd_HHmmssfff}_{ev.EventType}_{ev.EventId}.json";

    public static (string Filename, string Payload) BuildStatus(string ticketId, string status,
        string by, string role, string atIso)
    {
        var ev = new TicketEvent(Guid.NewGuid().ToString(), ticketId, "status", null, null, status, by, role, atIso);
        return (FileNameFor(ev), System.Text.Json.JsonSerializer.Serialize(ev));
    }
}
