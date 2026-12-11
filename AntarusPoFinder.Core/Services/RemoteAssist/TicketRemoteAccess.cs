using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Infrastructure;

namespace AntarusPoFinder.Core.Services.RemoteAssist;

public static class TicketRemoteAccess
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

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

    public static string BuildConnectArguments(Ticket ticket)
    {
        if (!IsOpen(ticket)) throw new InvalidOperationException("Удалённый доступ закрыт или истёк. Попросите наладчика открыть его снова.");
        return RustDeskService.BuildConnectArguments(ticket.RustDeskId, Decrypt(ticket.RemoteAccessPassword));
    }
}
