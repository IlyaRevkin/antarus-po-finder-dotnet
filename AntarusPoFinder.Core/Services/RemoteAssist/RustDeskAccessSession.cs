namespace AntarusPoFinder.Core.Services.RemoteAssist;

public interface IRustDeskAccessHost
{
    Task<string> GenerateTemporaryPasswordAsync();
    Task ConsumeAsync();
    Task<int> ConnectionCountAsync();
    Task RevokeAsync();
}

/// <summary>One grant, one native temporary password, bounded lifetime.
/// On the first observed connection rotate immediately so the published credential cannot reconnect.
/// The established connection lasts until disconnect, explicit revoke or expiry.</summary>
public sealed class RustDeskAccessSession(IRustDeskAccessHost host, DateTimeOffset expiresAt)
{
    public bool Consumed { get; private set; }
    public bool Closed { get; private set; }
    public string EncryptedPassword { get; private set; } = "";

    public async Task OpenAsync()
    {
        if (Closed || EncryptedPassword.Length != 0) throw new InvalidOperationException("Доступ уже выдан.");
        var password = await host.GenerateTemporaryPasswordAsync();
        if (password.Length < 10 || password.Any(c => !char.IsAsciiLetterOrDigit(c)))
            throw new IOException("RustDesk не выдал временный пароль нужной длины.");
        EncryptedPassword = TicketRemoteAccess.Encrypt(password);
    }

    public async Task TickAsync(DateTimeOffset now)
    {
        if (Closed) return;
        if (now >= expiresAt) { await CloseAsync(); return; }
        var connections = await host.ConnectionCountAsync();
        if (connections > 1) { await CloseAsync(); return; }
        if (!Consumed && connections > 0)
        {
            await host.ConsumeAsync();
            Consumed = true;
            EncryptedPassword = "";
        }
        else if (Consumed && connections == 0) await CloseAsync();
    }

    public async Task CloseAsync()
    {
        if (Closed) return;
        await host.RevokeAsync();
        EncryptedPassword = "";
        Closed = true;
    }

    public async Task RunUntilClosedAsync(Task closeSignal, Func<Task> onConsumed,
        Func<DateTimeOffset>? clock = null)
    {
        var notified = false;
        try
        {
            while (!Closed)
            {
                if (await Task.WhenAny(closeSignal, Task.Delay(250)) == closeSignal) break;
                await TickAsync((clock ?? (() => DateTimeOffset.UtcNow))());
                if (Consumed && !notified)
                {
                    notified = true;
                    await onConsumed();
                }
            }
        }
        finally { await CloseAsync(); }
    }
}
