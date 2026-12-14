using System.Text;
using System.Text.Json.Nodes;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Infrastructure;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Core.Services.RemoteAssist;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public sealed class RustDeskConfigTests : IDisposable
{
    private const string Rendezvous = "assist.example.test:21116";
    private const string Relay = "relay.example.test:21117";
    private const string Key = "dummy-rustdesk-key=";
    private readonly TempRoot _root = new();
    private readonly string? _previousConfigFolder = RustDeskService.ConfigFolderOverride;
    private string LocalConfigPath => Path.Combine(RustDeskService.ConfigFolderOverride!, "RustDesk2.toml");

    public RustDeskConfigTests()
    {
        RustDeskService.ConfigFolderOverride = Path.Combine(_root.Path, "rustdesk-config");
    }

    public void Dispose()
    {
        RustDeskService.ConfigFolderOverride = _previousConfigFolder;
        _root.Dispose();
    }

    private static void Configure(ConfigService config, string rendezvous = Rendezvous,
        string relay = Relay, string key = Key)
    {
        config.SetRustDeskRendezvousServer(rendezvous);
        config.SetRustDeskRelayServer(relay);
        config.SetRustDeskKey(key);
    }

    [Fact]
    public void MatchingClientConfig_IsReadOnlyAndRejectsMissingDifferentOrAmbiguousValues()
    {
        Assert.False(RustDeskService.ConfigMatches(Rendezvous, Relay, Key));
        RustDeskService.ApplyConfig(Rendezvous, Relay, Key);
        var original = File.ReadAllText(LocalConfigPath);
        Assert.True(RustDeskService.ConfigMatches(Rendezvous, Relay, Key));
        Assert.False(RustDeskService.ConfigMatches(Rendezvous, Relay, "different-key"));
        Assert.Equal(original, File.ReadAllText(LocalConfigPath));
        File.AppendAllText(LocalConfigPath, "key = 'another-key'\n");
        Assert.False(RustDeskService.ConfigMatches(Rendezvous, Relay, Key));
    }

    [Fact]
    public void EmptyFinderSettingsUseExistingClientButPartialAndMismatchedDoNotOverwrite()
    {
        Assert.Equal(RustDeskService.ClientSettingsState.UseExisting, RustDeskService.CheckClientSettings("", "", ""));
        Assert.Equal(RustDeskService.ClientSettingsState.Incomplete, RustDeskService.CheckClientSettings(Rendezvous, "", ""));
        Assert.False(File.Exists(LocalConfigPath));
        RustDeskService.ApplyConfig(Rendezvous, Relay, Key);
        var original = File.ReadAllText(LocalConfigPath);
        Assert.Equal(RustDeskService.ClientSettingsState.Match, RustDeskService.CheckClientSettings(Rendezvous, Relay, Key));
        Assert.Equal(RustDeskService.ClientSettingsState.Mismatch, RustDeskService.CheckClientSettings(Rendezvous, Relay, "different"));
        Assert.Equal(original, File.ReadAllText(LocalConfigPath));
    }

    [Fact]
    public void OpeningGrant_RejectsSandboxAndExistingGrantBeforeTouchingRustDesk()
    {
        Assert.Throws<InvalidOperationException>(() => TicketRemoteAccessController.EnsureCanOpen(true, false));
        Assert.Throws<InvalidOperationException>(() => TicketRemoteAccessController.EnsureCanOpen(false, true));
        TicketRemoteAccessController.EnsureCanOpen(false, false);
        Assert.False(File.Exists(LocalConfigPath));
    }

    [Fact]
    public void Settings_RoundTripThroughSharedConfig_KeepKeyEncrypted()
    {
        using var machines = new TwoMachines();
        machines.SetSharedRoot();
        Configure(machines.CfgA);
        Assert.True(machines.CfgA.HasRustDeskSettings());

        var stored = machines.DbA.GetSetting("rustdesk_key");
        Assert.StartsWith("enc:", stored);
        var encrypted = Convert.FromBase64String(stored[4..]);
        Assert.Equal("APOFCFG2", Encoding.ASCII.GetString(encrypted, 0, 8));
        Assert.Equal(Key, ConfigFileCrypto.TryDecrypt(encrypted));
        Assert.DoesNotContain(Key, stored);

        ConfigSyncService.Export(machines.SvcA, machines.Root.Path, "profileA");
        var json = ConfigFileCrypto.TryDecrypt(
            File.ReadAllBytes(ConfigSyncService.ConfigPathFor(machines.Root.Path)));
        Assert.NotNull(json);
        Assert.DoesNotContain(Key, json);
        var payload = JsonNode.Parse(json)!.AsObject();
        Assert.Equal(Rendezvous, (string?)payload["rustdesk_rendezvous_server"]);
        Assert.Equal(Relay, (string?)payload["rustdesk_relay_server"]);
        Assert.Equal(stored, (string?)payload["rustdesk_key"]);

        var update = ConfigSyncService.CheckForUpdate(machines.SvcB, out var error);
        Assert.Null(error);
        Assert.NotNull(update);
        ConfigSyncService.Apply(machines.SvcB, update.ConfigPath, machines.Root.Path);

        var reloaded = new ConfigService(machines.DbB);
        Assert.Equal(Rendezvous, reloaded.RustDeskRendezvousServer());
        Assert.Equal(Relay, reloaded.RustDeskRelayServer());
        Assert.Equal(Key, reloaded.RustDeskKey());
        Assert.Equal(stored, machines.DbB.GetSetting("rustdesk_key"));
        Assert.True(reloaded.HasRustDeskSettings());

        reloaded.ApplyRustDeskConfigToThisMachine();
        Assert.Equal(RustDeskService.BuildConfigToml(Rendezvous, Relay, Key), File.ReadAllText(LocalConfigPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptySettings_AreNotPresent_AndApplyDoesNothing(bool existingLocalConfig)
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);
        var config = new ConfigService(db);
        if (existingLocalConfig)
        {
            Directory.CreateDirectory(RustDeskService.ConfigFolderOverride!);
            File.WriteAllText(LocalConfigPath, "existing local config");
        }

        Assert.Equal("", config.RustDeskRendezvousServer());
        Assert.Equal("", config.RustDeskRelayServer());
        Assert.Equal("", config.RustDeskKey());
        Assert.False(config.HasRustDeskSettings());
        config.ApplyRustDeskConfigToThisMachine();

        if (existingLocalConfig)
            Assert.Equal("existing local config", File.ReadAllText(LocalConfigPath));
        else
            Assert.False(Directory.Exists(RustDeskService.ConfigFolderOverride));
        Assert.DoesNotContain(db.GetAllSettings().Keys, name => name.StartsWith("rustdesk_", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("", Relay, Key)]
    [InlineData(Rendezvous, "", Key)]
    [InlineData(Rendezvous, Relay, "")]
    [InlineData("  ", Relay, Key)]
    [InlineData(Rendezvous, "  ", Key)]
    [InlineData(Rendezvous, Relay, "  ")]
    public void IncompleteSettings_AreNotPresent_AndApplyDoesNothing(string rendezvous, string relay, string key)
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);
        var config = new ConfigService(db);
        Configure(config, rendezvous, relay, key);

        Assert.False(config.HasRustDeskSettings());
        config.ApplyRustDeskConfigToThisMachine();
        Assert.False(Directory.Exists(RustDeskService.ConfigFolderOverride));
    }

    [Theory]
    [InlineData("enc:invalid-base64")]
    [InlineData("enc:AQID")]
    [InlineData("unmarked-dummy-key")]
    public void InvalidStoredKey_IsNotPresent_AndApplyDoesNothing(string stored)
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);
        var config = new ConfigService(db);
        Configure(config);
        db.SetSetting("rustdesk_key", stored);

        Assert.Equal("", config.RustDeskKey());
        Assert.False(config.HasRustDeskSettings());
        config.ApplyRustDeskConfigToThisMachine();
        Assert.False(Directory.Exists(RustDeskService.ConfigFolderOverride));
    }

    [Fact]
    public void ClearingKey_StoresEmptyValue_AndDisablesApply()
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);
        var config = new ConfigService(db);
        Configure(config);

        config.SetRustDeskKey("");

        Assert.Equal("", db.GetSetting("rustdesk_key"));
        Assert.Equal("", config.RustDeskKey());
        Assert.False(config.HasRustDeskSettings());
        config.ApplyRustDeskConfigToThisMachine();
        Assert.False(Directory.Exists(RustDeskService.ConfigFolderOverride));
    }

    [Fact]
    public void RemoteTarget_RoundTrip_KeepsIdPlainAndPasswordEncrypted()
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);
        var config = new ConfigService(db);
        Assert.Equal("", config.RustDeskTargetId());
        Assert.Equal("", config.RustDeskTargetPassword());
        Assert.False(config.HasRemoteTarget());

        config.SetRustDeskTargetId(" 123456789 ");
        config.SetRustDeskTargetPassword(" synthetic-target-password! ");

        Assert.Equal("123456789", db.GetSetting("rustdesk_target_id"));
        var stored = db.GetSetting("rustdesk_target_password");
        Assert.StartsWith("enc:", stored);
        var encrypted = Convert.FromBase64String(stored[4..]);
        Assert.Equal("APOFCFG2", Encoding.ASCII.GetString(encrypted, 0, 8));
        Assert.Equal("synthetic-target-password!", ConfigFileCrypto.TryDecrypt(encrypted));
        Assert.DoesNotContain("synthetic-target-password!", stored);

        var reloaded = new ConfigService(db);
        Assert.Equal("123456789", reloaded.RustDeskTargetId());
        Assert.Equal("synthetic-target-password!", reloaded.RustDeskTargetPassword());
        Assert.True(reloaded.HasRemoteTarget());

        reloaded.SetRustDeskTargetPassword("");
        Assert.Equal("", db.GetSetting("rustdesk_target_password"));
        Assert.Equal("", reloaded.RustDeskTargetPassword());
        Assert.True(reloaded.HasRemoteTarget());

        reloaded.SetRustDeskTargetId("  ");
        Assert.Equal("", db.GetSetting("rustdesk_target_id"));
        Assert.False(reloaded.HasRemoteTarget());
    }

    [Theory]
    [InlineData("enc:invalid-base64")]
    [InlineData("enc:AQID")]
    [InlineData("unmarked-synthetic-password")]
    public void RemoteTarget_InvalidStoredPassword_ReturnsEmpty(string stored)
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);
        var config = new ConfigService(db);
        db.SetSetting("rustdesk_target_password", stored);

        Assert.Equal("", config.RustDeskTargetPassword());
    }

    [Fact]
    public void ApplyRemoteAccessConfig_StoresSettingsAndTarget_AndAppliesLocalConfig()
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);
        var config = new ConfigService(db);
        var parsed = RemoteAccessConfigFile.Parse($"server={Rendezvous}\nrelay={Relay}\nkey={Key}\n" +
                                                "target_id=123456789\npassword=synthetic-target-password");
        Assert.True(parsed.Ok, parsed.Error);

        config.ApplyRemoteAccessConfig(parsed);

        Assert.Equal(Rendezvous, config.RustDeskRendezvousServer());
        Assert.Equal(Relay, config.RustDeskRelayServer());
        Assert.Equal(Key, config.RustDeskKey());
        Assert.Equal("123456789", config.RustDeskTargetId());
        Assert.Equal("synthetic-target-password", config.RustDeskTargetPassword());
        Assert.True(config.HasRemoteTarget());
        Assert.True(config.HasRustDeskSettings());
        Assert.StartsWith("enc:", db.GetSetting("rustdesk_key"));
        Assert.StartsWith("enc:", db.GetSetting("rustdesk_target_password"));
        Assert.Equal(RustDeskService.BuildConfigToml(Rendezvous, Relay, Key), File.ReadAllText(LocalConfigPath));
    }

    [Theory]
    [InlineData("", "next-relay.example.test", "next-key")]
    [InlineData("next.example.test", "", "next-key")]
    [InlineData("next.example.test", "next-relay.example.test", "")]
    [InlineData("  ", "next-relay.example.test", "next-key")]
    public void ApplyRemoteAccessConfig_PartialServers_PreservesExistingSettingsButSavesTarget(
        string rendezvous, string relay, string key)
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);
        var config = new ConfigService(db);
        Configure(config);
        var storedKey = db.GetSetting("rustdesk_key");
        Directory.CreateDirectory(RustDeskService.ConfigFolderOverride!);
        File.WriteAllText(LocalConfigPath, "existing local config");

        config.ApplyRemoteAccessConfig(new(rendezvous, relay, key, "123456789", "synthetic-password", null));

        Assert.Equal(Rendezvous, config.RustDeskRendezvousServer());
        Assert.Equal(Relay, config.RustDeskRelayServer());
        Assert.Equal(storedKey, db.GetSetting("rustdesk_key"));
        Assert.Equal("existing local config", File.ReadAllText(LocalConfigPath));
        Assert.Equal("123456789", config.RustDeskTargetId());
        Assert.Equal("synthetic-password", config.RustDeskTargetPassword());
    }

    [Fact]
    public void ApplyRemoteAccessConfig_TargetOnly_ClearsPreviousPasswordForManualEntry()
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);
        var config = new ConfigService(db);
        config.SetRustDeskTargetId("987654321");
        config.SetRustDeskTargetPassword("previous-synthetic-password");

        config.ApplyRemoteAccessConfig(RemoteAccessConfigFile.Parse("id=123456789"));

        Assert.Equal("123456789", config.RustDeskTargetId());
        Assert.Equal("", config.RustDeskTargetPassword());
        Assert.Equal("", db.GetSetting("rustdesk_target_password"));
        Assert.True(config.HasRemoteTarget());
        Assert.False(config.HasRustDeskSettings());
        Assert.False(Directory.Exists(RustDeskService.ConfigFolderOverride));
    }

    [Fact]
    public void ApplyRemoteAccessConfig_AbsentTarget_PreservesExistingTarget()
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);
        var config = new ConfigService(db);
        config.SetRustDeskTargetId("123456789");
        config.SetRustDeskTargetPassword("previous-synthetic-password");

        config.ApplyRemoteAccessConfig(new(Rendezvous, Relay, Key, "", "", null));

        Assert.Equal("123456789", config.RustDeskTargetId());
        Assert.Equal("previous-synthetic-password", config.RustDeskTargetPassword());
        Assert.Equal(RustDeskService.BuildConfigToml(Rendezvous, Relay, Key), File.ReadAllText(LocalConfigPath));

        config.ApplyRemoteAccessConfig(new("", "", "", "", "next-synthetic-password", null));
        Assert.Equal("123456789", config.RustDeskTargetId());
        Assert.Equal("next-synthetic-password", config.RustDeskTargetPassword());
    }

    [Fact]
    public void ApplyRemoteAccessConfig_FailedParse_DoesNotChangeSettingsOrLocalConfig()
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);
        var config = new ConfigService(db);
        Configure(config);
        config.SetRustDeskTargetId("123456789");
        config.SetRustDeskTargetPassword("synthetic-password");
        var before = db.GetAllSettings();

        config.ApplyRemoteAccessConfig(new("next.example.test", "next-relay.example.test", "next-key",
            "987654321", "next-password", "Ошибка разбора."));

        Assert.Equal(before.OrderBy(p => p.Key), db.GetAllSettings().OrderBy(p => p.Key));
        Assert.False(Directory.Exists(RustDeskService.ConfigFolderOverride));
    }
}
