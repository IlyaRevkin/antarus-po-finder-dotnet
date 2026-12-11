using System.Security.Cryptography;
using AntarusPoFinder.App;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Core.Services.RemoteAssist;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class TicketRemoteAccessTests
{
    private static Ticket Grant() => new()
    {
        Id = "remote-test", Type = TicketType.FwBug, RustDeskId = "123456789",
        MachineName = Environment.MachineName, CreatedBy = "operator",
        CreatedAt = "2026-01-01T10:00:00.000", UpdatedAt = "2026-01-01T10:01:00.000",
        RemoteAccessPassword = TicketRemoteAccess.Encrypt("Synthetic123"),
        RemoteAccessExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10).ToString("O"),
        RemoteAccessUpdatedAt = "2026-01-01T10:01:00.000"
    };

    [Fact]
    public void EncryptionUsesRandomNonceAndAuthenticatedCiphertext()
    {
        var first = TicketRemoteAccess.Encrypt("Synthetic123");
        var second = TicketRemoteAccess.Encrypt("Synthetic123");
        Assert.StartsWith("enc:", first);
        Assert.NotEqual(first, second);
        Assert.DoesNotContain("Synthetic123", first);
        Assert.Equal("Synthetic123", TicketRemoteAccess.Decrypt(first));
        var bytes = Convert.FromBase64String(first[4..]);
        Assert.Equal("APOFCFG2", System.Text.Encoding.ASCII.GetString(bytes, 0, 8));
        bytes[^1] ^= 1;
        Assert.Empty(TicketRemoteAccess.Decrypt("enc:" + Convert.ToBase64String(bytes)));
    }

    [Theory]
    [InlineData("Synthetic123")]
    [InlineData("enc:not base64")]
    [InlineData("")]
    [InlineData(null)]
    public void RejectsPlaintextAndDamagedSecretsAtEveryBoundary(string? password)
    {
        var ticket = Grant();
        ticket.RemoteAccessPassword = password!;
        Assert.False(TicketRemoteAccess.IsOpen(ticket));
        Assert.Empty(TicketStorageSync.TryParse(TicketStorageSync.Serialize(ticket))!.RemoteAccessPassword);
        var ev = TicketSyncService.BuildRemoteAccessEvent(ticket);
        Assert.DoesNotContain("Synthetic123", ev.Payload);
        using var root = new TempRoot();
        using var db = new Database(Path.Combine(root.Path, "db.sqlite"));
        db.InsertTicketIfMissing(ticket);
        Assert.Empty(Assert.Single(db.GetTickets()).RemoteAccessPassword);
    }

    [Fact]
    public void ConnectUsesDecryptedTicketPasswordAndId()
    {
        Assert.Equal("--connect 123456789 --password Synthetic123", TicketRemoteAccess.BuildConnectArguments(Grant()));
    }

    [Fact]
    public void ExpiredClosedWrongTypeOrMissingIdCannotConnect()
    {
        var ticket = Grant();
        Assert.True(TicketBoard.CanConnectRemote(ticket));
        Assert.False(TicketRemoteAccess.IsOpen(ticket, DateTimeOffset.UtcNow.AddHours(1)));
        ticket.RustDeskId = "";
        Assert.False(TicketBoard.CanConnectRemote(ticket));
        ticket.RustDeskId = "123456789";
        ticket.Status = TicketStatus.Closed;
        Assert.False(TicketBoard.CanConnectRemote(ticket));
        Assert.Throws<InvalidOperationException>(() => TicketRemoteAccess.BuildConnectArguments(ticket));
        ticket.Status = TicketStatus.Open;
        ticket.Type = TicketType.Other;
        Assert.False(TicketBoard.CanConnectRemote(ticket));
    }

    [Fact]
    public void GrantRequiresOperatorOwnTicketOnOriginMachine()
    {
        var ticket = Grant();
        Assert.True(TicketRemoteAccess.CanGrant(ticket, TicketVisibility.Naladchik, "OPERATOR", Environment.MachineName));
        Assert.False(TicketRemoteAccess.CanGrant(ticket, TicketVisibility.Programmer, "operator", Environment.MachineName));
        Assert.False(TicketRemoteAccess.CanGrant(ticket, TicketVisibility.Naladchik, "someone", Environment.MachineName));
        Assert.False(TicketRemoteAccess.CanGrant(ticket, TicketVisibility.Naladchik, "operator", "other-machine"));
    }

    [Fact]
    public void StorageAndEventRoundTripOnlyEncryptedPasswordAndRedactDiagnostics()
    {
        var ticket = Grant();
        var json = TicketStorageSync.Serialize(ticket);
        Assert.DoesNotContain("Synthetic123", json);
        Assert.Contains("enc:", json);
        var parsed = TicketStorageSync.TryParse(json)!;
        Assert.Equal(ticket.RemoteAccessPassword, parsed.RemoteAccessPassword);
        Assert.Equal(ticket.RemoteAccessExpiresAt, parsed.RemoteAccessExpiresAt);
        Assert.Equal(ticket.RemoteAccessUpdatedAt, parsed.RemoteAccessUpdatedAt);
        var ev = System.Text.Json.JsonSerializer.Deserialize<TicketEvent>(TicketSyncService.BuildRemoteAccessEvent(ticket).Payload)!;
        Assert.Equal(ticket.RemoteAccessPassword, ev.RemoteAccessPassword);
        Assert.DoesNotContain("enc:", ev.ToString());
        Assert.DoesNotContain("enc:", ticket.ToString());
    }

    [Fact]
    public void RevocationTombstoneDefeatsStaleGrantAndCommentsCannotResurrectIt()
    {
        using var root = new TempRoot();
        using var db = new Database(Path.Combine(root.Path, "db.sqlite"));
        var ticket = Grant();
        db.InsertTicketIfMissing(ticket);
        Assert.True(TicketBoard.CanConnectRemote(Assert.Single(db.GetTickets())));
        Assert.True(db.ApplyTicketRemoteAccess(ticket.Id, ticket.RustDeskId, "", "", "2026-01-01T10:02:00.000"));
        Assert.False(db.ApplyTicketRemoteAccess(ticket.Id, ticket.RustDeskId, ticket.RemoteAccessPassword,
            ticket.RemoteAccessExpiresAt, ticket.RemoteAccessUpdatedAt));
        ticket.UpdatedAt = "2026-01-01T10:03:00.000";
        db.ApplyRemoteTicket(ticket);
        Assert.Empty(Assert.Single(db.GetTickets()).RemoteAccessPassword);
        Assert.False(TicketBoard.CanConnectRemote(Assert.Single(db.GetTickets())));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalAndSynchronizedTicketClosureRevokeAndReopenDoesNotRestorePassword(bool remote)
    {
        using var root = new TempRoot();
        using var db = new Database(Path.Combine(root.Path, "db.sqlite"));
        var ticket = Grant();
        db.InsertTicketIfMissing(ticket);
        if (remote)
        {
            ticket.Status = TicketStatus.Closed;
            ticket.UpdatedAt = "2026-01-01T10:02:00.000";
            db.ApplyRemoteTicket(ticket);
        }
        else db.ApplyTicketStatusIfNewer(ticket.Id, TicketStatus.Closed, "2026-01-01T10:02:00.000");
        Assert.Empty(Assert.Single(db.GetTickets()).RemoteAccessPassword);
        db.ApplyTicketStatusIfNewer(ticket.Id, TicketStatus.Open, "2026-01-01T10:03:00.000");
        db.ApplyRemoteTicket(Grant());
        Assert.False(TicketBoard.CanConnectRemote(Assert.Single(db.GetTickets())));
    }

    [Fact]
    public void RemoteAccessEventsBeforeCreateAreRetriedAndRevocationWinsOutOfOrder()
    {
        using var root = new TempRoot();
        using var db = new Database(Path.Combine(root.Path, "db.sqlite"));
        var services = new AppServices(db, new ConfigService(db), new HierarchyService(db));
        var directory = TicketSyncService.TicketsDir(root.Path);
        Directory.CreateDirectory(directory);
        var ticket = Grant();
        var opened = TicketSyncService.BuildRemoteAccessEvent(ticket);
        ticket.RemoteAccessPassword = "";
        ticket.RemoteAccessExpiresAt = "";
        ticket.RemoteAccessUpdatedAt = "2026-01-01T10:02:00.000";
        var closed = TicketSyncService.BuildRemoteAccessEvent(ticket);
        File.WriteAllText(Path.Combine(directory, "a-closed.json"), closed.Payload);
        File.WriteAllText(Path.Combine(directory, "b-opened.json"), opened.Payload);
        Assert.Equal(0, TicketSyncService.PullNewEvents(services, root.Path));
        File.WriteAllText(Path.Combine(directory, "c-create.json"), TicketSyncService.BuildCreateEvent(Grant()).Payload);
        Assert.Equal(3, TicketSyncService.PullNewEvents(services, root.Path));
        Assert.Empty(Assert.Single(db.GetTickets()).RemoteAccessPassword);
        Assert.Equal(0, TicketSyncService.PullNewEvents(services, root.Path));
    }

    private sealed class Host : IRustDeskAccessHost
    {
        public int Connections;
        public int Generated;
        public int Consumed;
        public int Revoked;
        public Task<string> GenerateTemporaryPasswordAsync()
        {
            Generated++;
            return Task.FromResult(Convert.ToHexString(RandomNumberGenerator.GetBytes(10)));
        }
        public Task ConsumeAsync() { Consumed++; return Task.CompletedTask; }
        public Task<int> ConnectionCountAsync() => Task.FromResult(Connections);
        public Task RevokeAsync() { Revoked++; return Task.CompletedTask; }
    }

    [Fact]
    public async Task NativeGenerationIsFreshAndPublishedCredentialIsConsumedOnce()
    {
        var first = new Host();
        var session = new RustDeskAccessSession(first, DateTimeOffset.UtcNow.AddMinutes(30));
        await session.OpenAsync();
        var original = TicketRemoteAccess.Decrypt(session.EncryptedPassword);
        var other = new RustDeskAccessSession(new Host(), DateTimeOffset.UtcNow.AddMinutes(30));
        await other.OpenAsync();
        Assert.NotEqual(original, TicketRemoteAccess.Decrypt(other.EncryptedPassword));
        Assert.Equal(1, first.Generated);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.OpenAsync());
        first.Connections = 1;
        await session.TickAsync(DateTimeOffset.UtcNow);
        await session.TickAsync(DateTimeOffset.UtcNow);
        Assert.True(session.Consumed);
        Assert.Empty(session.EncryptedPassword);
        Assert.Equal(1, first.Consumed);
        first.Connections = 0;
        await session.TickAsync(DateTimeOffset.UtcNow);
        Assert.True(session.Closed);
        Assert.Equal(1, first.Revoked);
    }

    [Fact]
    public async Task ExpiryAndExplicitCloseRevokeNativeHostIdempotently()
    {
        foreach (var expire in new[] { false, true })
        {
            var host = new Host();
            var now = DateTimeOffset.UtcNow;
            var session = new RustDeskAccessSession(host, now.AddMinutes(30));
            await session.OpenAsync();
            if (expire) await session.TickAsync(now.AddMinutes(30));
            else await session.CloseAsync();
            await session.CloseAsync();
            Assert.True(session.Closed);
            Assert.Empty(session.EncryptedPassword);
            Assert.Equal(1, host.Revoked);
        }
    }

    [Fact]
    public async Task ParentPipeEofRevokesEvenWithoutAUiCloseOrExpiry()
    {
        var host = new Host();
        var session = new RustDeskAccessSession(host, DateTimeOffset.UtcNow.AddMinutes(30));
        await session.OpenAsync();
        await session.RunUntilClosedAsync(Task.FromResult<string?>(null), () => Task.CompletedTask);
        Assert.True(session.Closed);
        Assert.Equal(1, host.Revoked);
        Assert.Empty(session.EncryptedPassword);
    }

    [Fact]
    public async Task SimultaneousConnectionsRevokeTheEntireGrant()
    {
        var host = new Host { Connections = 2 };
        var session = new RustDeskAccessSession(host, DateTimeOffset.UtcNow.AddMinutes(30));
        await session.OpenAsync();
        await session.TickAsync(DateTimeOffset.UtcNow);
        Assert.True(session.Closed);
        Assert.Equal(1, host.Revoked);
        Assert.Empty(session.EncryptedPassword);
    }

    [Fact]
    public async Task IndependentGuardEnforcesDeadlineWhileParentIsStillAlive()
    {
        var host = new Host();
        var end = DateTimeOffset.UtcNow.AddMinutes(30);
        var session = new RustDeskAccessSession(host, end);
        await session.OpenAsync();
        var liveParent = new TaskCompletionSource();
        await session.RunUntilClosedAsync(liveParent.Task, () => Task.CompletedTask, () => end);
        Assert.False(liveParent.Task.IsCompleted);
        Assert.True(session.Closed);
        Assert.Equal(1, host.Revoked);
    }
}
