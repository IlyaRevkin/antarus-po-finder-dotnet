using System.IO;
using System.Text.Json.Nodes;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Infrastructure;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using static AntarusPoFinder.App.Services.ConfigSyncService;

namespace AntarusPoFinder.Tests;

public class ConfigInboxTests
{
    private static string Inbox(TwoMachines m) => Path.Combine(m.Root.Path, "Конфиг", "Входящее");

    private static JsonObject Read(string path) =>
        JsonNode.Parse(ConfigFileCrypto.TryDecrypt(File.ReadAllBytes(path))!)!.AsObject();

    private static string PostUser(TwoMachines m, string login)
    {
        m.DbA.TouchOrCreateAppUser(login);
        // Windows возвращает ERROR_ACCESS_DENIED при открытии каталога как файла.
        // Так проверяем реальное исключение, не меняя ACL разработчика.
        var path = ConfigPathFor(m.Root.Path);
        Directory.CreateDirectory(path);
        TryPushAppUsers(m.SvcA, m.Root.Path, "отображаемое имя", login);
        Directory.Delete(path);
        Assert.Empty(m.CfgA.Get(RosterPushErrorKey));
        return Assert.Single(Directory.GetFiles(Inbox(m), "*-user.json"));
    }

    [Fact]
    public async Task AdminImportsOnlyLoginRowAndPreservesSharedSections()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        m.DbA.TouchOrCreateAppUser("other");
        var login = @"domain\name:<>*?|" + new string('я', 120);
        var path = PostUser(m, login);
        Assert.True(Path.GetFileName(path).Length < 110);
        Assert.Equal(login, Read(path)["User"]!["ad_login"]!.GetValue<string>());
        Assert.DoesNotContain("other", Read(path).ToJsonString());

        var config = ConfigPathFor(m.Root.Path);
        var original = JsonNode.Parse("""{"equipment_groups":[{"name":"existing"}],"tags":["keep"],"ad_domain":"original"}""")!;
        File.WriteAllBytes(config, ConfigFileCrypto.Encrypt(original.ToJsonString()));
        CheckForUpdate(m.SvcB, out _);
        Assert.True(File.Exists(path));

