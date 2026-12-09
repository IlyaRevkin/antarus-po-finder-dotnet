using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class LoaderConnectionTransferTests
{
    public static IEnumerable<object[]> ModeNames()
    {
        // И новые имена, и прежние договорённости должны работать в обе стороны.
        string[] names = ["connectionMode", "connection_mode", "mode", "plcConnectionMode", "connectionType",
            "connection", "connectionKind", "connectionMethod", "connect", "connectionName", "linkMode", "link",
            "transport", "plcConnection", "plcLink", "interfaceMode", "connectMode", "connectType",
            "plcConnectionType", "plcConnectionKind", "plcConnectionMethod", "controllerConnectionMode",
            "controllerConnectionType", "networkConnectionMode", "networkConnectionType", "selectedConnectionMode",
            "selectedConnectionType", "transportMode", "transportType", "communicationMode", "communicationType",
            "interfaceType", "linkType", "linkKind", "PLC_CONNECTION_TYPE", "Connection-Type", "Communication Mode"];
        foreach (var name in names)
        {
            yield return [name, "UsbRndis", PlcConnectionMode.Ethernet];
            yield return [name, "Ethernet_DHCP", PlcConnectionMode.Usb];
        }
    }

    [Theory]
    [MemberData(nameof(ModeNames))]
    public void ModeNames_AreReadAndWrittenWithTheSameRules(string key, string initial, PlcConnectionMode chosen)
    {
        using var root = new TempRoot();
        var path = Write(root, new JsonObject { [key] = initial }.ToJsonString());
        Assert.NotEqual(chosen, LoaderConnectionSettings.ReadMode(path));

        var (result, state) = LoaderConnectionSettings.ApplyAndDescribe(chosen, null, null, path);

        Assert.True(result.Applied);
        Assert.True(state.Honored);
        Assert.Null(state.Trouble);
        Assert.Equal(chosen, LoaderConnectionSettings.ReadMode(path));
        Assert.Equal(LoaderConnectionSettings.ModeToConfig(chosen), (string?)JsonNode.Parse(File.ReadAllText(path))![key]);
        var before = Assert.Single(result.SettingsBefore!.ModeFields);
        Assert.Equal(key, before.Name);
        Assert.Equal(initial, before.Value);
        Assert.True(before.Writable);
        Assert.Equal(LoaderConnectionSettings.ModeToConfig(chosen), Assert.Single(result.SettingsAfter!.ModeFields).Value);
    }

    [Theory]
    [InlineData("connection", "type")]
    [InlineData("plc_connection", "kind")]
    [InlineData("controllerConnection", "method")]
    [InlineData("networkConnection", "mode")]
    [InlineData("transport", "type")]
    [InlineData("communication", "type")]
    public void GenericFieldNames_RequireAConnectionSection(string section, string key)
    {
        using var root = new TempRoot();
        var path = Write(root, new JsonObject { [section] = new JsonObject { [key] = "rndis" } }.ToJsonString());

        var (result, state) = LoaderConnectionSettings.ApplyAndDescribe(PlcConnectionMode.Ethernet, null, null, path);

        Assert.True(result.Applied);
        Assert.True(state.Honored);
        Assert.Equal("ethernet", (string?)JsonNode.Parse(File.ReadAllText(path))![section]![key]);
    }

    [Theory]
    [InlineData("{\"networkAdapter\":\"Ethernet\"}")]
    [InlineData("{\"connectionTimeout\":\"usb\"}")]
    [InlineData("{\"connectionPassword\":\"usb\"}")]
    [InlineData("{\"ui\":{\"mode\":\"usb\",\"type\":\"ethernet\"}}")]
    [InlineData("{\"credentials\":{\"connectionMode\":\"usb\"}}")]
    [InlineData("{\"link\":\"https://example.test/usb\"}")]
    [InlineData("{\"connection\":\"my-ethernet-adapter\"}")]
    [InlineData("{\"connectionMode\":\"not-usb\"}")]
    [InlineData("{\"connectionMode\":\"C:\\\\usb\\\\project.psl\"}")]
    [InlineData("{\"connectionMode\":\"dhcp.example.test\"}")]
    [InlineData("{\"connection\":\"\",\"link\":\"\"}")]
    [InlineData("{\"connectionMode\":1}")]
    [InlineData("{\"connectionMode\":true}")]
    [InlineData("{\"connectionMode\":null}")]
    public void UnrelatedOrUnknownFields_AreNeverWritten(string original)
    {
        using var root = new TempRoot();
        var path = Write(root, original);

        var (result, state) = LoaderConnectionSettings.ApplyAndDescribe(PlcConnectionMode.Ethernet, "10.0.0.1", "eth0", path);

        Assert.False(result.Applied);
        Assert.Equal(original, File.ReadAllText(path));
        Assert.False(File.Exists(path + ".antarus-backup"));
        Assert.Equal(PlcConnectionMode.Unspecified, LoaderConnectionSettings.ReadMode(path));
        Assert.NotNull(state.TransferProblem);
        Assert.Contains("Заливка пойдёт по тому, что настроено в самом Loader", state.Summary);
    }

    [Theory]
    [InlineData("connection_mode")]
    [InlineData("PLC-CONNECTION-TYPE")]
    public void ExplicitModeField_CanBeInitialized(string key)
    {
        using var root = new TempRoot();
        var path = Write(root, new JsonObject { [key] = "" }.ToJsonString());
        Assert.True(LoaderConnectionSettings.ApplyAndDescribe(PlcConnectionMode.Usb, null, null, path).State.Honored);
    }

    [Theory]
    [InlineData("usb")]
    [InlineData("ethernet")]
    public void MultipleModeFields_AreDiagnosedInsteadOfGuessingWhichOneLoaderReads(string secondMode)
    {
        using var root = new TempRoot();
        var original = new JsonObject { ["connectionMode"] = "usb", ["selectedConnectionType"] = secondMode }.ToJsonString();
        var path = Write(root, original);

        var (result, state) = LoaderConnectionSettings.ApplyAndDescribe(PlcConnectionMode.Ethernet, null, null, path);

        Assert.False(result.Applied);
        Assert.Contains("несколько возможных полей", result.Message);
        Assert.NotNull(state.Trouble);
        Assert.False(state.Honored);
        Assert.Equal(PlcConnectionMode.Unspecified, state.InLoader);
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Equal(2, result.SettingsBefore!.ModeFields.Count);
    }

    [Fact]
    public void UnrelatedModeLikeFields_DoNotHideTheRealMode()
    {
        using var root = new TempRoot();
        var path = Write(root, """{"ui":{"mode":"usb"}, "connection":"10.0.0.1", "networkAdapter":"Ethernet", "settings":{"Connect_Type":"rndis"}}""");
        var (result, state) = LoaderConnectionSettings.ApplyAndDescribe(PlcConnectionMode.Ethernet, null, null, path);
        Assert.True(result.Applied);
        Assert.True(state.Honored);
        var written = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("usb", (string?)written["ui"]!["mode"]);
        Assert.Equal("10.0.0.1", (string?)written["connection"]);
        Assert.Equal("Ethernet", (string?)written["networkAdapter"]);
        Assert.Equal("ethernet", (string?)written["settings"]!["Connect_Type"]);
    }

    [Theory]
    [InlineData(" USB / RNDIS Ethernet ", PlcConnectionMode.Usb)]
    [InlineData("USB-RNDIS", PlcConnectionMode.Usb)]
    [InlineData("RNDIS", PlcConnectionMode.Usb)]
    [InlineData("Ethernet static", PlcConnectionMode.Ethernet)]
    [InlineData("ETHERNET-DHCP", PlcConnectionMode.Ethernet)]
    [InlineData("DHCP", PlcConnectionMode.Ethernet)]
    [InlineData("TCP/IP", PlcConnectionMode.Ethernet)]
    [InlineData("eth", PlcConnectionMode.Ethernet)]
    [InlineData("LAN", PlcConnectionMode.Ethernet)]
    [InlineData("not-usb", PlcConnectionMode.Unspecified)]
    [InlineData("disabledEthernet", PlcConnectionMode.Unspecified)]
    [InlineData("my-usb-adapter", PlcConnectionMode.Unspecified)]
    [InlineData("dhcp.example.test", PlcConnectionMode.Unspecified)]
    [InlineData("C:\\usb\\project.psl", PlcConnectionMode.Unspecified)]
    [InlineData("https://example.test/ethernet", PlcConnectionMode.Unspecified)]
    [InlineData("secret-usb-password", PlcConnectionMode.Unspecified)]
    public void ParseMode_AcceptsOnlyKnownModeValues(string raw, PlcConnectionMode expected) =>
        Assert.Equal(expected, LoaderConnectionSettings.ParseMode(raw));

    [Theory]
    [InlineData(PlcConnectionMode.Usb)]
    [InlineData(PlcConnectionMode.Ethernet)]
    public void UnknownSchema_PreservesTheFailureThroughPreparationAndDiagnostics(PlcConnectionMode chosen)
    {
        using var root = new TempRoot();
        var original = """{"UnusualWireSelector":"UsbRndis", "sshPassword":"do-not-log-this"}""";
        var path = Write(root, original);

        var (result, state) = LoaderConnectionSettings.ApplyAndDescribe(chosen, null, null, path);
        var warning = PlcPreparation.ConnectionObstacle(state);

        Assert.False(result.Applied);
        Assert.False(state.Honored);
        Assert.Contains(result.Message!, state.Trouble);
        Assert.Contains(state.Trouble!, warning);
        Assert.Contains("Заливка пойдёт по тому, что настроено в самом Loader", warning);
        Assert.Equal(original, File.ReadAllText(path));
        var queued = LoaderDiagnostics.Enqueue(root.Path, new LoaderDiagnostics.Entry
        {
            Connection = state.Summary,
            ConnectionSettings = [result.SettingsBefore!, result.SettingsAfter!],
            Log = warning,
        });
        var json = File.ReadAllText(queued!);
        var entry = JsonSerializer.Deserialize<LoaderDiagnostics.Entry>(json)!;
        Assert.Contains(state.Trouble!, entry.Log);
        var snapshot = entry.ConnectionSettings![0];
        Assert.Equal(path, snapshot.Path);
        Assert.Equal("UsbRndis", (string?)snapshot.Content!["UnusualWireSelector"]);
        var field = Assert.Single(snapshot.ModeFields);
        Assert.Equal("$[\"UnusualWireSelector\"]", field.Path);
        Assert.False(field.Writable); // диагноз не превращается в право записать неизвестный ключ
        Assert.DoesNotContain("do-not-log-this", json);
    }

    [Theory]
    [InlineData("{ invalid: \"do-not-log-this\"", false)]
    [InlineData("[]", true)]
    [InlineData("null", true)]
    public void InvalidSettings_WarnWithoutLeakingRawInput(string original, bool parsed)
    {
        using var root = new TempRoot();
        var path = Write(root, original);
        var (result, state) = LoaderConnectionSettings.ApplyAndDescribe(PlcConnectionMode.Usb, null, null, path);
        Assert.False(result.Applied);
        Assert.NotNull(state.Trouble);
        Assert.Contains(state.Trouble!, PlcPreparation.ConnectionObstacle(state));
        Assert.Equal(parsed, result.SettingsBefore!.Error is null);
        Assert.DoesNotContain("do-not-log-this", JsonSerializer.Serialize(result));
    }

    [Fact]
    public void MissingSettings_WarnAndKeepTheAttemptedPath()
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, "missing.json");
        var (result, state) = LoaderConnectionSettings.ApplyAndDescribe(PlcConnectionMode.Usb, null, null, path);
        Assert.NotNull(result.SettingsBefore!.Error);
        Assert.Equal(path, result.SettingsBefore.Path);
        Assert.NotNull(result.SettingsAfter!.Error);
        Assert.Contains(state.Trouble!, PlcPreparation.ConnectionObstacle(state));
    }

    [Fact]
    public void FailedWrite_IsNotSuppressedEvenWhenReadBackModeAgrees()
    {
        using var root = new TempRoot();
        var original = """{"connectionMode":"ethernet", "ip":"10.0.0.1"}""";
        var path = Write(root, original);
        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        var (result, state) = LoaderConnectionSettings.ApplyAndDescribe(PlcConnectionMode.Ethernet, "10.0.0.2", null, path);

        Assert.False(result.Applied);
        Assert.Contains("Не удалось сохранить", result.Message);
        Assert.Equal(LoaderConnectionAgreement.Agreed, state.Agreement);
        Assert.False(state.Honored);
        Assert.Equal(result.Message, state.TransferProblem);
        Assert.Contains(result.Message!, state.Summary);
        Assert.Contains(state.Trouble!, PlcPreparation.ConnectionObstacle(state));
        Assert.Equal(original, File.ReadAllText(path));
        Assert.NotNull(result.SettingsBefore!.Content);
        Assert.NotNull(result.SettingsAfter!.Content);
    }

    [Fact]
    public void Snapshot_RedactsSecretsInObjectsAndArrays_BeforeQueueing()
    {
        using var root = new TempRoot();
        var path = Write(root, """
            {
              // do-not-log-comment
              "connectionMode": "usb", "sshPassword": "usb", "login": "root-secret",
              "ssh": { "privateKey": "key-secret", "authToken": "token-secret" },
              "nested": [{ "ConnectionProfile": "Ethernet_DHCP", "Password": 123456,
                           "credentials": {"connectionMode": "usb", "secret": "hidden-secret"} }],
              "customSecret": ["usb", "ethernet"], "unknown": "arbitrary-secret",
            }
            """);
        var (result, _) = LoaderConnectionSettings.ApplyAndDescribe(PlcConnectionMode.Ethernet, null, null, path);
        var snapshot = result.SettingsBefore!;
        var text = JsonSerializer.Serialize(snapshot);
        foreach (var secret in new[] { "root-secret", "key-secret", "token-secret", "123456", "hidden-secret", "arbitrary-secret", "do-not-log-comment" })
            Assert.DoesNotContain(secret, text);
        Assert.Equal("[REDACTED]", (string?)snapshot.Content!["sshPassword"]);
        Assert.Equal("[REDACTED]", (string?)snapshot.Content["customSecret"]);
        Assert.Equal("usb", (string?)snapshot.Content["connectionMode"]); // снимок ДО изменения
        Assert.Equal("ethernet", (string?)result.SettingsAfter!.Content!["connectionMode"]);
        Assert.Equal(2, snapshot.ModeFields.Count);
        Assert.Contains(snapshot.ModeFields, f => f.Path == "$[\"nested\"][0][\"ConnectionProfile\"]" && !f.Writable);
        Assert.Equal("[REDACTED]", (string?)snapshot.Content["nested"]![0]!["credentials"]);
    }

    private static string Write(TempRoot root, string json)
    {
        Directory.CreateDirectory(root.Path);
        var path = Path.Combine(root.Path, "settings.json");
        File.WriteAllText(path, json);
        return path;
    }
}
