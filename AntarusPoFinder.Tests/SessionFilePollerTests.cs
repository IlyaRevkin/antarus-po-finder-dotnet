using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

public class SessionFilePollerTests
{
    [Fact]
    public async Task UnchangedMetadata_DoesNotReadContent_SizeTimeAndPathChangesDo()
    {
        var stamp = new SessionFilePoller.Stamp(DateTime.UtcNow, 10);
        var reads = 0;
        var poller = new SessionFilePoller(_ => { reads++; return Array.Empty<AppSession>(); }, _ => stamp);
        Assert.NotNull(await poller.PollAsync("a"));
        Assert.Null(await poller.PollAsync("a"));
        stamp = stamp with { Length = 11 };
        Assert.NotNull(await poller.PollAsync("a"));
        stamp = stamp with { LastWriteUtc = stamp.LastWriteUtc.AddSeconds(1) };
        Assert.NotNull(await poller.PollAsync("a"));
        Assert.NotNull(await poller.PollAsync("b"));
        Assert.Equal(4, reads);
    }

    [Fact]
    public async Task FailedRead_RetriesSameStamp_AndMissingFileCanReappear()
    {
        var stamp = new SessionFilePoller.Stamp(DateTime.UtcNow, 10);
        var exists = true;
        var reads = 0;
        var poller = new SessionFilePoller(_ =>
        {
            if (++reads == 1) throw new InvalidDataException("Недописанный файл");
            return Array.Empty<AppSession>();
        }, _ => exists ? stamp : null);
        Assert.Null(await poller.PollAsync("a"));
        Assert.NotNull(await poller.PollAsync("a"));
        exists = false;
        Assert.Null(await poller.PollAsync("a"));
        exists = true;
        Assert.NotNull(await poller.PollAsync("a"));
        Assert.Equal(3, reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SlowShare_HasBoundedWaitAndOneWorker_IncludingMetadata(bool blockMetadata)
    {
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var calls = 0;
        void Block()
        {
            Interlocked.Increment(ref calls);
            entered.Set();
            release.Wait();
        }
        var poller = new SessionFilePoller(_ =>
        {
            if (!blockMetadata) Block();
            return new[] { new AppSession { SessionId = "s", EndImmediately = true } };
        }, _ =>
        {
            if (blockMetadata) Block();
            return new SessionFilePoller.Stamp(DateTime.UtcNow, 10);
        }, TimeSpan.FromMilliseconds(20));
        try
        {
            Assert.Null(await poller.PollAsync("a").WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            for (var i = 0; i < 3; i++) Assert.Null(await poller.PollAsync("a"));
            Assert.Equal(1, calls);
        }
        finally { release.Set(); }
        IReadOnlyList<AppSession>? result = null;
        for (var i = 0; i < 10 && result is null; i++) result = await poller.PollAsync("a");
        Assert.True(Assert.Single(result!).EndImmediately);
    }

    [Fact]
    public async Task InaccessibleMetadata_IsQuietAndCanRecover()
    {
        var failed = true;
        var poller = new SessionFilePoller(_ => Array.Empty<AppSession>(), _ =>
            failed ? throw new IOException("Сеть недоступна") : new SessionFilePoller.Stamp(DateTime.UtcNow, 10));
        Assert.Null(await poller.PollAsync("a"));
        failed = false;
        Assert.NotNull(await poller.PollAsync("a"));
    }
}
