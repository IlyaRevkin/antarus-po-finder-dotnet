using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>Двусторонний обмен тикетами через хранилище (TicketStorageSync).
///
/// Просьба владельца дословно: «сделай синхру тикетов через хранилище, чтобы ты их мог закрывать и
/// они соответственно с хранилища подтягивались, а то сложно так отслеживать что открыто что нет».
/// До этого в хранилище уезжал РАЗОВЫЙ архив: снимок на минуту выгрузки, без обратной дороги —
/// закрытый снаружи тикет в конторе продолжал висеть открытым.
///
/// Здесь проверяется ровно то, чего не видно ни в живом прогоне, ни глазами: что обмен СЛИВАЕТ, а
/// не затирает, что он сходится при встречных правках, и что повторный проход не ходит в сеть
/// впустую. Настоящего бакета и настоящих ключей тут нет и быть не должно — хранилище подставное.</summary>
public class TicketStorageSyncTests
{
    [Fact]
    public async Task OldClientStrippingNonceAtSameRevisionCannotLoseOrReviveManualRequest()
    {
        using var machines = new TwoMachines();
        var storage = new FakeStorage();
        var t = NewTicket("old-client-strips-nonce", "обычный баг");
        t.Type = TicketType.FwBug; t.RustDeskId = "123456789"; t.CreatedByRole = TicketVisibility.Naladchik;
        machines.DbA.InsertTicketIfMissing(t);
        var requestId = Guid.NewGuid().ToString("N");
        var expiry = DateTimeOffset.UtcNow.AddMinutes(25).ToString("O");
        const string revision = "2090-01-01T10:01:00.000";
        Assert.True(machines.DbA.ApplyTicketRemoteAccess(t.Id, t.RustDeskId, "", expiry, revision, requestId));
        Assert.True((await TicketStorageSync.RunAsync(machines.DbA, storage)).Ok);
        var key = TicketStorageSync.RelativeKeyFor(t);
        var old = System.Text.Json.Nodes.JsonNode.Parse(storage.Objects[key])!.AsObject();
        old.Remove("manualRequestId");
        var oldClientJson = old.ToJsonString();
        storage.Seed(key, oldClientJson);

        Assert.True((await TicketStorageSync.RunAsync(machines.DbB, storage)).Ok);
        var restored = Assert.Single(machines.DbB.GetTickets());
        Assert.Equal(requestId, restored.ManualRequestId);
        Assert.True(AntarusPoFinder.Core.Services.RemoteAssist.TicketRemoteAccess.CanRequestManualApproval(restored));

        Assert.True(machines.DbA.ApplyTicketRemoteAccess(t.Id, t.RustDeskId, "", "", "2090-01-01T10:02:00.000"));
        Assert.True((await TicketStorageSync.RunAsync(machines.DbA, storage)).Ok);
        storage.Seed(key, oldClientJson); // устаревший клиент повторно стёр nonce и вернул состояние до отзыва
        Assert.True((await TicketStorageSync.RunAsync(machines.DbB, storage)).Ok);
        var revoked = Assert.Single(machines.DbB.GetTickets());
        Assert.False(AntarusPoFinder.Core.Services.RemoteAssist.TicketRemoteAccess.CanRequestManualApproval(revoked));
        Assert.False(await TicketStorageSync.IsManualRequestUnrevokedAsync(storage, restored));
    }

    [Fact]
    public async Task MissingOrUnreadableIssueCannotEnableManualRequest()
    {
        var storage = new FakeStorage();
        var t = NewTicket("missing-issue", "ordinary");
        t.Type = TicketType.FwBug; t.RustDeskId = "123456789";
        t.RemoteAccessUpdatedAt = "2026-12-01T10:01:00.000";
        t.ManualRequestId = Guid.NewGuid().ToString("N");
        t.RemoteAccessExpiresAt = DateTimeOffset.UtcNow.AddMinutes(25).ToString("O");
        var issueKey = TicketStorageSync.ManualIssueKeyFor(t.Id, t.RemoteAccessUpdatedAt);
        storage.UnreadableKeys.Add(issueKey);
        var (result, confirmed) = await TicketStorageSync.ReconcileManualIssueAsync(storage, t);
        Assert.False(confirmed);
        Assert.Empty(result.ManualRequestId);
        Assert.Empty(result.RemoteAccessExpiresAt);
        Assert.False(AntarusPoFinder.Core.Services.RemoteAssist.TicketRemoteAccess.CanRequestManualApproval(result));
    }
    [Fact]
    public async Task ExistingTicketManualRequestCanBeRevokedAndReissuedWithoutRevivingOldGeneration()
    {
        using var machines = new TwoMachines();
        var storage = new FakeStorage();
        var t = NewTicket("manual-generations", "обычный баг");
        t.Type = TicketType.FwBug; t.RustDeskId = "123456789";
        t.CreatedByRole = TicketVisibility.Naladchik;
        machines.DbA.InsertTicketIfMissing(t);
        var firstId = Guid.NewGuid().ToString("N");
        var expires = DateTimeOffset.UtcNow.AddMinutes(25).ToString("O");
        Assert.True(machines.DbA.ApplyTicketRemoteAccess(t.Id, t.RustDeskId, "", expires, "2090-01-01T10:01:00.000", firstId));
        Assert.True((await TicketStorageSync.RunAsync(machines.DbA, storage)).Ok);
        Assert.True((await TicketStorageSync.RunAsync(machines.DbB, storage)).Ok);
        var first = Assert.Single(machines.DbB.GetTickets());
        Assert.Equal(firstId, first.ManualRequestId);
        Assert.True(AntarusPoFinder.Core.Services.RemoteAssist.TicketRemoteAccess.CanRequestManualApproval(first));
        var staleJson = storage.Objects[TicketStorageSync.RelativeKeyFor(t)];

        Assert.True(machines.DbA.ApplyTicketRemoteAccess(t.Id, t.RustDeskId, "", "", "2090-01-01T10:02:00.000"));
        Assert.True((await TicketStorageSync.RunAsync(machines.DbA, storage)).Ok);
        Assert.False(await TicketStorageSync.IsManualRequestUnrevokedAsync(storage, first));
        storage.Seed(TicketStorageSync.RelativeKeyFor(t), staleJson); // старый клиент вернул устаревший снимок
        var stale = TicketStorageSync.TryParse(staleJson)!;
        Assert.False(await TicketStorageSync.IsManualRequestUnrevokedAsync(storage, stale));

        var secondId = Guid.NewGuid().ToString("N");
        Assert.True(machines.DbA.ApplyTicketRemoteAccess(t.Id, t.RustDeskId, "", expires, "2090-01-01T10:03:00.000", secondId));
        Assert.True((await TicketStorageSync.RunAsync(machines.DbA, storage)).Ok);
        var second = Assert.Single(machines.DbA.GetTickets());
        Assert.Equal(secondId, second.ManualRequestId);
        Assert.NotEqual(TicketStorageSync.RevocationKeyFor(first), TicketStorageSync.RevocationKeyFor(second));
        Assert.True(await TicketStorageSync.IsManualRequestUnrevokedAsync(storage, second));
        Assert.True(AntarusPoFinder.Core.Services.RemoteAssist.TicketRemoteAccess.CanRequestManualApproval(second));
        Assert.True((await TicketStorageSync.RunAsync(machines.DbB, storage)).Ok);
        Assert.Equal(secondId, Assert.Single(machines.DbB.GetTickets()).ManualRequestId);
    }

