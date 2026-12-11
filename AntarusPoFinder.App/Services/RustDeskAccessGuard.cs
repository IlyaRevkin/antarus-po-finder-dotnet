using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using AntarusPoFinder.Core.Services.RemoteAssist;

namespace AntarusPoFinder.App.Services;

/// <summary>Separate lifetime owner: stdin EOF revokes even if Finder crashes.
/// The command line contains only a mode switch. Pipe messages containing secrets are encrypted.</summary>
public static class RustDeskAccessGuard
{
    public sealed class Bootstrap
    {
        public string Rendezvous { get; set; } = "";
        public string Relay { get; set; } = "";
        public string Key { get; set; } = "";
        public override string ToString() => "RustDeskBootstrap { Key = <скрыт> }";
    }

    public sealed class Grant
    {
        public string Id { get; set; } = "";
        public string Password { get; set; } = "";
        public string ExpiresAt { get; set; } = "";
        public override string ToString() => "RustDeskGrant { Password = <скрыт> }";
    }

    private sealed class Host(RustDeskIpc ipc) : IRustDeskAccessHost
    {
        public async Task<string> GenerateTemporaryPasswordAsync()
        {
            await ipc.RotatePasswordAsync();
            return await ipc.GetConfigAsync("temporary-password");
        }
        public Task<int> ConnectionCountAsync() => ipc.ConnectionCountAsync();
        public async Task ConsumeAsync()
        {
            await ipc.SetOptionsAsync(new() { ["approve-mode"] = "click" });
            await ipc.RotatePasswordAsync();
        }
        public Task RevokeAsync() => ipc.RevokeAsync();
    }

    public static async Task<int> RunAsync()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        Process? server = null;
        RustDeskIpc? ipc = null;
        RustDeskAccessSession? session = null;
        var touched = false;
        using var machineGrant = new Mutex(false, @"Local\AntarusPoFinder_RustDeskGrant");
        var ownsGrant = false;
        try
        {
            try { ownsGrant = machineGrant.WaitOne(0); }
            catch (AbandonedMutexException) { ownsGrant = true; }
            if (!ownsGrant) throw new IOException();
            var line = await input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var settings = JsonSerializer.Deserialize<Bootstrap>(TicketRemoteAccess.Decrypt(line))
                           ?? throw new IOException();
            var exe = RustDeskService.ResolveExe(null) ?? throw new FileNotFoundException();
            // --server runs the portable incoming host without opening the RustDesk window.
            // An existing installed host is reused through IPC.
            try { ipc = await RustDeskIpc.ConnectAsync(); }
            catch (IOException)
            {
                server = Process.Start(new ProcessStartInfo(exe, "--server")
                    { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
                for (var attempt = 0; attempt < 20 && ipc is null; attempt++)
                {
                    try { ipc = await RustDeskIpc.ConnectAsync(); }
                    catch (IOException) { await Task.Delay(200); }
                }
            }
            if (ipc is null) throw new IOException();
            // Refuse to replace an unrelated, already active remote session.
            if (await ipc.ConnectionCountAsync() != 0) throw new IOException();
            touched = true;
            await ipc.SetOptionsAsync(new()
            {
                ["custom-rendezvous-server"] = settings.Rendezvous,
                ["relay-server"] = settings.Relay,
                ["key"] = settings.Key,
                ["stop-service"] = "Y",
                ["approve-mode"] = "click",
                ["verification-method"] = "use-temporary-password",
                ["temporary-password-length"] = "10",
                ["enable-remote-restart"] = "N",
                ["enable-remote-printer"] = "N",
                ["enable-camera"] = "N",
                ["enable-terminal"] = "N",
                ["enable-block-input"] = "N"
            });
            var expires = DateTimeOffset.UtcNow + TicketRemoteAccess.Lifetime;
            session = new RustDeskAccessSession(new Host(ipc), expires);
            await session.OpenAsync();
            var id = await ipc.GetConfigAsync("id");
            if (id.Length < 6 || !id.All(char.IsAsciiDigit)) throw new IOException();
            await ipc.SetOptionsAsync(new() { ["approve-mode"] = "password", ["stop-service"] = "" });
            await output.WriteLineAsync(TicketRemoteAccess.Encrypt(JsonSerializer.Serialize(new Grant
                { Id = id, Password = session.EncryptedPassword, ExpiresAt = expires.ToString("O") })));
            var close = input.ReadLineAsync();
            await session.RunUntilClosedAsync(close, () => output.WriteLineAsync("consumed"));
        }
        catch
        {
            // Never forward native stdout, exception messages, options or pipe data to diagnostics.
            try { await output.WriteLineAsync("error"); } catch { }
        }
        finally
        {
            var revoked = !touched;
            if (ipc is not null && touched)
            {
                for (var attempt = 0; attempt < 3 && !revoked; attempt++)
                {
                    try { await ipc.RevokeAsync(); revoked = true; }
                    catch { await Task.Delay(250); }
                }
            }
            // For a portable host we own the process, so termination also closes live connections.
            if (server is not null)
            {
                try
                {
                    if (!server.HasExited)
                    {
                        server.Kill(entireProcessTree: true);
                        await server.WaitForExitAsync();
                        if (ipc?.ServerProcessId == (uint)server.Id) revoked = true;
                    }
                }
                catch { }
                server.Dispose();
            }
            // An installed host can temporarily lose its IPC during restart. Keep retrying
            // independently of Finder instead of abandoning an unconfirmed revocation.
            while (!revoked)
            {
                try { await output.WriteLineAsync("revoke-error"); } catch { }
                await Task.Delay(1000);
                try
                {
                    await using var retry = await RustDeskIpc.ConnectAsync();
                    await retry.RevokeAsync();
                    revoked = true;
                }
                catch { }
            }
            if (ipc is not null) await ipc.DisposeAsync();
            try { await output.WriteLineAsync("closed"); } catch { }
            if (ownsGrant) machineGrant.ReleaseMutex();
        }
        return 0;
    }
}
