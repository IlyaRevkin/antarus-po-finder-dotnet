using System.Reflection;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json.Nodes;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Tests.TestHelpers;
using FinderMode = AntarusPoFinder.Core.Loader.PlcConnectionMode;

namespace AntarusPoFinder.Tests;

public class LoaderNativeConnectionTests
{
    private const string AdapterId = "{11111111-1111-1111-1111-111111111111}";
    private static readonly PlcNetworkAdapterInfo[] Adapters =
    [
        new("{22222222-2222-2222-2222-222222222222}", "Рабочая сеть", "192.168.10.2", true),
        new(AdapterId, "Переходник ПЛК", "192.168.10.1", true),
    ];

    // Поля проверены по AppSettings из поставляемого SegneticsLoader.Core.dll 2.8.9.
    [Theory]
    [InlineData(true, PlcConnectionMode.Ethernet)]
    [InlineData(false, PlcConnectionMode.Usb)]
    public void NativeSettings_ReadAndApplyTheActualBooleanMode(bool usb, PlcConnectionMode chosen)
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "settings.json");
        var original = new JsonObject
        {
            ["UseUsbConnection"] = usb, ["UseEthernetDhcp"] = true,
            ["PlcHost"] = "10.1.1.10", ["SelectedNetworkAdapterKey"] = "",
            ["UnknownSetting"] = 42,
        }.ToJsonString();
        File.WriteAllText(path, original);

        Assert.Equal(usb ? PlcConnectionMode.Usb : PlcConnectionMode.Ethernet,
            LoaderConnectionSettings.ReadMode(path));
        var (result, state) = LoaderConnectionSettings.ApplyAndDescribe(chosen, null, null, path);

        Assert.True(result.Applied, result.Message);
        Assert.True(state.Honored);
        var written = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal(chosen == PlcConnectionMode.Usb, (bool?)written["UseUsbConnection"]);
        Assert.True((bool?)written["UseEthernetDhcp"]);
        Assert.Equal(42, (int?)written["UnknownSetting"]);
        Assert.Equal(original, File.ReadAllText(path + ".antarus-backup"));
        Assert.True(Assert.Single(result.SettingsBefore!.ModeFields).Writable);
    }

    [Fact]
    public void AdapterAndHost_AreWrittenToTheFieldsUsedByTheBundledLoader()
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "settings.json");
        // Строковый режим отделяет регрессию переноса адаптера от регрессии булевого режима.
        File.WriteAllText(path, """{"connectionMode":"ethernet","PlcHost":"10.1.1.10","SelectedNetworkAdapterKey":"old-id|10.1.1.1"}""");

        var (result, state) = LoaderConnectionSettings.ApplyAndDescribe(
            PlcConnectionMode.Ethernet, "192.168.10.10", "{11111111-1111-1111-1111-111111111111}", path,
            [new("{11111111-1111-1111-1111-111111111111}", "Ethernet", "192.168.10.1", true)]);

        Assert.True(result.Applied, result.Message);
        Assert.True(state.Honored);
        var written = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("192.168.10.10", (string?)written["PlcHost"]);
        Assert.Equal("{11111111-1111-1111-1111-111111111111}|192.168.10.1", (string?)written["SelectedNetworkAdapterKey"]);
    }

    [Theory]
    [InlineData(FinderMode.Usb, true)]
    [InlineData(FinderMode.Usb, false)]
    [InlineData(FinderMode.Ethernet, true)]
    [InlineData(FinderMode.Ethernet, false)]
    public void BundledLoader_ReadsOurChoiceAndMatchesTheInterfaceAfterDhcp(FinderMode chosen, bool dhcp)
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "settings.json");
        // DLL загружается как данные контракта, без транзитивных зависимостей SSH в тестовом проекте.
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "TestData", "SegneticsLoader.Core.dll"));
        dynamic native = Activator.CreateInstance(assembly.GetType("SegneticsLoader.Core.Settings.SettingsService", true)!, path)!;
        dynamic initial = Activator.CreateInstance(assembly.GetType("SegneticsLoader.Core.Settings.AppSettings", true)!)!;
        initial.UseUsbConnection = chosen != FinderMode.Usb;
        initial.UseEthernetDhcp = dhcp;
        initial.SelectedNetworkAdapterKey = "other-interface|192.168.10.2";
        initial.PlcHost = "10.1.1.10";
        initial.Username = "test";
        initial.Password = "test-password";
        native.Save(initial);
        var (applied, state) = LoaderConnectionSettings.ApplyAndDescribe(
            chosen, "192.168.10.10", AdapterId + "|169.254.1.1", path, Adapters);

        Assert.True(applied.Applied, applied.Message);
        Assert.True(state.Honored);
        dynamic settings = native.Load();
        dynamic request = assembly.GetType("SegneticsLoader.Core.Networking.PlcConnectionRequest", true)!
            .GetMethod("FromSettings")!.Invoke(null, [(object)settings, false])!;
        Assert.Equal(chosen == FinderMode.Usb ? "UsbDhcp"
            : dhcp ? "EthernetDhcp" : "EthernetStatic", (string)request.Mode.ToString());
        Assert.Equal(dhcp, (bool)settings.UseEthernetDhcp);
        if (chosen == FinderMode.Ethernet) Assert.Equal("192.168.10.10", (string)request.Host);
        // Это именно предикат поставляемого Loader, без имитации DHCP и обращения к сети.
        var matches = assembly.GetType("SegneticsLoader.Core.Networking.PlcNetworkAdapterKey", true)!
            .GetMethod("MatchesInterface", [typeof(string), typeof(string)])!;
        Assert.True((bool)matches.Invoke(null, [AdapterId + "|192.168.10.1", (string)request.NetworkAdapterKey])!);
        Assert.False((bool)matches.Invoke(null, [Adapters[0].Id + "|192.168.10.2", (string)request.NetworkAdapterKey])!);
        Assert.False((bool)matches.Invoke(null, [AdapterId + "|192.168.10.1", "Переходник ПЛК"])!);
        var resolved = ResolveEthernetAdapter(assembly, Adapters, (string)request.NetworkAdapterKey);
        Assert.Equal(AdapterId, (string)resolved.GetType().GetProperty("Id")!.GetValue(resolved)!);
        Assert.DoesNotContain("test-password", System.Text.Json.JsonSerializer.Serialize(applied));
    }

    private static object ResolveEthernetAdapter(Assembly assembly, PlcNetworkAdapterInfo[] adapters, string key)
    {
        var adapterType = assembly.GetType("SegneticsLoader.Core.Networking.PlcNetworkAdapter", true)!;
        var values = Array.CreateInstance(adapterType, adapters.Length);
        for (var i = 0; i < adapters.Length; i++)
        {
            var nic = adapters[i];
            values.SetValue(Activator.CreateInstance(adapterType, nic.Id, nic.Name, nic.Name, i + 1,
                IPAddress.Parse(nic.Address), IPAddress.Parse("255.255.255.0"), false, PhysicalAddress.None), i);
        }
        var providerType = assembly.GetType("SegneticsLoader.Core.Networking.IPlcNetworkAdapterProvider", true)!;
        var provider = (NativeAdapterProvider)DispatchProxy.Create(providerType, typeof(NativeAdapterProvider));
        provider.Adapters = values;
        var resolverType = assembly.GetType("SegneticsLoader.Core.Networking.PlcConnectionResolver", true)!;
        // Остальные службы намеренно бросают исключение при вызове: тест не вправе обращаться к сети.
        var bootstrap = DispatchProxy.Create(assembly.GetType("SegneticsLoader.Core.Networking.IPlcNetworkBootstrapService", true)!, typeof(NativeAdapterProvider));
        var usbProfile = DispatchProxy.Create(assembly.GetType("SegneticsLoader.Core.Networking.IUsbVendorNetworkProfileService", true)!, typeof(NativeAdapterProvider));
        var resolver = Activator.CreateInstance(resolverType, bootstrap, provider, usbProfile)!;
        return resolverType.GetMethod("ResolveSelectedEthernetAdapter")!
            .Invoke(resolver, [key])!;
    }

    public class NativeAdapterProvider : DispatchProxy
    {
        public Array Adapters { get; set; } = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == "GetActiveAdapters" ? Adapters : throw new InvalidOperationException("Неожиданный вызов службы сети.");
    }

    [Theory]
    [InlineData("Переходник ПЛК")]
    [InlineData(AdapterId + "|169.254.1.1")]
    [InlineData(AdapterId)]
    public void ActualEthernetResolver_ReproducesTicket17ForNameOrStaleKey(string key)
    {
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "TestData", "SegneticsLoader.Core.dll"));
        var error = Assert.Throws<TargetInvocationException>(() => ResolveEthernetAdapter(assembly, Adapters, key));
        Assert.Equal("Выбранный сетевой адаптер сейчас недоступен.", error.InnerException!.Message);
    }

    [Fact]
    public void AddressSelection_AgreesWithLoaderPreferenceForNonDhcpAddresses()
    {
        Assert.Equal("192.168.10.1", PlcLinkCheck.PreferredAddress([("169.254.1.1", true), ("192.168.10.1", false)]));
        Assert.Equal("192.168.10.2", PlcLinkCheck.PreferredAddress([("192.168.10.2", true)]));
        Assert.Equal("", PlcLinkCheck.PreferredAddress([]));
    }

    [Fact]
    public void MissingIpv4_DoesNotWriteAnUnusableKey()
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "settings.json");
        const string original = """{"UseUsbConnection":false,"SelectedNetworkAdapterKey":"old-id"}""";
        File.WriteAllText(path, original);
        var result = LoaderConnectionSettings.Apply(FinderMode.Ethernet, null, AdapterId, path,
            [Adapters[1] with { Address = "" }]);
        Assert.False(result.Applied);
        Assert.Contains("IPv4", result.Message);
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void FullKey_UsesTheExactCaseExpectedByEthernetResolver()
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "settings.json");
        var nic = Adapters[1] with { Id = "{ABCDEF01-1111-1111-1111-111111111111}" };
        File.WriteAllText(path, new JsonObject
        {
            ["UseUsbConnection"] = false, ["SelectedNetworkAdapterKey"] = nic.LoaderKey.ToLowerInvariant(),
        }.ToJsonString());
        var result = LoaderConnectionSettings.Apply(FinderMode.Ethernet, null, nic.Id, path, [nic]);
        Assert.True(result.Applied, result.Message);
        Assert.Single(result.ChangedKeys);
        Assert.Equal(nic.LoaderKey, (string?)JsonNode.Parse(File.ReadAllText(path))!["SelectedNetworkAdapterKey"]);
    }

    [Theory]
    [InlineData("Переходник ПЛК")]
    [InlineData("переходник плк")]
    [InlineData(AdapterId)]
    [InlineData(AdapterId + "|169.254.1.1")]
    public void LegacyNameOrOldIp_ResolvesToTheCurrentFullKey(string selection)
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "settings.json");
        File.WriteAllText(path, """{"UseUsbConnection":false,"SelectedNetworkAdapterKey":"old-id"}""");
        var result = LoaderConnectionSettings.Apply(FinderMode.Ethernet, null, selection, path, Adapters);
        Assert.True(result.Applied, result.Message);
        Assert.Equal(Adapters[1].LoaderKey, (string?)JsonNode.Parse(File.ReadAllText(path))!["SelectedNetworkAdapterKey"]);
    }

    [Fact]
    public void RenamedInterface_IsFoundById()
    {
        var renamed = new PlcNetworkAdapterInfo(AdapterId, "Новое имя", "10.1.1.2", true);
        Assert.Same(renamed, PlcNetworkAdapterInfo.Find([Adapters[0], renamed], AdapterId + "|192.168.10.1"));
    }

    [Theory]
    [InlineData("missing-id")]
    [InlineData("Одинаковое имя")]
    public void MissingOrAmbiguousAdapter_DoesNotChangeSettingsOrSelectAnotherNetwork(string selection)
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "settings.json");
        const string original = """{"UseUsbConnection":true,"SelectedNetworkAdapterKey":"old-id"}""";
        File.WriteAllText(path, original);
        PlcNetworkAdapterInfo[] adapters = [Adapters[0] with { Name = "Одинаковое имя" }, Adapters[1] with { Name = "Одинаковое имя" }];
        var (result, state) = LoaderConnectionSettings.ApplyAndDescribe(FinderMode.Ethernet, null, selection, path, adapters);
        Assert.False(result.Applied);
        Assert.NotNull(state.Trouble);
        Assert.Equal(original, File.ReadAllText(path));
        Assert.False(File.Exists(path + ".antarus-backup"));
    }

    [Theory]
    [InlineData("\"usb\"")]
    [InlineData("1")]
    [InlineData("null")]
    public void InvalidBooleanMode_IsNeverInventedOrConverted(string value)
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "settings.json");
        var original = "{\"UseUsbConnection\":" + value + "}";
        File.WriteAllText(path, original);
        var (result, state) = LoaderConnectionSettings.ApplyAndDescribe(FinderMode.Usb, null, null, path);
        Assert.False(result.Applied);
        Assert.Equal(FinderMode.Unspecified, state.InLoader);
        Assert.Equal(original, File.ReadAllText(path));
        Assert.DoesNotContain(result.SettingsBefore!.ModeFields, f => f.Writable);
    }

    [Fact]
    public void NativeAndLegacyModeTogether_AreAmbiguous()
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "settings.json");
        const string original = """{"UseUsbConnection":true,"connectionMode":"usb"}""";
        File.WriteAllText(path, original);
        var result = LoaderConnectionSettings.Apply(FinderMode.Ethernet, null, null, path);
        Assert.False(result.Applied);
        Assert.Contains("несколько", result.Message);
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void LegacyLoader_ReceivesTheNameInsteadOfTheSavedId()
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "settings.json");
        File.WriteAllText(path, """{"connectionMode":"ethernet","adapterName":"other"}""");
        var result = LoaderConnectionSettings.Apply(FinderMode.Ethernet, null, AdapterId, path, Adapters);
        Assert.True(result.Applied, result.Message);
        Assert.Equal("Переходник ПЛК", (string?)JsonNode.Parse(File.ReadAllText(path))!["adapterName"]);
    }

    [Fact]
    public void FailedReplacement_KeepsOriginalAndRemovesTemporaryFile()
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "settings.json");
        const string original = """{"UseUsbConnection":true}""";
        File.WriteAllText(path, original);
        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var result = LoaderConnectionSettings.Apply(FinderMode.Ethernet, null, null, path);
        Assert.False(result.Applied);
        Assert.Contains("Не удалось сохранить", result.Message);
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Equal(original, File.ReadAllText(path + ".antarus-backup"));
        Assert.Empty(Directory.GetFiles(root.Path, "*.tmp"));
    }
}