        m.CfgB.SetRole(AppSessions.AdminRole);
        await CheckForUpdateAsync(m.SvcB);
        Assert.Empty(Directory.GetFiles(Inbox(m)));
        Assert.NotNull(m.DbB.FindAppUserByLogin(login));
        Assert.Null(m.DbB.FindAppUserByLogin("other"));
        var result = Read(config);
        Assert.Equal(login, Assert.Single(result["app_users"]!.AsArray())!["ad_login"]!.GetValue<string>());
        foreach (var key in new[] { "equipment_groups", "tags", "ad_domain" })
            Assert.True(JsonNode.DeepEquals(original[key], result[key]));
    }

    [Fact]
    public void DeniedLock_OnlyOwnSessionsArriveDespiteBrokenAndForeignFiles()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        m.CfgB.SetRole(AppSessions.AdminRole);
        var path = SessionsPathFor(m.Root.Path);
        Directory.CreateDirectory(path + ".lock");
        foreach (var origin in new[] { m.DbA.UsageOriginId(), "foreign" })
            m.DbA.StartSession(new AppSession { SessionId = origin, OriginId = origin, MachineName = "pc", UserLogin = "alice" });
        PushOwnSessions(m.SvcA, m.Root.Path);
        PushOwnSessions(m.SvcA, m.Root.Path);
        Directory.Delete(path + ".lock");
        var letter = Assert.Single(Directory.GetFiles(Inbox(m)));
        Assert.Single(Read(letter)["Sessions"]!.AsArray());
        File.WriteAllText(Path.Combine(Inbox(m), "broken-user.json"), "{");
        File.WriteAllText(Path.Combine(Inbox(m), "foreign.json"), "{}");
        CheckForUpdate(m.SvcB, out _);
        Assert.Equal(m.DbA.UsageOriginId(), Assert.Single(ReadSessionsForTermination(path)).OriginId);
        Assert.Equal(2, Directory.GetFiles(Inbox(m)).Length);
        Assert.False(File.Exists(ConfigPathFor(m.Root.Path)));
    }

    [Fact]
    public void ExtraConfigFieldsRejectEntireLetter_ExpiredLetterIsDeleted()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        m.CfgB.SetRole(AppSessions.AdminRole);
        var path = PostUser(m, "alice");
        var node = Read(path);
        node["tags"] = new JsonArray("bad");
        node["equipment_groups"] = new JsonArray();
        node["ad_domain"] = "bad";
        File.WriteAllBytes(path, ConfigFileCrypto.Encrypt(node.ToJsonString()));
        CheckForUpdate(m.SvcB, out _);
        Assert.Null(m.DbB.FindAppUserByLogin("alice"));
        Assert.False(File.Exists(ConfigPathFor(m.Root.Path)));
        File.SetLastWriteTimeUtc(Assert.Single(Directory.GetFiles(Inbox(m))), DateTime.UtcNow.AddDays(-31));
        CheckForUpdate(m.SvcB, out _);
        Assert.Empty(Directory.GetFiles(Inbox(m)));
    }

    [Fact]
    public void FailedDeliveryRetriedAfterSharedLockReleased()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        m.CfgB.SetRole(AppSessions.AdminRole);
        var path = SessionsPathFor(m.Root.Path);
        Directory.CreateDirectory(path + ".lock");
        m.DbA.StartSession(new AppSession { SessionId = "id", OriginId = m.DbA.UsageOriginId(), UserLogin = "alice" });
        PushOwnSessions(m.SvcA, m.Root.Path);
        CheckForUpdate(m.SvcB, out _);
        Assert.Single(Directory.GetFiles(Inbox(m)));
        Assert.False(File.Exists(path));
        Directory.Delete(path + ".lock");
        CheckForUpdate(m.SvcB, out _);
        Assert.Empty(Directory.GetFiles(Inbox(m)));
        Assert.Equal("id", Assert.Single(ReadSessionsForTermination(path)).SessionId);
    }

    [Fact]
    public void BusyLockDoesNotTriggerFallback()
    {
        using var m = new TwoMachines();
        m.DbA.StartSession(new AppSession { SessionId = "id", OriginId = m.DbA.UsageOriginId(), UserLogin = "alice" });
        var path = SessionsPathFor(m.Root.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (File.Create(path + ".lock"))
        {
            PushOwnSessions(m.SvcA, m.Root.Path);
            Assert.False(Directory.Exists(Inbox(m)));
            Assert.NotEmpty(m.CfgA.Get(SessionsPushErrorKey));
        }
        PushOwnSessions(m.SvcA, m.Root.Path);
        Assert.Empty(m.CfgA.Get(SessionsPushErrorKey));
    }

    [Fact]
    public void MismatchedOriginCannotReplaceSharedSession()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        m.CfgB.SetRole(AppSessions.AdminRole);
        var path = SessionsPathFor(m.Root.Path);
        Directory.CreateDirectory(path + ".lock");
        m.DbA.StartSession(new AppSession { SessionId = "id", OriginId = m.DbA.UsageOriginId(), UserLogin = "alice" });
        PushOwnSessions(m.SvcA, m.Root.Path);
        Directory.Delete(path + ".lock");
        m.DbB.StartSession(new AppSession { SessionId = "id", OriginId = m.DbB.UsageOriginId(), UserLogin = "bob" });
        PushOwnSessions(m.SvcB, m.Root.Path);
        CheckForUpdate(m.SvcB, out _);
        Assert.Equal("bob", Assert.Single(ReadSessionsForTermination(path)).UserLogin);
        Assert.Single(Directory.GetFiles(Inbox(m)));
    }

    [Fact]
    public void ValidExpiredLetterNeverMerged()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        m.CfgB.SetRole(AppSessions.AdminRole);
        File.SetLastWriteTimeUtc(PostUser(m, "expired"), DateTime.UtcNow.AddDays(-31));
        CheckForUpdate(m.SvcB, out _);
        Assert.Empty(Directory.GetFiles(Inbox(m)));
        Assert.Null(m.DbB.FindAppUserByLogin("expired"));
        Assert.False(File.Exists(ConfigPathFor(m.Root.Path)));
    }

    [Fact]
    public void BothDestinationsBlocked_RecordLocalReasons()
    {
        using var m = new TwoMachines();
        Directory.CreateDirectory(ConfigPathFor(m.Root.Path));
        Directory.CreateDirectory(SessionsPathFor(m.Root.Path) + ".lock");
        File.WriteAllText(Inbox(m), "");
        m.DbA.TouchOrCreateAppUser("alice");
        m.DbA.StartSession(new AppSession { SessionId = "id", OriginId = m.DbA.UsageOriginId(), UserLogin = "alice" });
        TryPushAppUsers(m.SvcA, m.Root.Path, "alice", "alice");
        PushOwnSessions(m.SvcA, m.Root.Path);
        Assert.Contains("Входящее", m.CfgA.Get(RosterPushErrorKey));
        Assert.Contains("Входящее", m.CfgA.Get(SessionsPushErrorKey));
    }
}
