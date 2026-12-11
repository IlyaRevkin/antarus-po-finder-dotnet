using System.Text;
using System.Text.Json;
using AntarusPoFinder.Core.Services.RemoteAssist;

namespace AntarusPoFinder.Tests;

public class RustDeskIpcTests
{
    private sealed class Duplex(params string[] replies) : Stream
    {
        private readonly MemoryStream _input = new(replies.SelectMany(Frame).ToArray());
        public readonly MemoryStream Written = new();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _input.Read(buffer, offset, Math.Min(1, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _input.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => Written.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            Written.WriteAsync(buffer, cancellationToken);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static byte[] Frame(string json)
    {
        var data = Encoding.UTF8.GetBytes(json);
        var length = data.Length <= 63 ? 1 : data.Length <= 16383 ? 2 : 3;
        var head = (data.Length << 2) | (length - 1);
        return Enumerable.Range(0, length).Select(i => (byte)(head >> (8 * i))).Concat(data).ToArray();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(64)]
    [InlineData(17000)]
    public async Task ConfigReadUnderstandsNativeFramesAndFragmentedPipe(int padding)
    {
        var password = new string('a', padding) + "Synthetic123";
        using var stream = new Duplex(JsonSerializer.Serialize(new { t = "Config", c = new[] { "temporary-password", password } }));
        await using var ipc = new RustDeskIpc(stream);
        Assert.Equal(password, await ipc.GetConfigAsync("temporary-password"));
        Assert.Equal(Frame("{\"t\":\"Config\",\"c\":[\"temporary-password\",null]}"), stream.Written.ToArray());
    }

    [Fact]
    public async Task RotateUsesNativeTemporaryPasswordRequestAndReadsAcknowledgement()
    {
        using var stream = new Duplex("""{"t":"Config","c":["temporary-password","Synthetic123"]}""");
        await using var ipc = new RustDeskIpc(stream);
        await ipc.RotatePasswordAsync();
        var expected = Frame("""{"t":"Config","c":["temporary-password",""]}""")
            .Concat(Frame("""{"t":"Config","c":["temporary-password",null]}""")).ToArray();
        Assert.Equal(expected, stream.Written.ToArray());
    }

    [Fact]
    public async Task OptionUpdatePreservesServerSettingsAndVerifiesEffectiveConsent()
    {
        using var stream = new Duplex(
            """{"t":"Options","c":{"custom-rendezvous-server":"custom.example","approve-mode":"click"}}""",
            """{"t":"Options","c":null}""",
            """{"t":"Options","c":{"custom-rendezvous-server":"custom.example","approve-mode":"password"}}""");
        await using var ipc = new RustDeskIpc(stream);
        await ipc.SetOptionsAsync(new() { ["approve-mode"] = "password" });
        var written = Encoding.UTF8.GetString(stream.Written.ToArray());
        Assert.Contains("custom-rendezvous-server", written);
        Assert.Contains("custom.example", written);
        Assert.Contains("password", written);
    }

    [Fact]
    public async Task NativeRefusalNeverReportsSuccessfulGrant()
    {
        using var stream = new Duplex("""{"t":"Options","c":{}}""", """{"t":"Options","c":null}""",
            """{"t":"Options","c":{"approve-mode":"click"}}""");
        await using var ipc = new RustDeskIpc(stream);
        await Assert.ThrowsAsync<IOException>(() => ipc.SetOptionsAsync(new() { ["approve-mode"] = "password" }));
    }

    [Fact]
    public async Task UnexpectedOrTruncatedResponseIsRejectedWithoutEchoingSecret()
    {
        using var stream = new Duplex("""{"t":"SecurityConfigError","c":"Synthetic123"}""");
        await using var ipc = new RustDeskIpc(stream);
        var error = await Assert.ThrowsAsync<IOException>(() => ipc.GetConfigAsync("temporary-password"));
        Assert.DoesNotContain("Synthetic123", error.Message);
        using var truncated = new Duplex();
        await using var broken = new RustDeskIpc(truncated);
        await Assert.ThrowsAsync<EndOfStreamException>(() => broken.GetConfigAsync("id"));
    }
}
