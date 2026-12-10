using System.Globalization;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class SessionCollapseTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 7, 30, 0);
    private static string Stamp(DateTime time) => time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static AppSession Session(string id, int minute, bool closed = false,
        string machine = "PC-1", string login = "ilia", string channel = "бета") => new()
    {
        SessionId = id,
        MachineName = machine,
        UserLogin = login,
        Channel = channel,
        AppVersion = "2.3.13",
        StartedAt = Stamp(Now.Date.AddHours(7).AddMinutes(minute)),
        HeartbeatAt = Stamp(Now.Date.AddHours(7).AddMinutes(minute)),
        ClosedAt = closed ? Stamp(Now.Date.AddHours(7).AddMinutes(minute + 1)) : "",
    };

    [Fact]
    public void Restart_ShowsLatestSessionWithLaunchCountAndFirstStart()
    {
        var old = Session("old", 22, closed: true);
        var current = Session("current", 28);

        var row = Assert.Single(AppSessions.Collapse(new[] { current, old }, Now));

        Assert.Equal("current", row.SessionId);
        Assert.Equal(current.HeartbeatAt, row.HeartbeatAt);
        Assert.Equal(current.StartedAt, row.StartedAt);
        Assert.Equal(2, row.LaunchCount);
        Assert.Equal(old.StartedAt, row.FirstStartedAt);
        Assert.True(AppSessions.CanTerminate("superadmin", row, "another-session", Now));
        // Склейка не должна переписывать исходники, которые потом уходят в базу и обмен.
        Assert.Equal(1, current.LaunchCount);
        Assert.Empty(current.FirstStartedAt);
        Assert.NotSame(current, row);
    }

    [Fact]
    public void DifferentMachines_StaySeparate()
    {
        var rows = AppSessions.Collapse(new[]
        {
            Session("a", 22, closed: true), Session("b", 28, machine: "PC-2"),
        }, Now);

        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(1, row.LaunchCount));
    }

    [Fact]
    public void DifferentChannels_StaySeparate()
    {
        var rows = AppSessions.Collapse(new[]
        {
            Session("a", 22, closed: true), Session("b", 28, channel: "рабочая"),
        }, Now);

        Assert.Equal(2, rows.Count);
    }

    [Fact]
    public void GroupKey_IgnoresCaseAndSurroundingSpaces()
    {
        var row = Assert.Single(AppSessions.Collapse(new[]
        {
            Session("old", 22, closed: true, machine: " pc-1 ", login: " ILIA ", channel: " БЕТА "),
            Session("new", 28),
        }, Now));

        Assert.Equal("new", row.SessionId);
        Assert.Equal(2, row.LaunchCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoLiveCopies_BothRemainVisibleAndHideInactiveHistory(bool ending)
    {
        var old = Session("old", 10, closed: true);
        var first = Session("first", 22);
        if (ending) first.EndedAt = Stamp(Now.AddMinutes(-1));

        var rows = AppSessions.Collapse(new[] { old, first, Session("second", 28) }, Now);

        Assert.Equal(new[] { "second", "first" }, rows.Select(s => s.SessionId));
        Assert.All(rows, row => Assert.True(AppSessions.IsLive(row, Now)));
        Assert.Equal(2, rows[0].LaunchCount);
        Assert.Equal(old.StartedAt, rows[0].FirstStartedAt);
        Assert.Equal(1, rows[1].LaunchCount);
        Assert.Equal(first.StartedAt, rows[1].FirstStartedAt);
    }

    [Fact]
    public void StaleAndClosedHistory_ShowsLatestHeartbeatAndEarliestStart()
    {
        var stale = Session("stale", 5);
        stale.StartedAt = Stamp(Now.AddHours(-2));
        stale.HeartbeatAt = Stamp(Now.AddHours(-1));
        var closed = Session("closed", 22, closed: true);

        var row = Assert.Single(AppSessions.Collapse(new[] { stale, closed }, Now));

        Assert.Equal("closed", row.SessionId);
        Assert.Equal(stale.StartedAt, row.FirstStartedAt);
        Assert.Equal(2, row.LaunchCount);
    }

    [Theory]
    [InlineData("naladchik", 1)]
    [InlineData("administrator", 1)]
    [InlineData("superadmin", 2)]
    public void Visible_CollapsesRestartsAndPreservesRoleFiltering(string role, int count)
    {
        var rows = AppSessions.Visible(new[]
        {
            Session("own-old", 22, closed: true), Session("own-new", 28),
            Session("other-old", 21, closed: true, login: "petrov"),
            Session("other-new", 27, login: "petrov"),
        }, role, " ILIA ", Now);

        Assert.Equal(count, rows.Count);
        Assert.All(rows, row => Assert.Equal(2, row.LaunchCount));
        Assert.Contains(rows, row => row.SessionId == "own-new");
        if (role != "superadmin") Assert.All(rows, row => Assert.Equal("ilia", row.UserLogin));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(90)]
    public void PruneOldSessions_UsesSuppliedRetentionIncludingStaleUnclosedRows(int days)
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cutoff = Now.AddDays(-days);
        db.MergeSessions(new[]
        {
            new AppSession { SessionId = "expired", HeartbeatAt = Stamp(cutoff.AddSeconds(-1)) },
            new AppSession { SessionId = "boundary", HeartbeatAt = Stamp(cutoff) },
            new AppSession { SessionId = "recent", HeartbeatAt = Stamp(cutoff.AddDays(1)), ClosedAt = Stamp(Now) },
            new AppSession { SessionId = "unknown", HeartbeatAt = "" },
        });

        Assert.Equal(1, db.PruneOldSessions(Now, TimeSpan.FromDays(days)));
        Assert.Equal(new[] { "boundary", "recent", "unknown" },
            db.GetSessions().Select(s => s.SessionId).OrderBy(s => s));
    }

    [Fact]
    public void SessionKeepDays_DefaultsToLoginAndUsesExplicitOverride()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);

        Assert.Equal("0", cfg.Get("session_keep_days"));
        Assert.Equal(14, cfg.SessionKeepDays());
        cfg.SetAdRequireLoginDefaultDays(23);
        foreach (var value in new[] { "", "0", "invalid", "-1" })
        {
            cfg.Set("session_keep_days", value);
            Assert.Equal(23, cfg.SessionKeepDays());
        }

        cfg.SetSessionKeepDays(45);
        cfg.SetAdRequireLoginDefaultDays(7);
        Assert.Equal(45, new ConfigService(db).SessionKeepDays());
        cfg.SetSessionKeepDays(0);
        Assert.Equal(7, cfg.SessionKeepDays());
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(90, true)]
    public void SessionExchange_UsesConfiguredRetention(int days, bool retained)
    {
        using var machines = new TwoMachines();
        machines.SvcA.Cfg.SetSessionKeepDays(days);
        machines.DbA.MergeSessions(new[]
        {
            new AppSession
            {
                SessionId = "old", OriginId = machines.DbA.UsageOriginId(),
                HeartbeatAt = Stamp(DateTime.Now.AddDays(-70)),
            },
        });

        ConfigSyncService.PushOwnSessions(machines.SvcA, machines.Root.Path);
        ConfigSyncService.PullForeignSessions(machines.SvcB, machines.Root.Path);

        Assert.Equal(retained, machines.DbB.FindSession("old") is not null);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(35)]
    public void SessionKeepDays_TravelsWithSharedConfig(int days)
    {
        using var machines = new TwoMachines();
        machines.SetSharedRoot();
        machines.CfgA.SetSessionKeepDays(days);
        machines.CfgB.SetSessionKeepDays(90);

        ConfigSyncService.Export(machines.SvcA, machines.Root.Path, "admin");
        ConfigSyncService.Apply(machines.SvcB, ConfigSyncService.ConfigPathFor(machines.Root.Path), machines.Root.Path);

        Assert.Equal(days.ToString(), machines.CfgB.Get("session_keep_days"));
        Assert.Equal(days > 0 ? days : machines.CfgB.AdRequireLoginDefaultDays(), machines.CfgB.SessionKeepDays());
    }
}
