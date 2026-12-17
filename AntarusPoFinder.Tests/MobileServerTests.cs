using System.Net;
using System.Text.Json;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Infrastructure;
using AntarusPoFinder.Hosting;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class MobileServerTests
{
    [Fact]
    public void MissingSettings_CreateDefaultsAndKeepToken()
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "server", "connections.json");
        var settings = ServerSettings.Load(path);
        Assert.True(File.Exists(path));
        Assert.Equal(9877, settings.Port);
        Assert.Empty(settings.ListenAddress);
        Assert.Empty(settings.DisplayAddress);
        Assert.True(settings.Token.Length >= 32);
        Assert.Equal(settings.Token, ServerSettings.Load(path).Token);
        settings.Port = 9878;
        settings.DisplayAddress = "server.local";
        settings.ListenAddress = "192.0.2.1";
        settings.FirmwareRoot = @"\\server\fw";
        settings.SharedConfig = @"\\server\fw\Конфиг";
        settings.SchematicsRoot = @"\\server\plans";
        settings.Save(path);
        Assert.Equal(JsonSerializer.Serialize(settings), JsonSerializer.Serialize(ServerSettings.Load(path)));
        Assert.NotEqual(settings.Token, ServerSettings.Load(Path.Combine(root.Path, "other.json")).Token);
        Assert.EndsWith(@"Antarus\MobileServer\connections.json", ServerSettings.ResolvePath(" "));
    }

    [Fact]
    public void ExistingSettingsWithoutToken_KeepFieldsAndGenerateOnce()
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "connections.json");
        File.WriteAllText(path, """{"port": 9879}""");
        var settings = ServerSettings.Load(path);
        Assert.Equal(9879, settings.Port);
        Assert.Equal(settings.Token, ServerSettings.Load(path).Token);
        const string snapshot = """{"fw_versions":[]}""";
        File.WriteAllText(path, snapshot);
        Assert.Throws<JsonException>(() => ServerSettings.Load(path));
        Assert.Equal(snapshot, File.ReadAllText(path));
        File.WriteAllText(path, "{");
        Assert.Throws<JsonException>(() => ServerSettings.Load(path));
        Assert.Equal("{", File.ReadAllText(path));
    }

    [Fact]
    public void EmptyAddress_OffersDistinctUsableIPv4Only()
    {
        IPAddress[] candidates = [IPAddress.Loopback, IPAddress.Any, IPAddress.IPv6Loopback,
            IPAddress.Parse("169.254.1.1"), IPAddress.Parse("192.0.2.1"), IPAddress.Parse("192.0.2.1"),
            IPAddress.Parse("192.0.2.2")];
        Assert.Equal(new[] { "192.0.2.1", "192.0.2.2" }, ServerSettings.AddressChoices("", candidates));
        Assert.Equal("192.0.2.1", Assert.Single(ServerSettings.AddressChoices(" ", candidates[..5])));
        Assert.Equal("server.local", Assert.Single(ServerSettings.AddressChoices("server.local", candidates)));
        Assert.Empty(ServerSettings.AddressChoices(null, candidates[..4]));
    }

    [Fact]
    public void Catalog_TracksRootChangeAndLeavesDeletedFirmwareOnDisk()
    {
        using var root = new TempRoot();
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        var ids = MobileSiteTests.SeedTwoVersions(db);
        db.RepointFwVersionDiskPath(ids.Newer, @"Z:\shared\folder");
        using var catalog = new MobileCatalog(Path.Combine(root.Path, "connections.json"));
        MobileCatalog.Snapshot Export() => new(db.ExportHierarchyData(), @"Z:\shared", "1", false, DateTime.UtcNow, 1);
        catalog.Apply(Export(), Path.Combine(root.Path, "first"));
        catalog.Apply(Export(), root.Path);
        using var local = new Database(Path.Combine(root.Path, "catalog.db"));
        var folder = Directory.CreateDirectory(Path.Combine(root.Path, "folder")).FullName;
        Assert.Contains(local.GetFwVersions(), x => x.DiskPath == folder);
        var firmware = Path.Combine(folder, "fw.psl");
        File.WriteAllText(firmware, "test");
        db.TombstoneFwVersion(ids.Newer);
        catalog.Apply(Export(), root.Path);
        Assert.Equal(1, catalog.Count);
        Assert.True(File.Exists(firmware));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Catalog_ImportsRemapsAndServesSnapshot(bool encrypted)
    {
        using var root = new TempRoot();
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        var ids = MobileSiteTests.SeedTwoVersions(db);
        db.RepointFwVersionDiskPath(ids.Newer, @"Z:\folder");
        var json = JsonSerializer.SerializeToNode(db.ExportHierarchyData())!.AsObject();
        json["source_root_path"] = @"Z:\";
        json["exported_at"] = "2026-01-01T10:00:00";
        var file = Path.Combine(root.Path, "po_finder_config.json");
        if (encrypted) File.WriteAllBytes(file, ConfigFileCrypto.Encrypt(json.ToJsonString()));
        else File.WriteAllText(file, json.ToJsonString());
        using var catalog = new MobileCatalog(Path.Combine(root.Path, "connections.json"));
        var snapshot = catalog.Read(encrypted ? root.Path : file)!;
        Assert.Equal(@"Z:\", snapshot.SourceRoot);
        catalog.Apply(snapshot, @"\\server\fw");
        Assert.Equal(2, catalog.Count);
        Assert.Equal("2026-01-01T10:00:00", catalog.Version);
        Assert.Null(catalog.Read(file, onlyChanged: true));
        File.SetLastWriteTimeUtc(file, snapshot.WriteUtc.AddMinutes(1));
        Assert.NotNull(catalog.Read(file, onlyChanged: true));
        using var local = new Database(Path.Combine(root.Path, "catalog.db"));
        Assert.Contains(local.GetFwVersions(), x => x.DiskPath == @"\\server\fw\folder");
        using var server = new MobileAccessServer(0, "test", (p, q) => catalog.Render(p, q, "test"),
            catalog.IoMap, displayAddress: "server.local");
        Assert.Equal($"http://server.local:{server.Port}/test/", server.Url);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        var html = await client.GetStringAsync($"http://127.0.0.1:{server.Port}/test/");
        Assert.Contains("Параметры ПЧ/УПП", html);
        Assert.DoesNotContain("Схемы", html);
    }
}
