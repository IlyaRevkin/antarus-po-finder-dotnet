using System.IO.Pipes;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AntarusPoFinder.Core.Services.RemoteAssist;

/// <summary>RustDesk Data (serde t/c) over BytesCodec on the local query named pipe.
/// No CLI permanent password, config password fiction, or password in diagnostics.</summary>
public sealed class RustDeskIpc : IAsyncDisposable
{
    private readonly Stream _stream;
    public uint? ServerProcessId { get; private init; }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
    internal RustDeskIpc(Stream stream) => _stream = stream;

    public static async Task<RustDeskIpc> ConnectAsync()
    {
        var pipe = new NamedPipeClientStream(".", @"RustDesk\query", PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await pipe.ConnectAsync(timeout.Token);
            return new RustDeskIpc(pipe)
            {
                ServerProcessId = GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) ? pid : null
            };
        }
        catch { pipe.Dispose(); throw new IOException("RustDesk не отвечает через локальный IPC. Проверьте комплект поставки и совместимость RustDesk."); }
    }

    internal async Task SendAsync(string type, object? content)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { t = type, c = content });
        var size = bytes.Length;
        var headLength = size <= 63 ? 1 : size <= 16383 ? 2 : 3;
        var header = (size << 2) | (headLength - 1);
        for (var i = 0; i < headLength; i++)
            await _stream.WriteAsync(new[] { (byte)(header >> (8 * i)) }, timeout.Token);
        await _stream.WriteAsync(bytes, timeout.Token);
        await _stream.FlushAsync(timeout.Token);
    }

    internal async Task<JsonElement> ReceiveAsync(string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var header = new byte[4];
        await _stream.ReadExactlyAsync(header.AsMemory(0, 1), timeout.Token);
        var headLength = (header[0] & 3) + 1;
        await _stream.ReadExactlyAsync(header.AsMemory(1, headLength - 1), timeout.Token);
        var size = (uint)(header[0] | header[1] << 8 | header[2] << 16 | header[3] << 24) >> 2;
        if (size > 65536) throw new IOException("Недопустимый ответ RustDesk.");
        var data = new byte[size];
        await _stream.ReadExactlyAsync(data, timeout.Token);
        using var document = JsonDocument.Parse(data);
        var root = document.RootElement;
        if (root.GetProperty("t").GetString() != expected) throw new IOException("RustDesk не подтвердил изменение настроек.");
        return root.GetProperty("c").Clone();
    }

    public async Task<string> GetConfigAsync(string name)
    {
        await SendAsync("Config", new object?[] { name, null });
        var value = await ReceiveAsync("Config");
        if (value[0].GetString() != name) throw new IOException("Недопустимый ответ RustDesk.");
        return value[1].GetString() ?? "";
    }

    public async Task RotatePasswordAsync()
    {
        await SendAsync("Config", new[] { "temporary-password", "" });
        // A subsequent read on the same connection is the acknowledgement (set has no reply).
        await GetConfigAsync("temporary-password");
    }

    public async Task SetOptionsAsync(Dictionary<string, string> changes)
    {
        await SendAsync("Options", null);
        var options = (await ReceiveAsync("Options")).Deserialize<Dictionary<string, string>>()
                      ?? throw new IOException("Недопустимые настройки RustDesk.");
        foreach (var (key, value) in changes) options[key] = value;
        await SendAsync("Options", options);
        await ReceiveAsync("Options");
        await SendAsync("Options", null);
        var actual = (await ReceiveAsync("Options")).Deserialize<Dictionary<string, string>>();
        if (actual is null || changes.Any(p => !actual.TryGetValue(p.Key, out var v) || v != p.Value))
            throw new IOException("RustDesk не применил настройки доступа.");
    }

    public async Task<int> ConnectionCountAsync()
    {
        await SendAsync("VideoConnCount", null);
        return (await ReceiveAsync("VideoConnCount")).GetInt32();
    }

    public async Task RevokeAsync()
    {
        await SetOptionsAsync(new() { ["approve-mode"] = "click", ["stop-service"] = "Y" });
        await RotatePasswordAsync();
    }

    public ValueTask DisposeAsync() => _stream.DisposeAsync();
}
