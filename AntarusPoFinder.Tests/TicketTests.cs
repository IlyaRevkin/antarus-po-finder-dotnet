using System;
using System.IO;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Tests.TestHelpers;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>Covers the Core.Data.Database half of the Тикеты feature — the event-file read/write
/// side (TicketSyncService) lives in AntarusPoFinder.App, which this test project deliberately
/// doesn't reference (it's a net8.0-windows WPF exe, same reason no other App service has a test
/// here either) — so this only exercises what every machine's local apply ultimately runs through:
/// idempotent "create", and last-writer-wins "status change" by timestamp.</summary>
public class TicketTests
{
    [Theory]
    [InlineData("")]
    [InlineData("123456789")]
    public void RustDeskId_RoundTripsThroughDatabase(string rustDeskId)
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path))
        {
            var ticket = NewTicket("remote-assist");
            ticket.RustDeskId = rustDeskId;
            db.InsertTicketIfMissing(ticket);
            Assert.Equal(rustDeskId, Assert.Single(db.GetTickets()).RustDeskId);
        }

        using var reopened = new Database(file.Path);
        Assert.Equal(rustDeskId, Assert.Single(reopened.GetTickets()).RustDeskId);
    }

    [Fact]
    public void RustDeskId_DuplicateCreateFillsMissingIdAndPreservesKnownId()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var ticket = NewTicket("remote-assist");
        db.InsertTicketIfMissing(ticket);
        ticket.RustDeskId = "123456789";
        db.InsertTicketIfMissing(ticket);
        ticket.RustDeskId = "";
        db.InsertTicketIfMissing(ticket);
        ticket.RustDeskId = "987654321";
        db.InsertTicketIfMissing(ticket);

        Assert.Equal("123456789", Assert.Single(db.GetTickets()).RustDeskId);
    }

    [Fact]
    public void RustDeskId_MigratesOldDatabaseAndPreservesTickets()
    {
        using var file = new TempDb();
        using (var connection = new SqliteConnection($"Data Source={file.Path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE tickets (
                    id TEXT PRIMARY KEY, ticket_type TEXT NOT NULL DEFAULT 'other',
                    text TEXT NOT NULL DEFAULT '', status TEXT NOT NULL DEFAULT 'open',
                    created_by TEXT NOT NULL DEFAULT '', created_by_role TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL DEFAULT '', updated_at TEXT NOT NULL DEFAULT ''
                );
                INSERT INTO tickets(id, text) VALUES('legacy', 'Existing ticket');
                """;
            command.ExecuteNonQuery();
        }

        using (var db = new Database(file.Path))
        {
            var ticket = Assert.Single(db.GetTickets());
            Assert.Equal("legacy", ticket.Id);
            Assert.Equal("Existing ticket", ticket.Text);
            Assert.Equal("", ticket.RustDeskId);
            using var connection = new SqliteConnection($"Data Source={file.Path}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA table_info(tickets)";
            using var reader = command.ExecuteReader();
            var columns = new System.Collections.Generic.List<string>();
            while (reader.Read()) columns.Add(reader.GetString(1));
            Assert.Contains("rustdesk_id", columns);
        }

        using var reopened = new Database(file.Path);
        Assert.Equal("", Assert.Single(reopened.GetTickets()).RustDeskId);
    }

    [Theory]
    [InlineData("123456789", "", "2026-07-20T11:00:00.000", "123456789", TicketStatus.Closed)]
    [InlineData("", "987654321", "2026-07-20T10:00:00.000", "987654321", TicketStatus.Open)]
    [InlineData("", "987654321", "2026-07-20T09:00:00.000", "987654321", TicketStatus.Open)]
    [InlineData("123456789", "987654321", "2026-07-20T09:00:00.000", "123456789", TicketStatus.Open)]
    [InlineData("123456789", "987654321", "2026-07-20T11:00:00.000", "987654321", TicketStatus.Closed)]
    public void ApplyRemoteTicket_MergesRustDeskIdWithoutLosingKnownValue(
        string localId, string remoteId, string remoteAt, string expectedId, string expectedStatus)
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var local = NewTicket("remote-assist");
        local.RustDeskId = localId;
        db.InsertTicketIfMissing(local);
        var remote = NewTicket(local.Id, TicketStatus.Closed, remoteAt);
        remote.RustDeskId = remoteId;

        var changed = db.ApplyRemoteTicket(remote);

        var merged = Assert.Single(db.GetTickets());
        Assert.Equal(expectedId, merged.RustDeskId);
        Assert.Equal(expectedStatus, merged.Status);
        Assert.Equal(string.CompareOrdinal(remoteAt, local.UpdatedAt) > 0 ? remoteAt : local.UpdatedAt, merged.UpdatedAt);
        Assert.Equal(expectedId != localId || expectedStatus != local.Status, changed);
        Assert.False(db.ApplyRemoteTicket(remote));
    }

    [Theory]
    [InlineData("")]
    [InlineData("STEND-01")]
    public void MachineName_RoundTripsThroughDatabase(string machineName)
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path))
        {
            var ticket = NewTicket("remote-assist");
            ticket.MachineName = machineName;
            db.InsertTicketIfMissing(ticket);
            Assert.Equal(machineName, Assert.Single(db.GetTickets()).MachineName);
        }

        using var reopened = new Database(file.Path);
        Assert.Equal(machineName, Assert.Single(reopened.GetTickets()).MachineName);
    }

    [Fact]
    public void MachineName_DuplicateCreateFillsMissingNameAndPreservesKnownName()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var ticket = NewTicket("remote-assist");
        db.InsertTicketIfMissing(ticket);
        ticket.MachineName = "STEND-01";
        db.InsertTicketIfMissing(ticket);
        ticket.MachineName = "";
        db.InsertTicketIfMissing(ticket);
        ticket.MachineName = "STEND-02";
        db.InsertTicketIfMissing(ticket);

        Assert.Equal("STEND-01", Assert.Single(db.GetTickets()).MachineName);
    }

    [Fact]
    public void MachineName_MigratesOldDatabaseAndPreservesTickets()
    {
        using var file = new TempDb();
        using (var connection = new SqliteConnection($"Data Source={file.Path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE tickets (
                    id TEXT PRIMARY KEY, ticket_type TEXT NOT NULL DEFAULT 'other',
                    text TEXT NOT NULL DEFAULT '', status TEXT NOT NULL DEFAULT 'open',
                    created_by TEXT NOT NULL DEFAULT '', created_by_role TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL DEFAULT '', updated_at TEXT NOT NULL DEFAULT '',
                    rustdesk_id TEXT NOT NULL DEFAULT ''
                );
                INSERT INTO tickets(id, text, rustdesk_id) VALUES('legacy', 'Existing ticket', '123456789');
                """;
            command.ExecuteNonQuery();
        }

        using (var db = new Database(file.Path))
        {
            var ticket = Assert.Single(db.GetTickets());
            Assert.Equal("legacy", ticket.Id);
            Assert.Equal("Existing ticket", ticket.Text);
            Assert.Equal("", ticket.MachineName);
            Assert.Equal("123456789", ticket.RustDeskId);
            using var connection = new SqliteConnection($"Data Source={file.Path}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT type, \"notnull\", dflt_value FROM pragma_table_info('tickets') WHERE name='machine_name'";
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal("TEXT", reader.GetString(0));
            Assert.Equal(1, reader.GetInt32(1));
            Assert.Equal("''", reader.GetString(2));
            Assert.False(reader.Read());
            ticket.MachineName = "STEND-01";
            db.InsertTicketIfMissing(ticket);
        }

        using var reopened = new Database(file.Path);
        var preserved = Assert.Single(reopened.GetTickets());
        Assert.Equal("STEND-01", preserved.MachineName);
        Assert.Equal("123456789", preserved.RustDeskId);
    }

    [Theory]
    [InlineData("STEND-01", "", "2026-07-20T11:00:00.000", "STEND-01", TicketStatus.Closed)]
    [InlineData("STEND-01", "", "2026-07-20T10:00:00.000", "STEND-01", TicketStatus.Open)]
    [InlineData("STEND-01", "", "2026-07-20T09:00:00.000", "STEND-01", TicketStatus.Open)]
    [InlineData("", "STEND-02", "2026-07-20T10:00:00.000", "STEND-02", TicketStatus.Open)]
    [InlineData("", "STEND-02", "2026-07-20T09:00:00.000", "STEND-02", TicketStatus.Open)]
    [InlineData("STEND-01", "STEND-02", "2026-07-20T09:00:00.000", "STEND-01", TicketStatus.Open)]
    [InlineData("STEND-01", "STEND-02", "2026-07-20T11:00:00.000", "STEND-02", TicketStatus.Closed)]
    public void ApplyRemoteTicket_MergesMachineNameWithoutLosingKnownValue(
        string localName, string remoteName, string remoteAt, string expectedName, string expectedStatus)
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var local = NewTicket("remote-assist");
        local.MachineName = localName;
        db.InsertTicketIfMissing(local);
        var remote = NewTicket(local.Id, TicketStatus.Closed, remoteAt);
        remote.MachineName = remoteName;

        var changed = db.ApplyRemoteTicket(remote);

        var merged = Assert.Single(db.GetTickets());
        Assert.Equal(expectedName, merged.MachineName);
        Assert.Equal(expectedStatus, merged.Status);
        Assert.Equal(string.CompareOrdinal(remoteAt, local.UpdatedAt) > 0 ? remoteAt : local.UpdatedAt, merged.UpdatedAt);
        Assert.Equal(expectedName != localName || expectedStatus != local.Status, changed);
        Assert.False(db.ApplyRemoteTicket(remote));
    }

    private static string NewTempDb() => Path.Combine(Path.GetTempPath(), $"antarus_ticket_test_{Guid.NewGuid():N}.db");

    private static void Cleanup(params string[] dbPaths)
    {
        TempDbFiles.Delete(dbPaths);
    }

    private static Ticket NewTicket(string id, string status = TicketStatus.Open, string at = "2026-07-20T10:00:00.000") => new()
    {
        Id = id,
        Type = TicketType.Bug,
        Text = "тестовый тикет",
        Status = status,
        CreatedBy = "ivanov",
        CreatedByRole = "naladchik",
        CreatedAt = at,
        UpdatedAt = at,
    };

    [Fact]
    public void InsertTicketIfMissing_IsIdempotent()
    {
        var path = NewTempDb();
        try
        {
            using var db = new Database(path);
            var t = NewTicket("t1");

            db.InsertTicketIfMissing(t);
            db.InsertTicketIfMissing(t); // simulates the same "create" event being applied twice

            var all = db.GetTickets();
            Assert.Single(all, x => x.Id == "t1");
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void ApplyTicketStatusIfNewer_AppliesNewerEvent_IgnoresOlderOrEqual()
    {
        var path = NewTempDb();
        try
        {
            using var db = new Database(path);
            db.InsertTicketIfMissing(NewTicket("t1", at: "2026-07-20T10:00:00.000"));

            var appliedNewer = db.ApplyTicketStatusIfNewer("t1", TicketStatus.InProgress, "2026-07-20T11:00:00.000");
            Assert.True(appliedNewer);
            Assert.Equal(TicketStatus.InProgress, db.GetTickets().Find(t => t.Id == "t1")!.Status);

            // An older/duplicate event (e.g. re-pulled from the share, or arriving from another
            // machine out of order) must never move status backwards.
            db.ApplyTicketStatusIfNewer("t1", TicketStatus.Open, "2026-07-20T10:30:00.000");
            Assert.Equal(TicketStatus.InProgress, db.GetTickets().Find(t => t.Id == "t1")!.Status);
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void ApplyTicketStatusIfNewer_UnknownTicket_ReturnsFalse_DoesNotThrow()
    {
        var path = NewTempDb();
        try
        {
            using var db = new Database(path);
            // "status" event pulled before its ticket's "create" event — TicketSyncService.PullNewEvents
            // relies on this returning false-ish/no-op so it can leave the file unmarked and retry later.
            var applied = db.ApplyTicketStatusIfNewer("unknown-ticket", TicketStatus.Closed, "2026-07-20T10:00:00.000");
            Assert.False(applied);
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void TicketSyncApplied_TracksProcessedEventFiles()
    {
        var path = NewTempDb();
        try
        {
            using var db = new Database(path);
            Assert.False(db.IsTicketSyncFileApplied("20260720_100000000_create_abc.json"));

            db.MarkTicketSyncFileApplied("20260720_100000000_create_abc.json");
            Assert.True(db.IsTicketSyncFileApplied("20260720_100000000_create_abc.json"));

            // Marking twice must not throw (INSERT OR IGNORE).
            db.MarkTicketSyncFileApplied("20260720_100000000_create_abc.json");
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void TicketOutbox_EnqueueFlushRemove_RoundTrips()
    {
        var path = NewTempDb();
        try
        {
            using var db = new Database(path);
            db.EnqueueTicketOutbox("file1.json", "{\"a\":1}");
            db.EnqueueTicketOutbox("file2.json", "{\"a\":2}");

            var pending = db.GetTicketOutbox();
            Assert.Equal(2, pending.Count);

            db.RemoveTicketOutbox("file1.json");
            var remaining = db.GetTicketOutbox();
            Assert.Single(remaining);
            Assert.Equal("file2.json", remaining[0].Filename);
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void InsertTicketIfMissing_TwoDistinctTickets_BothReturnedByGetTickets()
    {
        // Regression test: two DIFFERENT tickets (different ids, different authors) must never
        // collapse into one when read back — reported live as "2 tickets exist, only 1 shown".
        // Root cause investigation (live re-test + a synthetic two-different-machine sync repro)
        // found GetTickets()/InsertTicketIfMissing itself always returns/stores both correctly; the
        // reproducible part of the report was actually the DataGrid display (an extremely long
        // ticket text visually dominating the row — see TicketsGrid's ElementStyle/TicketDetailDialog
        // fix), not a data-layer collapse. This test locks in the data-layer half regardless.
        var path = NewTempDb();
        try
        {
            using var db = new Database(path);
            var t1 = new Ticket { Id = "t1", Type = TicketType.Bug, Text = "мсмчсмчс", Status = TicketStatus.Closed, CreatedBy = "Ilia", CreatedByRole = "administrator", CreatedAt = "2026-07-20T19:44:35.547", UpdatedAt = "2026-07-20T19:44:43.563" };
            var t2 = new Ticket { Id = "t2", Type = TicketType.Bug, Text = new string('А', 2000), Status = TicketStatus.Open, CreatedBy = "Ilia", CreatedByRole = "administrator", CreatedAt = "2026-07-20T19:46:03.849", UpdatedAt = "2026-07-20T19:46:03.849" };
            db.InsertTicketIfMissing(t1);
            db.InsertTicketIfMissing(t2);
            db.InsertTicketIfMissing(t1); // re-applying the same "create" event must stay idempotent, not duplicate

            var all = db.GetTickets();
            Assert.Equal(2, all.Count); // both distinct tickets present — never collapses to 1
            Assert.Contains(all, t => t.Id == "t1" && t.Status == TicketStatus.Closed);
            Assert.Contains(all, t => t.Id == "t2" && t.Text.Length == 2000);
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void GetTickets_OrdersNewestFirst()
    {
        var path = NewTempDb();
        try
        {
            using var db = new Database(path);
            db.InsertTicketIfMissing(NewTicket("old", at: "2026-07-01T10:00:00.000"));
            db.InsertTicketIfMissing(NewTicket("new", at: "2026-07-20T10:00:00.000"));

            var all = db.GetTickets();
            Assert.Equal("new", all[0].Id);
            Assert.Equal("old", all[1].Id);
        }
        finally { Cleanup(path); }
    }
}