    [Fact]
    public async Task ReissuingLegacyManualTicketRevokesOnlyLegacyGeneration()
    {
        using var machines = new TwoMachines();
        var storage = new FakeStorage();
        var t = NewTicket("manual-legacy", AntarusPoFinder.Core.Services.RemoteAssist.TicketRemoteAccess.ManualRequestMarker + " help");
        t.Type = TicketType.FwBug; t.RustDeskId = "123456789"; t.CreatedByRole = TicketVisibility.Naladchik;
        machines.DbA.InsertTicketIfMissing(t);
        var legacyKey = TicketStorageSync.RevocationKeyFor(t);
        var nextId = Guid.NewGuid().ToString("N");
        var expiry = DateTimeOffset.UtcNow.AddMinutes(25).ToString("O");
        Assert.True(machines.DbA.ApplyTicketRemoteAccess(t.Id, t.RustDeskId, "", expiry, "2090-01-01T10:01:00.000", nextId));
        Assert.True((await TicketStorageSync.RunAsync(machines.DbA, storage)).Ok);
        var current = Assert.Single(machines.DbA.GetTickets());
        Assert.Contains(legacyKey, storage.Objects.Keys);
        Assert.NotEqual(legacyKey, TicketStorageSync.RevocationKeyFor(current));
        Assert.True(await TicketStorageSync.IsManualRequestUnrevokedAsync(storage, current));
        Assert.False(await TicketStorageSync.IsManualRequestUnrevokedAsync(storage, t));
    }
    [Fact]
    public async Task GrantRevocationPersistsAndDoesNotBlockNextGrant()
    {
        using var machines = new TwoMachines();
        var storage = new FakeStorage();
        var ticket = NewTicket("grant-generation");
        ticket.Type = TicketType.FwBug; ticket.RustDeskId = "123456789";
        ticket.RemoteAccessPassword = AntarusPoFinder.Core.Services.RemoteAssist.TicketRemoteAccess.Encrypt("Synthetic123");
        ticket.RemoteAccessUpdatedAt = "2026-12-01T10:01:00.000";
        machines.DbA.InsertTicketIfMissing(ticket);
        var first = ticket.RemoteAccessPassword;
        machines.DbA.ApplyTicketRemoteAccess(ticket.Id, ticket.RustDeskId, "", "", "2026-12-01T10:02:00.000");
        var second = AntarusPoFinder.Core.Services.RemoteAssist.TicketRemoteAccess.Encrypt("Synthetic456");
        machines.DbA.ApplyTicketRemoteAccess(ticket.Id, ticket.RustDeskId, second, "", "2026-12-01T10:03:00.000");
        Assert.True((await TicketStorageSync.RunAsync(machines.DbA, storage)).Ok);
        ticket.RemoteAccessPassword = first;
        Assert.False(await TicketStorageSync.IsGrantUnrevokedAsync(storage, ticket));
        ticket.RemoteAccessPassword = second;
        Assert.True(await TicketStorageSync.IsGrantUnrevokedAsync(storage, ticket));
    }

