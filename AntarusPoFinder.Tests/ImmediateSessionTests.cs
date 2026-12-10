using System.Text.Json;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Microsoft.Data.Sqlite;

namespace AntarusPoFinder.Tests;

public class ImmediateSessionTests
{
    [Theory]
    [InlineData("administrator")]
    [InlineData("naladchik")]
    [InlineData("programmer")]
    public void ImmediateTermination_RequiresSuperAdmin(string role)
    {
        var now = DateTime.Now;
        var session = new AppSession { SessionId = "other", HeartbeatAt = now.ToString("yyyy-MM-dd HH:mm:ss") };
        Assert.Contains("только супер-администратор", AppSessions.TerminationRefusal(role, session, "own", now, true));
        Assert.Null(AppSessions.TerminationRefusal("superadmin", session, "own", now, true));
        Assert.Contains("ваш собственный", AppSessions.TerminationRefusal("superadmin", session, "other", now, true));
    }

    [Fact]
    public void ImmediateTermination_BypassesOperationDelay_ButOrdinaryWaits()
    {
        var active = new[] { new LongOperation(LongOperationKind.PlcDeploy, "plc", "Заливка в ПЛК", DateTime.Now) };
        var session = new AppSession { EndedAt = "2026-12-10 10:00:00", EndedBy = "super-admin" };
        Assert.NotNull(AppSessions.ShutdownDelayReason(session, active));
        session.EndImmediately = true;
        Assert.Null(AppSessions.ShutdownDelayReason(session, active));
        Assert.Contains("super-admin принудительно завершил", AppSessions.TerminationNotice(session));
    }

    [Fact]
    public void Merge_ForcedDecisionWinsInBothDirectionsWithItsAuthor_AndSurvivesFreshHeartbeat()
    {
        var ordinary = new AppSession { SessionId = "s", EndedAt = "2026-12-10 10:00:00", EndedBy = "first-admin" };
        var forced = new AppSession { SessionId = "s", EndedAt = "2026-12-10 10:01:00", EndedBy = "security-admin", EndImmediately = true };
        foreach (var merged in new[] { AppSessions.Merge(ordinary, forced), AppSessions.Merge(forced, ordinary), AppSessions.Merge(null, forced) })
        {
            var heartbeat = new AppSession { SessionId = "s", HeartbeatAt = "2026-12-10 11:00:00" };
            var roundTrip = AppSessions.Merge(heartbeat, AppSessions.Merge(merged, heartbeat));
            Assert.True(roundTrip.EndImmediately);
            Assert.Equal(forced.EndedAt, roundTrip.EndedAt);
            Assert.Equal("security-admin", roundTrip.EndedBy);
            Assert.Equal(heartbeat.HeartbeatAt, roundTrip.HeartbeatAt);
        }
        var laterForced = new AppSession { EndImmediately = true, EndedAt = "2026-12-10 10:02:00", EndedBy = "later-admin" };
        Assert.Equal("security-admin", AppSessions.Merge(forced, laterForced).EndedBy);
        Assert.Equal("security-admin", AppSessions.Merge(laterForced, forced).EndedBy);
    }

    [Fact]
    public void TwoMachines_ForceArrivesViaSessionsFileAndFullConfig_AndCannotBeDowngraded()
    {
        using var machines = new TwoMachines();
        machines.DbA.StartSession(new AppSession { SessionId = "target", UserLogin = "operator" });
        ConfigSyncService.PushOwnSessions(machines.SvcA, machines.Root.Path);
        ConfigSyncService.PullForeignSessions(machines.SvcB, machines.Root.Path);
        machines.DbB.RequestEndSession("target", "super-admin", immediately: true);
        ConfigSyncService.PushOwnSessions(machines.SvcB, machines.Root.Path);

        // Пока цель не получила команду, она публикует свежий heartbeat без нового признака.
        machines.DbA.HeartbeatSession("target", "operator-after-switch");
        ConfigSyncService.PushOwnSessions(machines.SvcA, machines.Root.Path);
        Assert.Equal("operator-after-switch", Assert.Single(ConfigSyncService.ReadSessionsForTermination(
            ConfigSyncService.SessionsPathFor(machines.Root.Path))).UserLogin);
        ConfigSyncService.PullForeignSessions(machines.SvcA, machines.Root.Path);
        var target = machines.DbA.FindSession("target")!;
        Assert.True(target.EndImmediately);
        Assert.Equal("super-admin", target.EndedBy);
        var exported = machines.DbA.ExportHierarchyData();
        var json = JsonSerializer.Serialize(exported);
        Assert.Contains("\"end_immediately\":true", json);
        using var thirdFile = new TempDb();
        using var third = new Database(thirdFile.Path);
        third.ImportHierarchyData(JsonSerializer.Deserialize<HierarchyExportData>(json)!);
        Assert.True(third.FindSession("target")!.EndImmediately);
        Assert.Equal("super-admin", third.FindSession("target")!.EndedBy);
    }

    [Fact]
    public void Database_OrdinaryRequestCanBeEscalated_WithoutChangingRepeatedForceAuthor()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        db.StartSession(new AppSession { SessionId = "s" });
        db.RequestEndSession("s", "ordinary");
        var session = db.FindSession("s")!;
        Assert.False(session.EndImmediately);
        Assert.Null(AppSessions.TerminationRefusal("superadmin", session, "own", DateTime.Now, true));
        db.RequestEndSession("s", "security", true);
        var forced = db.FindSession("s")!;
        db.RequestEndSession("s", "other", true);
        db.RequestEndSession("s", "ordinary");
        Assert.True(db.FindSession("s")!.EndImmediately);
        Assert.Equal("security", db.FindSession("s")!.EndedBy);
        Assert.Equal(forced.EndedAt, db.FindSession("s")!.EndedAt);
        Assert.NotNull(AppSessions.TerminationRefusal("superadmin", forced, "own", DateTime.Now, true));
    }

    [Fact]
    public void Migration_OldDatabaseDefaultsToOrdinary_AndCanReopenTwice()
    {
        using var file = new TempDb();
        using (var connection = new SqliteConnection($"Data Source={file.Path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE app_sessions (session_id TEXT PRIMARY KEY, origin_id TEXT DEFAULT '', machine_name TEXT DEFAULT '',
                    user_login TEXT DEFAULT '', app_version TEXT DEFAULT '', channel TEXT DEFAULT '', started_at TEXT DEFAULT '',
                    heartbeat_at TEXT DEFAULT '', ended_at TEXT DEFAULT '', ended_by TEXT DEFAULT '', closed_at TEXT DEFAULT '');
                INSERT INTO app_sessions (session_id) VALUES ('old');
                """;
            command.ExecuteNonQuery();
        }
        using (var db = new Database(file.Path))
        {
            Assert.False(db.FindSession("old")!.EndImmediately);
            db.RequestEndSession("old", "security", true);
        }
        using (var reopened = new Database(file.Path)) Assert.True(reopened.FindSession("old")!.EndImmediately);
        using (var reopened = new Database(file.Path)) Assert.Equal("security", reopened.FindSession("old")!.EndedBy);
    }
}
