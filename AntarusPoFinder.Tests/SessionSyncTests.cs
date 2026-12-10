using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AntarusPoFinder.App;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Infrastructure;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class SessionSyncTests
{
    [Fact]
    public void TwoMachines_ExchangeSessionsAndForeignTerminationRequests()
    {
        using var m = new TwoMachines();
        var a = Start(m.SvcA, "machine-a", "domain\\alice", "1.2.3", "рабочая");
        var b = Start(m.SvcB, "machine-b", "domain\\bob", "2.3.4", "бета");
        Assert.NotEqual(a.OriginId, b.OriginId);

        ConfigSyncService.PushOwnSessions(m.SvcA, m.Root.Path);
        ConfigSyncService.PullForeignSessions(m.SvcB, m.Root.Path);
        AssertSession(a, m.DbB.GetSessions().Single(s => s.SessionId == a.SessionId));

        // Просьба с чужой машины должна попасть в узкий канал, сохранив сам сеанс.
        m.DbB.RequestEndSession(a.SessionId, "local-admin");
        ConfigSyncService.PushOwnSessions(m.SvcB, m.Root.Path);
        var rows = ReadFile(m.Root.Path);
        Assert.Equal(2, rows.Count);
        Assert.NotEmpty(rows.Single(s => s.SessionId == a.SessionId).EndedAt);
        Assert.Equal("local-admin", rows.Single(s => s.SessionId == a.SessionId).EndedBy);
        ConfigSyncService.PullForeignSessions(m.SvcA, m.Root.Path);
        AssertSession(b, m.DbA.GetSessions().Single(s => s.SessionId == b.SessionId));

        // Лёгкий канал создаётся с нуля и не запускает обмен иерархией через маркер ревизии.
        Assert.False(File.Exists(ConfigSyncService.ConfigPathFor(m.Root.Path)));
        Assert.False(File.Exists(Path.Combine(m.Root.Path, "Конфиг", "revision.json")));
        var bytes = File.ReadAllBytes(SessionsPath(m.Root.Path));
        var json = ConfigFileCrypto.TryDecrypt(bytes);
        Assert.NotNull(json);
        Assert.DoesNotContain("domain\\alice", Encoding.UTF8.GetString(bytes));
        Assert.True(DateTime.TryParse(JsonNode.Parse(json!)!["exported_at"]!.GetValue<string>(), out _));
    }

    [Fact]
    public void EndAndClose_ArriveAndRemainStickyAfterAnOlderSnapshot()
    {
        using var m = new TwoMachines();
        var a = Start(m.SvcA, "machine-a", "alice", "1.2.3", "рабочая");
        ConfigSyncService.PushOwnSessions(m.SvcA, m.Root.Path);
        var beforeClosing = File.ReadAllBytes(SessionsPath(m.Root.Path));
        ConfigSyncService.PullForeignSessions(m.SvcB, m.Root.Path);

        m.DbA.RequestEndSession(a.SessionId, "super-admin");
        m.DbA.CloseSession(a.SessionId);
        var closed = m.DbA.FindSession(a.SessionId)!;
        Assert.NotEmpty(closed.EndedAt);
        Assert.NotEmpty(closed.ClosedAt);

        ConfigSyncService.PushOwnSessions(m.SvcA, m.Root.Path);
        ConfigSyncService.PullForeignSessions(m.SvcB, m.Root.Path);
        AssertSession(closed, m.DbB.FindSession(a.SessionId)!);

        FileSystemHelpers.UnprotectForOwnWrite(SessionsPath(m.Root.Path));
        File.WriteAllBytes(SessionsPath(m.Root.Path), beforeClosing);
        ConfigSyncService.PullForeignSessions(m.SvcB, m.Root.Path);
        AssertSession(closed, m.DbB.FindSession(a.SessionId)!);
    }

    [Fact]
    public void Push_PrunesOldOwnAndForeignRowsAndEmptyIds()
    {
        using var m = new TwoMachines();
        var old = DateTime.Now.Subtract(AppSessions.KeepClosedFor).AddDays(-1).ToString("yyyy-MM-dd HH:mm:ss");
        var a = Start(m.SvcA, "machine-a", "alice", "1.2.3", "рабочая");
        m.DbA.StartSession(new AppSession
        {
            SessionId = "old-own", OriginId = a.OriginId, StartedAt = old,
        });
        WritePlainFile(m.Root.Path, new List<ExportedSession>
        {
            new() { SessionId = "old-foreign", OriginId = "foreign", HeartbeatAt = old },
            new() { SessionId = "", OriginId = "foreign", HeartbeatAt = a.HeartbeatAt },
            new() { SessionId = "recent-foreign", OriginId = "foreign", HeartbeatAt = a.HeartbeatAt },
        });

        ConfigSyncService.PushOwnSessions(m.SvcA, m.Root.Path);

        var ids = ReadFile(m.Root.Path).Select(s => s.SessionId).OrderBy(s => s).ToArray();
        Assert.Equal(new[] { a.SessionId, "recent-foreign" }.OrderBy(s => s), ids);
    }

    [Fact]
    public void Pull_AcceptsPlaintextSessions()
    {
        using var m = new TwoMachines();
        WritePlainFile(m.Root.Path, new List<ExportedSession>
        {
            new()
            {
                SessionId = "plain", OriginId = "foreign", MachineName = "machine-a", UserLogin = "alice",
                AppVersion = "1.2.3", Channel = "бета", StartedAt = "2026-12-01 10:00:00",
                HeartbeatAt = "2026-12-01 10:05:00", EndedAt = "2026-12-01 10:06:00",
                EndedBy = "admin", ClosedAt = "2026-12-01 10:07:00",
            },
        });

        ConfigSyncService.PullForeignSessions(m.SvcB, m.Root.Path);

        var row = Assert.Single(m.DbB.GetSessions());
        Assert.Equal(JsonSerializer.Serialize(Assert.Single(ReadFile(m.Root.Path))), JsonSerializer.Serialize(new ExportedSession
        {
            SessionId = row.SessionId, OriginId = row.OriginId, MachineName = row.MachineName,
            UserLogin = row.UserLogin, AppVersion = row.AppVersion, Channel = row.Channel,
            StartedAt = row.StartedAt, HeartbeatAt = row.HeartbeatAt,
            EndedAt = row.EndedAt, EndedBy = row.EndedBy, ClosedAt = row.ClosedAt,
        }));
    }

    [Theory]
    [InlineData("{\"sessions\":[")]
    [InlineData("{\"sessions\":{}}")]
    public void DamagedFile_PullKeepsLocalRowsAndPushRecovers(string damaged)
    {
        using var m = new TwoMachines();
        var a = Start(m.SvcA, "machine-a", "alice", "1.2.3", "рабочая");
        Directory.CreateDirectory(Path.Combine(m.Root.Path, "Конфиг"));
        File.WriteAllText(SessionsPath(m.Root.Path), damaged);

        ConfigSyncService.PullForeignSessions(m.SvcA, m.Root.Path);
        AssertSession(a, Assert.Single(m.DbA.GetSessions()));
        ConfigSyncService.PushOwnSessions(m.SvcA, m.Root.Path);
        Assert.Equal(a.SessionId, Assert.Single(ReadFile(m.Root.Path)).SessionId);
    }

    [Fact]
    public void UnavailableOrMissingRoot_IsBestEffort()
    {
        using var m = new TwoMachines();
        var missing = Path.Combine(m.Root.Path, "missing");
        ConfigSyncService.PushOwnSessions(m.SvcA, "");
        ConfigSyncService.PushOwnSessions(m.SvcA, missing);
        ConfigSyncService.PullForeignSessions(m.SvcA, missing);
        Assert.False(Directory.Exists(missing));
        Assert.Empty(m.DbA.GetSessions());
    }

    private static AppSession Start(AppServices services, string machine, string login, string version, string channel)
    {
        var id = Guid.NewGuid().ToString("N");
        services.Db.StartSession(new AppSession
        {
            SessionId = id, OriginId = services.Db.UsageOriginId(), MachineName = machine,
            UserLogin = login, AppVersion = version, Channel = channel,
        });
        return services.Db.FindSession(id)!;
    }

    private static void AssertSession(AppSession expected, AppSession actual) =>
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));

    private static string SessionsPath(string root) => Path.Combine(root, "Конфиг", "sessions.json");

    private static List<ExportedSession> ReadFile(string root)
    {
        var bytes = File.ReadAllBytes(SessionsPath(root));
        var json = ConfigFileCrypto.TryDecrypt(bytes) ?? Encoding.UTF8.GetString(bytes);
        return JsonNode.Parse(json)!["sessions"]!.Deserialize<List<ExportedSession>>()!;
    }

    private static void WritePlainFile(string root, List<ExportedSession> rows)
    {
        Directory.CreateDirectory(Path.Combine(root, "Конфиг"));
        File.WriteAllText(SessionsPath(root), new JsonObject
        {
            ["sessions"] = JsonSerializer.SerializeToNode(rows),
            ["exported_at"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
        }.ToJsonString());
    }
}
