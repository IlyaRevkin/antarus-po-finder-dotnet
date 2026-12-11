using System.Reflection;
using System.Text.Json.Nodes;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Infrastructure;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class LoaderEthernetProfileTests
{
    private static EthernetConnectionProfile StaticProfile() => new()
    {
        Name = "Шкаф 1", AddressMode = EthernetAddressMode.Static,
        IpAddress = "192.168.10.10", SubnetMask = "255.255.255.0", Gateway = "192.168.10.1",
    };

    [Fact]
    public void Profiles_CreateUpdateAndLastUsed_PersistAfterReopeningDatabase()
    {
        using var file = new TempDb();
        var first = StaticProfile();
        var second = new EthernetConnectionProfile { Name = "DHCP" };
        using (var db = new Database(file.Path))
        {
            var cfg = new ConfigService(db);
            Assert.Empty(cfg.LoaderEthernetProfiles());
            Assert.Null(cfg.LastLoaderEthernetProfile());
            cfg.UseLoaderEthernetProfile(first);
            cfg.SaveLoaderEthernetProfile(second);
            Assert.Equal(first.Id, cfg.LastLoaderEthernetProfile()!.Id);
            cfg.SaveLoaderEthernetProfile(first with { Name = "Новое имя" });
            cfg.UseLoaderEthernetProfile(second);
        }
        using var reopened = new Database(file.Path);
        var reloaded = new ConfigService(reopened);
        Assert.Equal(2, reloaded.LoaderEthernetProfiles().Count);
        Assert.Equal("Новое имя", reloaded.LoaderEthernetProfiles().Single(p => p.Id == first.Id).Name);
        Assert.Equal(second, reloaded.LastLoaderEthernetProfile());
        Assert.Empty(reloaded.LoaderPlcIp());
        // Устаревший указатель из старого конфига не мешает выбрать существующий профиль.
        reloaded.Set(ConfigService.LastEthernetProfileKey, "missing");
        Assert.NotNull(reloaded.LastLoaderEthernetProfile());
    }

    [Theory]
    [InlineData("usb", LoaderOperation.Deploy)]
    [InlineData("", LoaderOperation.Deploy)]
    [InlineData("ethernet", LoaderOperation.Build)]
    public void UsbUnspecifiedAndBuild_DoNotAskOrChangeSettings(string mode, LoaderOperation operation)
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        cfg.UseLoaderEthernetProfile(StaticProfile());
        cfg.SetLoaderConnectionMode(mode);
        var before = db.GetAllSettings();
        Assert.True(EthernetProfileSelection.BeforeStart(cfg, operation,
            _ => throw new InvalidOperationException("Не должны спрашивать"), out var profile));
        Assert.Null(profile);
        Assert.Equal(before.OrderBy(x => x.Key), db.GetAllSettings().OrderBy(x => x.Key));
    }

    [Fact]
    public void EthernetWithoutProfiles_AsksAndCreatesFirst_ThenOffersLastUsed()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        cfg.SetLoaderConnectionMode("ethernet");
        var first = StaticProfile();
        var calls = 0;
        Assert.True(EthernetProfileSelection.BeforeStart(cfg, LoaderOperation.Deploy, last =>
        {
            calls++;
            Assert.Null(last);
            return first;
        }, out var selected));
        Assert.Equal(first, selected);
        Assert.Equal(first, Assert.Single(cfg.LoaderEthernetProfiles()));
        Assert.Equal(first.IpAddress, cfg.LoaderPlcIp());
        var second = new EthernetConnectionProfile { Name = "DHCP" };
        cfg.SaveLoaderEthernetProfile(second);
        Assert.True(EthernetProfileSelection.BeforeStart(cfg, LoaderOperation.Deploy, last =>
        {
            calls++;
            Assert.Equal(first, last);
            return second;
        }, out _));
        Assert.Equal(second, cfg.LastLoaderEthernetProfile());
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cancel_DoesNotSaveProfileOrChangeLastUsed(bool existing)
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        cfg.SetLoaderConnectionMode("ethernet");
        if (existing) cfg.UseLoaderEthernetProfile(StaticProfile());
        var before = db.GetAllSettings();
        Assert.False(EthernetProfileSelection.BeforeStart(cfg, LoaderOperation.Deploy, _ => null, out var selected));
        Assert.Null(selected);
        Assert.Equal(before.OrderBy(x => x.Key), db.GetAllSettings().OrderBy(x => x.Key));
    }

    [Theory]
    [InlineData("192.168.10.10", "255.255.255.0", "", true)]
    [InlineData("192.168.10.10", "255.255.255.0", "192.168.10.1", true)]
    [InlineData("192.168.10.10", "255.255.255.0", "192.168.11.1", false)]
    [InlineData("192.168.10.10", "255.255.255.0", "192.168.10.10", false)]
    [InlineData("192.168.10.10", "255.0.255.0", "", false)]
    [InlineData("192.168.10.10", "0.0.0.0", "", false)]
    [InlineData("192.168.10.10", "255.255.255.255", "", false)]
    [InlineData("192.168.10.0", "255.255.255.0", "", false)]
    [InlineData("192.168.10.255", "255.255.255.0", "", false)]
    [InlineData("192.168.10.10", "255.255.255.0", "192.168.10.255", false)]
    [InlineData("300.168.10.1", "255.255.255.0", "", false)]
    [InlineData("127.0.0.1", "255.255.255.0", "", false)]
    [InlineData("224.0.0.1", "255.255.255.0", "", false)]
    [InlineData("0.0.0.0", "255.255.255.0", "", false)]
    [InlineData("192.168.1", "255.255.255.0", "", false)]
    [InlineData("3232238090", "255.255.255.0", "", false)]
    [InlineData("192.168.010.10", "255.255.255.0", "", false)]
    [InlineData("::1", "255.255.255.0", "", false)]
    [InlineData("plc.local", "255.255.255.0", "", false)]
    public void StaticProfile_ValidatesIpv4MaskAndGateway(string ip, string mask, string gateway, bool valid)
    {
        var profile = StaticProfile() with { IpAddress = ip, SubnetMask = mask, Gateway = gateway };
        Assert.Equal(valid, profile.ValidationError() is null);
    }

    [Fact]
    public void Dhcp_ClearsStaticFields_AndInvalidProfilesAreNotSaved()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        var profile = cfg.SaveLoaderEthernetProfile(StaticProfile() with { AddressMode = EthernetAddressMode.Dhcp });
        Assert.Empty(profile.IpAddress);
        Assert.Empty(profile.SubnetMask);
        Assert.Empty(profile.Gateway);
        Assert.Throws<ArgumentException>(() => cfg.SaveLoaderEthernetProfile(StaticProfile() with { IpAddress = "invalid" }));
        Assert.Throws<ArgumentException>(() => cfg.SaveLoaderEthernetProfile(new() { Name = " " }));
        Assert.Throws<ArgumentException>(() => cfg.SaveLoaderEthernetProfile(new() { Name = "test", AddressMode = (EthernetAddressMode)42 }));
        Assert.Single(cfg.LoaderEthernetProfiles());
    }

    [Fact]
    public void CorruptedProfile_DoesNotHideOtherProfiles()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        cfg.SaveLoaderEthernetProfile(StaticProfile());
        cfg.Set(ConfigService.EthernetProfileKeyPrefix + "broken", "{invalid");
        Assert.Single(cfg.LoaderEthernetProfiles());
    }

    [Fact]
    public void ProfileSync_UpsertsIndependentProfiles_PreservesLocalLastUsedAndAdapter()
    {
        using var machines = new TwoMachines();
        machines.SetSharedRoot();
        var a = machines.SvcA.Cfg;
        var b = machines.SvcB.Cfg;
        var shared = StaticProfile();
        var local = new EthernetConnectionProfile { Name = "Локальная сеть" };
        a.UseLoaderEthernetProfile(shared);
        a.SetLoaderEthernetProfileAdapter(shared.Id, "adapter-on-A");
        b.UseLoaderEthernetProfile(local);
        b.SetLoaderNetworkAdapter("local-adapter");
        ConfigSyncService.Export(machines.SvcA, machines.Root.Path, "A");
        ConfigSyncService.Apply(machines.SvcB, ConfigSyncService.ConfigPathFor(machines.Root.Path), machines.Root.Path);
        Assert.Equal(2, b.LoaderEthernetProfiles().Count);
        Assert.Equal(local.Id, b.LastLoaderEthernetProfile()!.Id);
        Assert.Equal("local-adapter", b.LoaderNetworkAdapter());
        Assert.False(machines.DbB.HasSetting(ConfigService.EthernetProfileAdapterKeyPrefix + shared.Id));
        a.SaveLoaderEthernetProfile(shared with { Name = "Новое имя сети" });
        ConfigSyncService.Export(machines.SvcA, machines.Root.Path, "A");
        ConfigSyncService.Apply(machines.SvcB, ConfigSyncService.ConfigPathFor(machines.Root.Path), machines.Root.Path);
        Assert.Equal(2, b.LoaderEthernetProfiles().Count);
        Assert.Equal("Новое имя сети", b.LoaderEthernetProfiles().Single(p => p.Id == shared.Id).Name);
        var text = Assert.IsType<string>(ConfigFileCrypto.TryDecrypt(
            File.ReadAllBytes(ConfigSyncService.ConfigPathFor(machines.Root.Path))));
        var exported = JsonNode.Parse(text)!;
        Assert.Null(exported[ConfigService.LastEthernetProfileKey]);
        Assert.Null(exported[ConfigService.EthernetProfileAdapterKeyPrefix + shared.Id]);
    }

    [Fact]
    public void SelectingProfiles_RestoresTheirLocalAdapters_AndAllowsExplicitLoaderDefault()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        var first = StaticProfile();
        var second = new EthernetConnectionProfile { Name = "DHCP" };
        cfg.SetLoaderEthernetProfileAdapter(first.Id, "adapter-A");
        cfg.SetLoaderEthernetProfileAdapter(second.Id, "adapter-B");
        cfg.UseLoaderEthernetProfile(first);
        Assert.Equal("adapter-A", cfg.LoaderNetworkAdapter());
        cfg.UseLoaderEthernetProfile(second);
        Assert.Equal("adapter-B", cfg.LoaderNetworkAdapter());
        cfg.UseLoaderEthernetProfile(first);
        Assert.Equal("adapter-A", cfg.LoaderNetworkAdapter());
        cfg.SetLoaderEthernetProfileAdapter(second.Id, "");
        cfg.UseLoaderEthernetProfile(second);
        Assert.Empty(cfg.LoaderNetworkAdapter());
    }

    [Fact]
    public void ReusingProfileWithoutEdits_DoesNotMarkItsDefinitionAsEditedAgain()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        var profile = cfg.SaveLoaderEthernetProfile(StaticProfile());
        var key = ConfigService.EthernetProfileKeyPrefix + profile.Id;
        db.MarkSettingsEditedLocally([key], new DateTime(2020, 1, 1));
        cfg.UseLoaderEthernetProfile(profile);
        Assert.Equal("2020-01-01T00:00:00", db.LocalSettingEdits()[key]);
    }

    [Theory]
    [InlineData(EthernetAddressMode.Dhcp)]
    [InlineData(EthernetAddressMode.Static)]
    public void Profile_IsConsumedByBundledLoader_AndRepeatedApplyIsIdempotent(EthernetAddressMode mode)
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "settings.json");
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "TestData", "SegneticsLoader.Core.dll"));
        dynamic native = Activator.CreateInstance(assembly.GetType("SegneticsLoader.Core.Settings.SettingsService", true)!, path)!;
        dynamic initial = Activator.CreateInstance(assembly.GetType("SegneticsLoader.Core.Settings.AppSettings", true)!)!;
        initial.UseUsbConnection = true;
        initial.UseEthernetDhcp = mode != EthernetAddressMode.Dhcp;
        initial.PlcHost = "10.1.1.10";
        native.Save(initial);
        var profile = StaticProfile() with { AddressMode = mode };
        var adapter = new PlcNetworkAdapterInfo("id", "Ethernet", "192.168.10.2", true);
        for (var i = 0; i < 2; i++)
        {
            var (apply, state) = LoaderConnectionSettings.ApplyAndDescribe(PlcConnectionMode.Ethernet,
                "stale-host", adapter.Id, path, [adapter], profile);
            Assert.True(apply.Applied, apply.Message);
            Assert.True(state.Honored, state.Trouble);
            if (i == 1) Assert.Empty(apply.ChangedKeys);
            dynamic settings = native.Load();
            dynamic request = assembly.GetType("SegneticsLoader.Core.Networking.PlcConnectionRequest", true)!
                .GetMethod("FromSettings")!.Invoke(null, [(object)settings, false])!;
            Assert.Equal(mode == EthernetAddressMode.Dhcp ? "EthernetDhcp" : "EthernetStatic", (string)request.Mode.ToString());
            Assert.Equal(adapter.LoaderKey, (string)request.NetworkAdapterKey);
            Assert.Equal(mode == EthernetAddressMode.Dhcp ? "10.1.1.10" : profile.IpAddress, (string)settings.PlcHost);
        }
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Null(json["SubnetMask"]);
        Assert.Null(json["Gateway"]);
    }

    [Fact]
    public void Usb_DoesNotApplyEvenAnInvalidEthernetProfile()
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "settings.json");
        File.WriteAllText(path, """{"UseUsbConnection":false,"UseEthernetDhcp":false,"PlcHost":"10.1.1.10"}""");
        var (apply, state) = LoaderConnectionSettings.ApplyAndDescribe(PlcConnectionMode.Usb, "other", null, path,
            ethernetProfile: StaticProfile() with { IpAddress = "bad" });
        Assert.True(apply.Applied);
        Assert.True(state.Honored);
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.False((bool)json["UseEthernetDhcp"]!);
        Assert.Equal("10.1.1.10", (string)json["PlcHost"]!);
    }

    [Theory]
    [InlineData("{\"UseUsbConnection\":true}")]
    [InlineData("{\"UseUsbConnection\":true,\"UseEthernetDhcp\":\"true\"}")]
    [InlineData("{\"UseUsbConnection\":true,\"UseEthernetDhcp\":true}")]
    public void UnsupportedProfileSchema_DoesNotPartiallyWriteModeOrOtherFields(string original)
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "settings.json");
        File.WriteAllText(path, original);
        var (apply, state) = LoaderConnectionSettings.ApplyAndDescribe(PlcConnectionMode.Ethernet, null, null, path,
            ethernetProfile: StaticProfile());
        Assert.False(apply.Applied);
        Assert.False(state.Honored);
        Assert.NotNull(state.Trouble);
        Assert.Equal(original, File.ReadAllText(path));
        Assert.False(File.Exists(path + ".antarus-backup"));
    }
}
