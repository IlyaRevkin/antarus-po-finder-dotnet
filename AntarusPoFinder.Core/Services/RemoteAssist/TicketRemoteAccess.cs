using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Infrastructure;

namespace AntarusPoFinder.Core.Services.RemoteAssist;

public static class TicketRemoteAccess
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    public const string ManualRequestMarker = "[Нужна удалённая помощь]";

    public static string Encrypt(string password) =>
        "enc:" + Convert.ToBase64String(ConfigFileCrypto.Encrypt(password));

    public static string Decrypt(string? encrypted)
    {
        if (encrypted?.StartsWith("enc:", StringComparison.Ordinal) != true) return "";
        try { return ConfigFileCrypto.TryDecrypt(Convert.FromBase64String(encrypted[4..])) ?? ""; }
        catch (FormatException) { return ""; }
    }

    // Validate at every persistence boundary: plaintext and damaged ciphertext never travel.
    public static string ValidCiphertext(string? encrypted) =>
        string.IsNullOrEmpty(Decrypt(encrypted)) ? "" : encrypted!;

    public static bool IsOpen(Ticket? ticket, DateTimeOffset? now = null) =>
        ticket is { Type: TicketType.FwBug } && ticket.Status != TicketStatus.Closed &&
        !string.IsNullOrWhiteSpace(ticket.RustDeskId) &&
        DateTimeOffset.TryParse(ticket.RemoteAccessExpiresAt, out var expires) &&
        expires > (now ?? DateTimeOffset.UtcNow) && Decrypt(ticket.RemoteAccessPassword).Length > 0;

    public static bool CanGrant(Ticket ticket, string role, string user, string machine) =>
        ticket.Type == TicketType.FwBug && ticket.Status != TicketStatus.Closed &&
        role == TicketVisibility.Naladchik &&
        string.Equals(ticket.CreatedBy, user, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(ticket.MachineName, machine, StringComparison.OrdinalIgnoreCase);

    public static bool CanIssueManualRequest(Ticket? ticket, string role, string user, string machine) =>
        ticket is { Type: TicketType.FwBug, Status: not TicketStatus.Closed } &&
        (role == TicketVisibility.Naladchik || AppSessions.IsAdmin(role)) &&
        string.Equals(ticket.CreatedBy, user, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(ticket.MachineName, machine, StringComparison.OrdinalIgnoreCase);

    public static bool HasManualRequest(Ticket? ticket) => ticket is not null &&
        (Guid.TryParseExact(ticket.ManualRequestId, "N", out _) ||
         (string.IsNullOrEmpty(ticket.ManualRequestId) && string.IsNullOrWhiteSpace(ticket.RemoteAccessUpdatedAt) &&
          ticket.Text?.StartsWith(ManualRequestMarker, StringComparison.Ordinal) == true));

    /// <summary>Только явно запрошенная наладчиком свежая помощь; одного сохранённого ID
    /// недостаточно для инициативного подключения. Настройки RustDesk не меняются.</summary>
    public static bool CanRequestManualApproval(Ticket? ticket, DateTimeOffset? now = null)
    {
        if (ticket is not { Type: TicketType.FwBug, Status: not TicketStatus.Closed } ||
            string.IsNullOrWhiteSpace(ticket.RustDeskId) || !ticket.RustDeskId.All(char.IsAsciiDigit) ||
            !HasManualRequest(ticket)) return false;
        if (!string.IsNullOrEmpty(ticket.ManualRequestId))
            return string.IsNullOrEmpty(ticket.RemoteAccessPassword) &&
                DateTimeOffset.TryParse(ticket.RemoteAccessExpiresAt, out var expires) &&
                expires > (now ?? DateTimeOffset.UtcNow) && expires <= (now ?? DateTimeOffset.UtcNow) + Lifetime;
        if ((ticket.CreatedByRole != TicketVisibility.Naladchik && !AppSessions.IsAdmin(ticket.CreatedByRole)) ||
            !DateTime.TryParse(ticket.CreatedAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var created)) return false;
        var when = new DateTimeOffset(created.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(created, DateTimeKind.Local) : created);
        var age = (now ?? DateTimeOffset.UtcNow) - when;
        return age >= TimeSpan.Zero && age <= Lifetime;
    }

    public static bool ProgrammerCanRequest(Ticket? ticket, string role, DateTimeOffset? now = null) =>
        (role == TicketVisibility.Programmer || AppSessions.IsAdmin(role)) &&
        CanRequestManualApproval(ticket, now) && !IsOpen(ticket, now);

    public static bool CanRevokeManualRequest(Ticket? ticket, string role, string user, string machine, DateTimeOffset? now = null) =>
        ticket is not null && (role == TicketVisibility.Naladchik || AppSessions.IsAdmin(role)) &&
        string.Equals(ticket.CreatedBy, user, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(ticket.MachineName, machine, StringComparison.OrdinalIgnoreCase) &&
        CanRequestManualApproval(ticket, now) && !IsOpen(ticket, now);

    public static string DescribeAvailability(Ticket ticket, string role, bool sandbox, bool hosting,
        DateTimeOffset? now = null)
    {
        if (sandbox) return "Тестовая копия не синхронизирует тикеты и не управляет RustDesk. Откройте настоящий тикет в обычном Finder.";
        if (hosting) return IsOpen(ticket, now) ? "Доступ открыт до " + DateTimeOffset.Parse(ticket.RemoteAccessExpiresAt).ToLocalTime().ToString("HH:mm") : "Сеанс подключения: одноразовый пароль использован.";
        if (ticket.Status == TicketStatus.Closed) return "Тикет закрыт, удалённое подключение недоступно.";
        if (!string.IsNullOrWhiteSpace(ticket.RemoteAccessUpdatedAt) && !IsOpen(ticket, now) && !CanRequestManualApproval(ticket, now)) return "Удалённый доступ или запрос закрыт либо истёк.";
        if (role != TicketVisibility.Programmer && !AppSessions.IsAdmin(role))
        {
            if (CanRequestManualApproval(ticket, now)) return "Запрос помощи отправлен. Подтвердите подключение в RustDesk на этом компьютере.";
            return IsOpen(ticket, now) ? "Доступ открыт. Подключиться может программист." : "Доступ ещё не открыт. Его открывает автор тикета на своём компьютере.";
        }
        if (string.IsNullOrWhiteSpace(ticket.RustDeskId)) return "ID RustDesk не указан. Попросите наладчика открыть доступ.";
        if (CanRequestManualApproval(ticket, now)) return "Наладчик запросил помощь. Можно запросить подключение с подтверждением на его компьютере.";
        if (!DateTimeOffset.TryParse(ticket.RemoteAccessExpiresAt, out var expires)) return "Доступ ещё не открыт. Попросите наладчика открыть его в этом тикете.";
        if (expires <= (now ?? DateTimeOffset.UtcNow)) return "Срок доступа истёк. Попросите наладчика открыть его снова.";
        if (string.IsNullOrWhiteSpace(Decrypt(ticket.RemoteAccessPassword))) return "Одноразовый доступ недоступен или уже использован. Попросите наладчика открыть его снова.";
        return "Доступ открыт. Можно подключиться через RustDesk.";
    }

    public static string BuildConnectArguments(Ticket ticket)
    {
        if (!IsOpen(ticket)) throw new InvalidOperationException("Удалённый доступ закрыт или истёк. Попросите наладчика открыть его снова.");
        return RustDeskService.BuildConnectArguments(ticket.RustDeskId, Decrypt(ticket.RemoteAccessPassword));
    }
}
