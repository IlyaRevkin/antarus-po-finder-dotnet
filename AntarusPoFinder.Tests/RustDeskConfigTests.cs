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
}