    [Fact]
    public void S3PayloadNeverContainsRemotePassword()
    {
        var input = "{\"id\":\"t\",\"remoteAccessPassword\":\"synthetic\",\"text\":\"ok\"}";
        var output = S3TicketStorage.RemoveRemotePassword(input);
        Assert.DoesNotContain("synthetic", output);
        Assert.Contains("ok", output);
    }
    [Fact]
    public async Task OldClientOverwritingSnapshotCannotUndoImmutableRevocation()
    {
        using var machines = new TwoMachines();
        var storage = new FakeStorage();
        var ticket = NewTicket("manual-revocation", AntarusPoFinder.Core.Services.RemoteAssist.TicketRemoteAccess.ManualRequestMarker + " help");
        ticket.Type = TicketType.FwBug; ticket.RustDeskId = "123456789";
        machines.DbA.InsertTicketIfMissing(ticket);
        await TicketStorageSync.RunAsync(machines.DbA, storage);
        var oldSnapshot = storage.Objects[TicketStorageSync.RelativeKeyFor(ticket)];
        await TicketStorageSync.RunAsync(machines.DbB, storage);
        machines.DbA.ApplyTicketRemoteAccess(ticket.Id, ticket.RustDeskId, "", "", "2026-12-01T10:02:00.000");
        Assert.True((await TicketStorageSync.RunAsync(machines.DbA, storage)).Ok);
        storage.Seed(TicketStorageSync.RelativeKeyFor(ticket), oldSnapshot); // старый клиент делает безусловный PUT
        var (json, error) = await storage.GetAsync(TicketStorageSync.RelativeKeyFor(ticket));
        Assert.Null(error);
        var stale = TicketStorageSync.TryParse(json!)!;
        Assert.False(await TicketStorageSync.IsManualRequestUnrevokedAsync(storage, stale));
        storage.UnreadableKeys.Add(TicketStorageSync.RevocationKeyFor(ticket));
        Assert.False(await TicketStorageSync.IsManualRequestUnrevokedAsync(storage, stale));
    }
    [Fact]
    public async Task RemoteAccessRevokeAfterUnchangedSeenTagReachesOtherMachine()
    {
        using var machines = new TwoMachines();
        var storage = new FakeStorage();
        var ticket = NewTicket("remote-revoke-seen");
        ticket.Type = TicketType.FwBug; ticket.RustDeskId = "123456789";
        ticket.RemoteAccessPassword = AntarusPoFinder.Core.Services.RemoteAssist.TicketRemoteAccess.Encrypt("Synthetic123");
        ticket.RemoteAccessExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30).ToString("O");
        ticket.RemoteAccessUpdatedAt = "2026-12-01T10:01:00.000";
        machines.DbA.InsertTicketIfMissing(ticket);
        await TicketStorageSync.RunAsync(machines.DbA, storage);
        await TicketStorageSync.RunAsync(machines.DbA, storage); // запомнить непустой ETag
        await TicketStorageSync.RunAsync(machines.DbB, storage);
        Assert.NotEmpty(Assert.Single(machines.DbB.GetTickets()).RemoteAccessPassword);
        machines.DbA.ApplyTicketRemoteAccess(ticket.Id, ticket.RustDeskId, "", "", "2026-12-01T10:02:00.000");
        await TicketStorageSync.RunAsync(machines.DbA, storage);
        await TicketStorageSync.RunAsync(machines.DbB, storage);
        var received = Assert.Single(machines.DbB.GetTickets());
        Assert.Empty(received.RemoteAccessPassword);
        Assert.Empty(received.RemoteAccessExpiresAt);
    }
    [Fact]
    public async Task TicketRemoteAccess_GrantConsumeAndCloseConvergeBetweenMachines()
    {
        using var machines = new TwoMachines();
        var storage = new FakeStorage();
        var ticket = NewTicket("remote-grant");
        ticket.Type = TicketType.FwBug;
        ticket.RustDeskId = "123456789";
        ticket.RemoteAccessPassword = AntarusPoFinder.Core.Services.RemoteAssist.TicketRemoteAccess.Encrypt("Synthetic123");
        ticket.RemoteAccessExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30).ToString("O");
        ticket.RemoteAccessUpdatedAt = "2026-12-01T10:01:00.000";
        ticket.UpdatedAt = ticket.RemoteAccessUpdatedAt;
        machines.DbA.InsertTicketIfMissing(ticket);
        await TicketStorageSync.RunAsync(machines.DbA, storage);
        await TicketStorageSync.RunAsync(machines.DbB, storage);
        Assert.True(TicketBoard.CanConnectRemote(Assert.Single(machines.DbB.GetTickets())));
        Assert.DoesNotContain("Synthetic123", string.Join("", storage.Objects.Values));

        machines.DbA.ApplyTicketRemoteAccess(ticket.Id, ticket.RustDeskId, "", ticket.RemoteAccessExpiresAt,
            "2026-12-01T10:02:00.000");
        await TicketStorageSync.RunAsync(machines.DbA, storage);
        await TicketStorageSync.RunAsync(machines.DbB, storage);
        Assert.Empty(Assert.Single(machines.DbB.GetTickets()).RemoteAccessPassword);
        Assert.False(TicketBoard.CanConnectRemote(Assert.Single(machines.DbB.GetTickets())));

        machines.DbB.ApplyTicketStatusIfNewer(ticket.Id, TicketStatus.Closed, "2026-12-01T10:03:00.000");
        await TicketStorageSync.RunAsync(machines.DbB, storage);
        await TicketStorageSync.RunAsync(machines.DbA, storage);
        Assert.Equal(TicketStatus.Closed, Assert.Single(machines.DbA.GetTickets()).Status);
        Assert.Empty(Assert.Single(machines.DbA.GetTickets()).RemoteAccessExpiresAt);
        machines.DbA.ApplyRemoteTicket(ticket);
        Assert.False(TicketBoard.CanConnectRemote(Assert.Single(machines.DbA.GetTickets())));
    }

    [Fact]
    public void RustDeskId_SerializesAndDeserializesStoragePayload()
    {
        var ticket = NewTicket("remote-assist");
        ticket.RustDeskId = "123456789";

        var json = TicketStorageSync.Serialize(ticket);

        using var document = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(ticket.RustDeskId, document.RootElement.GetProperty("rustDeskId").GetString());
        Assert.Equal(ticket.RustDeskId, TicketStorageSync.TryParse(json)!.RustDeskId);
        Assert.Equal("987654321", TicketStorageSync.TryParse("""
            { "id": "external", "rustDeskId": "987654321" }
            """)!.RustDeskId);
        Assert.Equal("", TicketStorageSync.TryParse("""{ "id": "legacy" }""")!.RustDeskId);
        Assert.Equal("", TicketStorageSync.TryParse("""{ "id": "legacy", "rustDeskId": null }""")!.RustDeskId);
    }

    [Fact]
    public async Task RustDeskId_TravelsBothWaysBetweenMachines()
    {
        using var machines = new TwoMachines();
        var storage = new FakeStorage();
        var a = NewTicket("from-a");
        a.RustDeskId = "123456789";
        var b = NewTicket("from-b");
        b.RustDeskId = "987654321";
        machines.DbA.InsertTicketIfMissing(a);
        machines.DbB.InsertTicketIfMissing(b);

        await TicketStorageSync.RunAsync(machines.DbA, storage);
        await TicketStorageSync.RunAsync(machines.DbB, storage);
        await TicketStorageSync.RunAsync(machines.DbA, storage);

        foreach (var db in new[] { machines.DbA, machines.DbB })
        {
            Assert.Equal(a.RustDeskId, db.GetTickets().Single(t => t.Id == a.Id).RustDeskId);
            Assert.Equal(b.RustDeskId, db.GetTickets().Single(t => t.Id == b.Id).RustDeskId);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RustDeskId_EmptyRemoteValuePreservesAndRepublishesKnownId(bool failFirstUpload)
    {
        using var machines = new TwoMachines();
        var storage = new FakeStorage();
        var ticket = NewTicket("remote-assist");
        ticket.RustDeskId = "123456789";
        machines.DbA.InsertTicketIfMissing(ticket);
        await TicketStorageSync.RunAsync(machines.DbA, storage);

        storage.Seed(StateKey(ticket.Id), TicketStorageSync.Serialize(
            NewTicket(ticket.Id, status: TicketStatus.Closed, at: "2026-09-10T11:00:00.000")));
        if (failFirstUpload)
        {
            storage.PutError = "Upload failed";
            Assert.Equal(1, (await TicketStorageSync.RunAsync(machines.DbA, storage)).Failed);
            storage.PutError = null;
        }
        await TicketStorageSync.RunAsync(machines.DbA, storage);
        await TicketStorageSync.RunAsync(machines.DbB, storage);

        Assert.Equal(ticket.RustDeskId, Assert.Single(machines.DbA.GetTickets()).RustDeskId);
        Assert.Equal(ticket.RustDeskId, Assert.Single(machines.DbB.GetTickets()).RustDeskId);
        Assert.Equal(TicketStatus.Closed, Assert.Single(machines.DbB.GetTickets()).Status);
        Assert.Equal(ticket.RustDeskId, TicketStorageSync.TryParse(storage.Objects[StateKey(ticket.Id)])!.RustDeskId);
        Assert.True((await TicketStorageSync.RunAsync(machines.DbA, storage)).Quiet);
    }

    [Fact]
    public void MachineName_SerializesAndDeserializesStoragePayload()
    {
        var ticket = NewTicket("remote-assist");
        ticket.MachineName = "STEND-01";

        var json = TicketStorageSync.Serialize(ticket);

        using var document = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(ticket.MachineName, document.RootElement.GetProperty("machineName").GetString());
        Assert.Equal(ticket.MachineName, TicketStorageSync.TryParse(json)!.MachineName);
        Assert.Equal("STEND-02", TicketStorageSync.TryParse("""
            { "id": "external", "machineName": "STEND-02" }
            """)!.MachineName);
        Assert.Equal("", TicketStorageSync.TryParse("""{ "id": "legacy" }""")!.MachineName);
        Assert.Equal("", TicketStorageSync.TryParse("""{ "id": "legacy", "machineName": null }""")!.MachineName);
    }

    [Fact]
    public async Task MachineName_TravelsBothWaysBetweenMachines()
    {
        using var machines = new TwoMachines();
        var storage = new FakeStorage();
        var a = NewTicket("from-a");
        a.MachineName = "STEND-01";
        var b = NewTicket("from-b");
        b.MachineName = "STEND-02";
        machines.DbA.InsertTicketIfMissing(a);
        machines.DbB.InsertTicketIfMissing(b);

        await TicketStorageSync.RunAsync(machines.DbA, storage);
        await TicketStorageSync.RunAsync(machines.DbB, storage);
        await TicketStorageSync.RunAsync(machines.DbA, storage);

        foreach (var db in new[] { machines.DbA, machines.DbB })
        {
            Assert.Equal(a.MachineName, db.GetTickets().Single(t => t.Id == a.Id).MachineName);
            Assert.Equal(b.MachineName, db.GetTickets().Single(t => t.Id == b.Id).MachineName);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MachineName_EmptyRemoteValuePreservesAndRepublishesKnownName(bool failFirstUpload)
    {
        using var machines = new TwoMachines();
        var storage = new FakeStorage();
        var ticket = NewTicket("remote-assist");
        ticket.MachineName = "STEND-01";
        machines.DbA.InsertTicketIfMissing(ticket);
        await TicketStorageSync.RunAsync(machines.DbA, storage);

        storage.Seed(StateKey(ticket.Id), TicketStorageSync.Serialize(
            NewTicket(ticket.Id, status: TicketStatus.Closed, at: "2026-09-10T11:00:00.000")));
        if (failFirstUpload)
        {
            storage.PutError = "Upload failed";
            Assert.Equal(1, (await TicketStorageSync.RunAsync(machines.DbA, storage)).Failed);
            storage.PutError = null;
        }
        await TicketStorageSync.RunAsync(machines.DbA, storage);
        await TicketStorageSync.RunAsync(machines.DbB, storage);

        Assert.Equal(ticket.MachineName, Assert.Single(machines.DbA.GetTickets()).MachineName);
        Assert.Equal(ticket.MachineName, Assert.Single(machines.DbB.GetTickets()).MachineName);
        Assert.Equal(TicketStatus.Closed, Assert.Single(machines.DbB.GetTickets()).Status);
        Assert.Equal(ticket.MachineName, TicketStorageSync.TryParse(storage.Objects[StateKey(ticket.Id)])!.MachineName);
        Assert.True((await TicketStorageSync.RunAsync(machines.DbA, storage)).Quiet);
    }

    // ── Подставное хранилище ─────────────────────────────────────────────────

    /// <summary>Бакет в памяти. Считает запросы: «не скачивать то, что не менялось» — это
    /// поведение, а не оптимизация, и проверяется оно только счётчиком.</summary>
    private sealed class FakeStorage : ITicketStorage
    {
        private readonly Dictionary<string, string> _objects = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _versions = new(StringComparer.Ordinal);

        public int Gets { get; private set; }
        public int Puts { get; private set; }
        public string? ListError { get; set; }
        public string? PutError { get; set; }
        /// <summary>Ключи, чтение которых должно падать (битый объект/оборванная сеть).</summary>
        public HashSet<string> UnreadableKeys { get; } = new(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, string> Objects => _objects;

        public void Seed(string key, string json) => Write(key, json);

        public void Remove(string key) { _objects.Remove(key); _versions.Remove(key); }

        private void Write(string key, string json)
        {
            _objects[key] = json;
            _versions[key] = _versions.TryGetValue(key, out var v) ? v + 1 : 1;
        }

        public Task<TicketStorageListing> ListAsync(string relativePrefix, CancellationToken ct = default)
        {
            if (ListError is not null) return Task.FromResult(TicketStorageListing.Fail(ListError));
            var entries = _objects
                .Where(p => p.Key.StartsWith(relativePrefix, StringComparison.Ordinal))
                // ETag у настоящего бакета — отпечаток тела; здесь номер записи, что для обмена то
                // же самое: он меняется тогда и только тогда, когда объект переписали.
                .Select(p => new TicketStorageEntry(p.Key, p.Value.Length, null, _versions[p.Key].ToString()))
                .ToList();
            return Task.FromResult(TicketStorageListing.Success(entries));
        }

        public Task<(string? Json, string? Error)> GetAsync(string relativeKey, CancellationToken ct = default)
        {
            Gets++;
            if (UnreadableKeys.Contains(relativeKey)) return Task.FromResult<(string?, string?)>((null, "обрыв связи"));
            return Task.FromResult(_objects.TryGetValue(relativeKey, out var json)
                ? ((string?)json, (string?)null)
                : (null, null)); // объекта нет — законный ответ, не сбой
        }

        public Task<string?> PutAsync(string relativeKey, string json, CancellationToken ct = default)
        {
            Puts++;
            if (PutError is not null) return Task.FromResult<string?>(PutError);
            Write(relativeKey, json);
            return Task.FromResult<string?>(null);
        }

        public Task<string?> PutImmutableRevocationAsync(string relativeKey, CancellationToken ct = default)
        {
            if (PutError is not null) return Task.FromResult<string?>(PutError);
            if (_objects.TryGetValue(relativeKey, out var existing))
                return Task.FromResult<string?>(existing == TicketStorageSync.RevocationContent ? null : "conflict");
            Write(relativeKey, TicketStorageSync.RevocationContent);
            return Task.FromResult<string?>(null);
        }

        public Task<string?> PutImmutableManualIssueAsync(string relativeKey, string json, CancellationToken ct = default)
        {
            if (PutError is not null) return Task.FromResult<string?>(PutError);
            if (_objects.TryGetValue(relativeKey, out var existing))
                return Task.FromResult<string?>(existing == json ? null : "conflict");
            Write(relativeKey, json);
            return Task.FromResult<string?>(null);
        }
    }

    private static Ticket NewTicket(string id, string text = "не печатается наклейка",
        string status = TicketStatus.Open, string at = "2026-09-10T10:00:00.000", string role = "naladchik") => new()
    {
        Id = id,
        Type = TicketType.Bug,
        Text = text,
        Status = status,
        CreatedBy = "ivanov",
        CreatedByRole = role,
        CreatedAt = at,
        UpdatedAt = at,
    };

    private static string StateKey(string id) => $"{TicketStorageSync.StateFolder}/{id}.json";

    // ── Выкладка накопленного ────────────────────────────────────────────────

    /// <summary>Первый же обмен выкладывает ВСЕ тикеты, которые на машине уже лежат. Без этого
    /// канал начинался бы с пустого бакета, и шестнадцать открытых тем, ради которых он и делался,
    /// не увидел бы никто, пока кто-нибудь не заведёт семнадцатую.</summary>
    [Fact]
    public async Task FirstSync_UploadsEveryTicketTheMachineAlreadyHas()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        db.InsertTicketIfMissing(NewTicket("t1"));
        db.InsertTicketIfMissing(NewTicket("t2", "не находит прошивку"));
        var storage = new FakeStorage();

        var result = await TicketStorageSync.RunAsync(db, storage);

        Assert.True(result.Ok);
        Assert.Equal(2, result.Pushed);
        Assert.Equal(0, result.Failed);
        Assert.Contains(StateKey("t1"), storage.Objects.Keys);
        Assert.Contains(StateKey("t2"), storage.Objects.Keys);
    }

    /// <summary>Второй проход по тем же данным не выкладывает ничего и не скачивает ничего сверх
    /// одного подтверждающего чтения на объект: отпечаток тела уже запомнен.</summary>
    [Fact]
    public async Task SecondSync_WithNothingChanged_IsQuiet()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        db.InsertTicketIfMissing(NewTicket("t1"));
        var storage = new FakeStorage();

        await TicketStorageSync.RunAsync(db, storage);
        await TicketStorageSync.RunAsync(db, storage); // подтверждает отпечаток только что выложенного
        var gets = storage.Gets;
        var puts = storage.Puts;

        var third = await TicketStorageSync.RunAsync(db, storage);

        Assert.True(third.Quiet);
        Assert.Equal(gets, storage.Gets);
        Assert.Equal(puts, storage.Puts);
    }

    // ── Приём ────────────────────────────────────────────────────────────────

    /// <summary>Главное, ради чего всё затевалось: тикет закрыли в хранилище — на машине он стал
    /// закрытым.</summary>
    [Fact]
    public async Task ClosingATicketInStorage_ReachesTheMachine()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        db.InsertTicketIfMissing(NewTicket("t1"));
        var storage = new FakeStorage();
        await TicketStorageSync.RunAsync(db, storage);

        // Так это и делается снаружи: положить тот же объект со статусом «закрыт» и более поздней
        // отметкой времени.
        storage.Seed(StateKey("t1"), TicketStorageSync.Serialize(
            NewTicket("t1", status: TicketStatus.Closed, at: "2026-09-11T09:00:00.000")));

        var result = await TicketStorageSync.RunAsync(db, storage);

        Assert.Equal(1, result.Pulled);
        Assert.Equal(TicketStatus.Closed, db.GetTickets().Single(t => t.Id == "t1").Status);
    }

    /// <summary>Тикет, заведённый только в хранилище (машина его никогда не видела), приезжает
    /// целиком.</summary>
    [Fact]
    public async Task ATicketThatOnlyExistsInStorage_ArrivesWhole()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var storage = new FakeStorage();
        storage.Seed(StateKey("t9"), TicketStorageSync.Serialize(NewTicket("t9", "тема из хранилища")));

        await TicketStorageSync.RunAsync(db, storage);

        var arrived = Assert.Single(db.GetTickets());
        Assert.Equal("t9", arrived.Id);
        Assert.Equal("тема из хранилища", arrived.Text);
    }

    /// <summary>Устаревшее состояние из хранилища НЕ переоткрывает тикет, закрытый на машине, — и
    /// машина тут же дописывает в бакет своё, более свежее. Иначе две машины бесконечно
    /// переоткрывали бы друг другу один тикет.</summary>
    [Fact]
    public async Task StaleStorageState_DoesNotReopenALocallyClosedTicket_AndIsOverwritten()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        db.InsertTicketIfMissing(NewTicket("t1"));
        var storage = new FakeStorage();
        await TicketStorageSync.RunAsync(db, storage);

        db.ApplyTicketStatusIfNewer("t1", TicketStatus.Closed, "2026-09-11T12:00:00.000");
        // В бакет тем временем лёг чужой снимок с более ранней отметкой времени.
        storage.Seed(StateKey("t1"), TicketStorageSync.Serialize(
            NewTicket("t1", status: TicketStatus.Open, at: "2026-09-11T08:00:00.000")));

        await TicketStorageSync.RunAsync(db, storage);

        Assert.Equal(TicketStatus.Closed, db.GetTickets().Single().Status);
        var inBucket = TicketStorageSync.TryParse(storage.Objects[StateKey("t1")])!;
        Assert.Equal(TicketStatus.Closed, inBucket.Status);
    }

    /// <summary>Текст тикета из хранилища не переписывает местный. Тикет после создания правят
    /// одним способом — сменой статуса; приедь сюда чужой текст, на двух машинах разошлись бы две
    /// редакции одной жалобы.</summary>
    [Fact]
    public async Task IncomingText_DoesNotOverwriteTheLocalOne()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        db.InsertTicketIfMissing(NewTicket("t1", "исходный текст"));
        var storage = new FakeStorage();
        storage.Seed(StateKey("t1"), TicketStorageSync.Serialize(
            NewTicket("t1", "подменённый текст", TicketStatus.Closed, "2026-09-11T09:00:00.000")));

        await TicketStorageSync.RunAsync(db, storage);

        var local = db.GetTickets().Single();
        Assert.Equal("исходный текст", local.Text);
        Assert.Equal(TicketStatus.Closed, local.Status);
    }

    // ── Слияние двух машин ───────────────────────────────────────────────────

    /// <summary>Две машины правят РАЗНЫЕ тикеты между обменами — выживают оба изменения. У снимка
    /// целым файлом (обмен конфигом) это было бы невозможно: тот, кто записал вторым, стёр бы
    /// чужое.</summary>
    [Fact]
    public async Task TwoMachines_ChangingDifferentTickets_BothChangesSurvive()
    {
        using var fileA = new TempDb();
        using var fileB = new TempDb();
        using var dbA = new Database(fileA.Path);
        using var dbB = new Database(fileB.Path);
        var storage = new FakeStorage();

        dbA.InsertTicketIfMissing(NewTicket("t1"));
        dbB.InsertTicketIfMissing(NewTicket("t2", "вторая тема"));
        await TicketStorageSync.RunAsync(dbA, storage);
        await TicketStorageSync.RunAsync(dbB, storage);
        await TicketStorageSync.RunAsync(dbA, storage);

        // Обе машины закрывают СВОЙ тикет, не зная о чужом действии.
        dbA.ApplyTicketStatusIfNewer("t1", TicketStatus.Closed, "2026-09-11T12:00:00.000");
        dbB.ApplyTicketStatusIfNewer("t2", TicketStatus.InProgress, "2026-09-11T12:00:01.000");

        await TicketStorageSync.RunAsync(dbA, storage);
        await TicketStorageSync.RunAsync(dbB, storage);
        await TicketStorageSync.RunAsync(dbA, storage);

        Assert.Equal(TicketStatus.Closed, dbA.GetTickets().Single(t => t.Id == "t1").Status);
        Assert.Equal(TicketStatus.InProgress, dbA.GetTickets().Single(t => t.Id == "t2").Status);
        Assert.Equal(TicketStatus.Closed, dbB.GetTickets().Single(t => t.Id == "t1").Status);
        Assert.Equal(TicketStatus.InProgress, dbB.GetTickets().Single(t => t.Id == "t2").Status);
    }

    /// <summary>Две машины правят ОДИН тикет. Побеждает более поздняя отметка времени, и обе машины
    /// приходят к ней же — даже если в бакет последним лёг проигравший.</summary>
    [Fact]
    public async Task TwoMachines_ChangingTheSameTicket_ConvergeOnTheLatestTimestamp()
    {
        using var fileA = new TempDb();
        using var fileB = new TempDb();
        using var dbA = new Database(fileA.Path);
        using var dbB = new Database(fileB.Path);
        var storage = new FakeStorage();

        dbA.InsertTicketIfMissing(NewTicket("t1"));
        await TicketStorageSync.RunAsync(dbA, storage);
        await TicketStorageSync.RunAsync(dbB, storage);

        dbA.ApplyTicketStatusIfNewer("t1", TicketStatus.Closed, "2026-09-11T15:00:00.000");
        dbB.ApplyTicketStatusIfNewer("t1", TicketStatus.InProgress, "2026-09-11T14:00:00.000");

        // Проигравший (B) кладёт своё ПОСЛЕ победителя — в бакете временно остаётся старшее
        // состояние.
        await TicketStorageSync.RunAsync(dbA, storage);
        await TicketStorageSync.RunAsync(dbB, storage);
        // Ещё по проходу каждому: A видит чужое устаревшее состояние и возвращает своё, B его
        // забирает.
        await TicketStorageSync.RunAsync(dbA, storage);
        await TicketStorageSync.RunAsync(dbB, storage);

        Assert.Equal(TicketStatus.Closed, dbA.GetTickets().Single().Status);
        Assert.Equal(TicketStatus.Closed, dbB.GetTickets().Single().Status);
        Assert.Equal(TicketStatus.Closed, TicketStorageSync.TryParse(storage.Objects[StateKey("t1")])!.Status);
    }

    // ── Автоотчёты о сбоях ───────────────────────────────────────────────────

    /// <summary>Автоотчёты возятся, но ОТДЕЛЬНОЙ папкой: вопрос владельца — «что открыто, что нет»,
    /// и семь стектрейсов среди живых тем его забивают. Ровно так же они разведены и в самой
    /// программе — спрятаны за галку, а не выброшены.</summary>
    [Fact]
    public async Task CrashReports_GoToTheirOwnFolder_AwayFromLiveTopics()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        db.InsertTicketIfMissing(NewTicket("t1"));
        db.InsertTicketIfMissing(NewTicket("crash1",
            $"{TicketAutoReports.TextPrefix}\nSystem.NullReferenceException", role: TicketAutoReports.SystemRole));
        var storage = new FakeStorage();

        await TicketStorageSync.RunAsync(db, storage);

        Assert.Contains($"{TicketStorageSync.StateFolder}/t1.json", storage.Objects.Keys);
        Assert.Contains($"{TicketStorageSync.CrashFolder}/crash1.json", storage.Objects.Keys);
        Assert.DoesNotContain($"{TicketStorageSync.StateFolder}/crash1.json", storage.Objects.Keys);
    }

    /// <summary>Закрыть автоотчёт можно тем же способом, что и живую тему: правила у обеих папок
    /// одинаковые.</summary>
    [Fact]
    public async Task ACrashReport_CanBeClosedFromStorage()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var crash = NewTicket("crash1", $"{TicketAutoReports.TextPrefix}\nSystem.IO.IOException",
            role: TicketAutoReports.SystemRole);
        db.InsertTicketIfMissing(crash);
        var storage = new FakeStorage();
        await TicketStorageSync.RunAsync(db, storage);

        crash.Status = TicketStatus.Closed;
        crash.UpdatedAt = "2026-09-11T09:00:00.000";
        storage.Seed($"{TicketStorageSync.CrashFolder}/crash1.json", TicketStorageSync.Serialize(crash));

        await TicketStorageSync.RunAsync(db, storage);

        Assert.Equal(TicketStatus.Closed, db.GetTickets().Single().Status);
    }

    // ── Пропажи, мусор, обрывы ───────────────────────────────────────────────

    /// <summary>Объект стёрли в бакете руками (страница «Хранилище» это умеет). Удалением тикета
    /// это НЕ считается — тикеты в этой программе не удаляются вовсе, — поэтому он выкладывается
    /// заново.</summary>
    [Fact]
    public async Task AnObjectDeletedInTheBucket_IsUploadedAgain()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        db.InsertTicketIfMissing(NewTicket("t1"));
        var storage = new FakeStorage();
        await TicketStorageSync.RunAsync(db, storage);
        storage.Remove(StateKey("t1"));

        var result = await TicketStorageSync.RunAsync(db, storage);

        Assert.Equal(1, result.Pushed);
        Assert.Contains(StateKey("t1"), storage.Objects.Keys);
        Assert.Single(db.GetTickets());
    }

    /// <summary>Битый (или недочитанный) объект считается сбоем, но не срывает проход: остальные
    /// тикеты приезжают, а счётчик сбоев уходит наружу — молчащий обмен уже однажды стоил дней
    /// поисков (см. автообновление и автоотправку конфига).</summary>
    [Fact]
    public async Task AnUnreadableObject_IsCounted_ButTheRestStillArrives()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var storage = new FakeStorage();
        storage.Seed(StateKey("good"), TicketStorageSync.Serialize(NewTicket("good")));
        storage.Seed(StateKey("bad"), "{ это не json");
        storage.Seed(StateKey("offline"), TicketStorageSync.Serialize(NewTicket("offline")));
        storage.UnreadableKeys.Add(StateKey("offline"));

        var result = await TicketStorageSync.RunAsync(db, storage);

        Assert.True(result.Ok);
        Assert.Equal(2, result.Failed);
        Assert.Contains(db.GetTickets(), t => t.Id == "good");
    }

    /// <summary>Битый объект перечитывается на следующем проходе, а не помечается разобранным:
    /// иначе исправленный кем-то файл никогда бы не доехал.</summary>
    [Fact]
    public async Task AnUnreadableObject_IsRetriedNextTime()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var storage = new FakeStorage();
        storage.Seed(StateKey("t1"), "{ это не json");

        await TicketStorageSync.RunAsync(db, storage);
        storage.Seed(StateKey("t1"), TicketStorageSync.Serialize(NewTicket("t1")));
        await TicketStorageSync.RunAsync(db, storage);

        Assert.Single(db.GetTickets());
    }

    /// <summary>Хранилище не ответило — это ошибка прохода целиком, а не «всё в порядке, ничего не
    /// приехало». Местные тикеты при этом целы.</summary>
    [Fact]
    public async Task WhenTheBucketIsUnreachable_TheOutcomeSaysSo()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        db.InsertTicketIfMissing(NewTicket("t1"));
        var storage = new FakeStorage { ListError = "хранилище не ответило вовремя" };

        var result = await TicketStorageSync.RunAsync(db, storage);

        Assert.False(result.Ok);
        Assert.Equal("хранилище не ответило вовремя", result.Error);
        Assert.Equal(0, storage.Puts);
        Assert.Single(db.GetTickets());
    }

    /// <summary>Не удалось положить — тикет остаётся неотправленным и уходит на следующем проходе.
    /// Запомни мы его как выложенный, он не уехал бы уже никогда.</summary>
    [Fact]
    public async Task AFailedUpload_IsRetriedOnTheNextPass()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        db.InsertTicketIfMissing(NewTicket("t1"));
        var storage = new FakeStorage { PutError = "хранилище не ответило вовремя" };

        var first = await TicketStorageSync.RunAsync(db, storage);
        Assert.Equal(1, first.Failed);
        Assert.Empty(storage.Objects);

        storage.PutError = null;
        var second = await TicketStorageSync.RunAsync(db, storage);

        Assert.Equal(1, second.Pushed);
        Assert.Contains(StateKey("t1"), storage.Objects.Keys);
    }

    /// <summary>Разовая выгрузка архивом лежит в той же папке верхнего уровня и обменом не
    /// трогается — ни как тикет, ни как мусор.</summary>
    [Fact]
    public async Task TheOneOffExportArchive_IsLeftAlone()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var storage = new FakeStorage();
        storage.Seed("tickets/tickets_20260824_1530_deadbeef.zip", "PK...");

        var result = await TicketStorageSync.RunAsync(db, storage);

        Assert.True(result.Ok);
        Assert.Equal(0, result.Pulled);
        Assert.Equal(0, storage.Gets);
        Assert.Empty(db.GetTickets());
    }

    // ── Разбор объекта, который правили руками ───────────────────────────────

    /// <summary>Объект правит человек (или другая программа), поэтому разбор терпимый: без
    /// отметки правки берётся время создания, незнакомый статус — «Открыт». Потерять тикет из виду
    /// хуже, чем показать лишний.</summary>
    [Fact]
    public void TryParse_FillsInWhatAHandWrittenObjectOmits()
    {
        var ticket = TicketStorageSync.TryParse("""
            { "id": "t1", "text": "правлено руками", "createdAt": "2026-09-01T08:00:00.000" }
            """);

        Assert.NotNull(ticket);
        Assert.Equal("2026-09-01T08:00:00.000", ticket!.UpdatedAt);
        Assert.Equal(TicketStatus.Open, ticket.Status);
        Assert.Equal(TicketType.Other, ticket.Type);
    }

    /// <summary>«resolved», «закрыт» — не наши слова, но намерение однозначное. Иначе закрытие,
    /// написанное чужой рукой, молча ничего не делало бы.</summary>
    [Theory]
    [InlineData("closed")]
    [InlineData("Closed")]
    [InlineData("resolved")]
    [InlineData("закрыт")]
    public void TryParse_UnderstandsTheUsualWordsForClosed(string written)
    {
        var ticket = TicketStorageSync.TryParse($$"""
            { "id": "t1", "status": "{{written}}", "createdAt": "2026-09-01T08:00:00.000" }
            """);

        Assert.Equal(TicketStatus.Closed, ticket!.Status);
    }

    [Fact]
    public void TryParse_OnGarbage_ReturnsNullInsteadOfThrowing()
    {
        Assert.Null(TicketStorageSync.TryParse("<html>вход в панель</html>"));
        Assert.Null(TicketStorageSync.TryParse("""{ "text": "без идентификатора" }"""));
    }

    /// <summary>Кириллица в файле остаётся кириллицей: эти объекты читают и правят глазами.</summary>
    [Fact]
    public void Serialize_KeepsCyrillicReadable()
    {
        var json = TicketStorageSync.Serialize(NewTicket("t1", "не печатается наклейка"));

        Assert.Contains("не печатается наклейка", json);
        Assert.DoesNotContain("\\u04", json);
    }
}

/// <summary>Перевод между ключом обмена («tickets/state/…») и настоящим ключом объекта в бакете.
/// Бакет у предприятия общий, и его часть отделена ПРЕФИКСОМ из настроек — промахнись перевод, и
/// тикеты легли бы в чужую часть бакета (либо не нашлись бы в своей). Тикеты не зашифрованы,
/// поэтому обмен запрещён: перевод ключей проверяем напрямую, а отсутствие HTTP — обработчиком.</summary>
public class TicketStorageKeyMappingTests
{
    private static S3Settings Settings(string prefix) =>
        new("https://s3.twcstorage.ru", "amperus", "ru-1", prefix, "AK", "SK",
            "https://fs.elitacompany.ru", true);

    private sealed class Recorder : System.Net.Http.HttpMessageHandler
    {
        private readonly string _body;
        public Recorder(string body = "") => _body = body;
        public List<(string Method, string Url)> Seen { get; } = new();
        public List<string> Conditions { get; } = new();

        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request.Method.Method, request.RequestUri!.AbsoluteUri));
            Conditions.Add(request.Headers.TryGetValues("If-None-Match", out var values) ? string.Join(",", values) : "");
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent(_body),
            });
        }
    }

    // Прямой вызов нужен для проверки раскладки без обхода запрета незашифрованного обмена.
    private const System.Reflection.BindingFlags PrivateInstance =
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

    private static string RootPrefix(S3TicketStorage storage)
    {
        var property = typeof(S3TicketStorage).GetProperty("RootPrefix", PrivateInstance);
        Assert.NotNull(property);
        return Assert.IsType<string>(property.GetValue(storage));
    }

    private static string? MapKey(S3TicketStorage storage, string methodName, string key)
    {
        var method = typeof(S3TicketStorage).GetMethod(methodName, PrivateInstance);
        Assert.NotNull(method);
        return (string?)method.Invoke(storage, new object[] { key });
    }

    /// <summary>События ручной выдачи не зашифрованы: запрет S3 действует даже внутри выделенной
    /// папки. Прежнего разрешения на атомарную запись больше нет.</summary>
    [Fact]
    public async Task ManualIssue_WithoutEncryption_IsDeniedInsideAndOutsideDedicatedFolder()
    {
        var recorder = new Recorder();
        var client = new S3Client(new System.Net.Http.HttpClient(recorder));
        var s = Settings("antarus");
        var storage = new S3TicketStorage(s, client);
        Assert.True(s.CanPublish);
        Assert.False(storage.CanSync);

        foreach (var key in new[] { "tickets/remote-requests/test.json", "elsewhere/test.json" })
        {
            var result = await client.PutManualIssueIfAbsentAsync(s, "antarus/" + key, System.Text.Encoding.UTF8.GetBytes("{}"));
            Assert.False(result.Ok);
            Assert.False(string.IsNullOrEmpty(result.Error));
            Assert.False(string.IsNullOrEmpty(await storage.PutImmutableManualIssueAsync(key, "{}")));
            Assert.Empty(recorder.Seen);
        }
    }

    /// <summary>Префикс сохраняется в раскладке, но не разрешает отправку: без шифрования
    /// тикеты запрещено выгружать в S3 даже с заполненными настройками.</summary>
    [Fact]
    public async Task Put_WithConfiguredPrefix_MapsKeyButDoesNotReachNetwork()
    {
        var recorder = new Recorder();
        var settings = Settings("antarus");
        var storage = new S3TicketStorage(settings, new S3Client(new System.Net.Http.HttpClient(recorder)));

        Assert.Equal("antarus/tickets", RootPrefix(storage));
        Assert.Equal("antarus/tickets/state/9b1c-42.json", MapKey(storage, "Absolute", "tickets/state/9b1c-42.json"));

        Assert.True(settings.CanPublish);
        Assert.False(storage.CanSync);
        Assert.False(string.IsNullOrEmpty(await storage.PutAsync("tickets/state/9b1c-42.json", "{}")));
        Assert.Empty(recorder.Seen);
    }

    /// <summary>Без префикса ключ остаётся без начального слеша. Запрет незашифрованных
    /// тикетов в S3 действует и для корня бакета.</summary>
    [Fact]
    public async Task Put_WithoutPrefix_MapsKeyAtRootButDoesNotReachNetwork()
    {
        var recorder = new Recorder();
        var settings = Settings("");
        var storage = new S3TicketStorage(settings, new S3Client(new System.Net.Http.HttpClient(recorder)));

        Assert.Equal("tickets", RootPrefix(storage));
        Assert.Equal("tickets/state/9b1c-42.json", MapKey(storage, "Absolute", "tickets/state/9b1c-42.json"));
        Assert.Equal("tickets/state/9b1c-42.json", MapKey(storage, "Relative", "tickets/state/9b1c-42.json"));

        Assert.True(settings.CanPublish);
        Assert.False(storage.CanSync);
        Assert.False(string.IsNullOrEmpty(await storage.PutAsync("tickets/state/9b1c-42.json", "{}")));
        Assert.Empty(recorder.Seen);
    }

    /// <summary>Обратный перевод должен узнавать только свою папку тикетов. Сам список из S3
    /// не запрашиваем: обмен отключён, пока тикеты не зашифрованы.</summary>
    [Fact]
    public async Task List_MapsOnlyTicketKeysBackButDoesNotReachNetwork()
    {
        var recorder = new Recorder();
        var settings = Settings("antarus");
        var storage = new S3TicketStorage(settings, new S3Client(new System.Net.Http.HttpClient(recorder)));

        Assert.Equal("antarus/tickets/", MapKey(storage, "Absolute", "tickets") + "/");
        var relativeKey = MapKey(storage, "Relative", "antarus/tickets/state/9b1c-42.json");
        Assert.Equal("tickets/state/9b1c-42.json", relativeKey);
        Assert.True(TicketStorageSync.IsTicketObject(relativeKey!));
        Assert.Null(MapKey(storage, "Relative", "antarus/instructions/i.pdf"));
        Assert.Null(MapKey(storage, "Relative", "other/tickets/state/9b1c-42.json"));
        Assert.Null(MapKey(storage, "Relative", "antarus/tickets-other/state/9b1c-42.json"));

        Assert.True(settings.CanPublish);
        Assert.False(storage.CanSync);
        var listing = await storage.ListAsync("tickets/");

        Assert.False(listing.Ok);
        Assert.False(string.IsNullOrEmpty(listing.Error));
        Assert.Empty(listing.Entries);
        Assert.Empty(recorder.Seen);
    }

    /// <summary>Ключей нет — обмен молча не делается, ровно как выкладка инструкций (это ШТАТНОЕ
    /// состояние, см. S3Settings). Никаких запросов в сеть при этом не уходит.</summary>
    [Fact]
    public async Task WithoutCredentials_NothingIsRequested()
    {
        var recorder = new Recorder();
        var settings = new S3Settings("https://s3.twcstorage.ru", "amperus", "ru-1", "", "", "",
            "https://fs.elitacompany.ru", true);
        var storage = new S3TicketStorage(settings, new S3Client(new System.Net.Http.HttpClient(recorder)));

        Assert.False(storage.CanSync);
        Assert.False((await storage.ListAsync("tickets/")).Ok);
        Assert.Empty(recorder.Seen);
    }
}
