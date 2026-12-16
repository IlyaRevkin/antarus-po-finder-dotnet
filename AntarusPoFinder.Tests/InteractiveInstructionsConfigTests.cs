using System.Text.Json.Nodes;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Infrastructure;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class InteractiveInstructionsConfigTests
{
    [Fact]
    public void Preference_DefaultsToOff_PersistsAndCanBeReverted()
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path))
        {
            var cfg = new ConfigService(db);
            Assert.False(cfg.InteractiveInstructions());
            cfg.SetInteractiveInstructions(true);
        }
        using (var db = new Database(file.Path))
        {
            var cfg = new ConfigService(db);
            Assert.True(cfg.InteractiveInstructions());
            cfg.SetInteractiveInstructions(false);
        }
        using (var db = new Database(file.Path))
            Assert.False(new ConfigService(db).InteractiveInstructions());
    }

    [Fact]
    public void Preference_IsExcludedFromSharedConfig() =>
        Assert.Contains("interactive_instructions", ConfigSyncSkipKeys.Read());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedConfig_NeitherExportsNorOverridesPreference(bool localPreference)
    {
        using var machines = new TwoMachines();
        machines.SetSharedRoot();
        machines.CfgA.SetInteractiveInstructions(!localPreference);
        machines.CfgB.SetInteractiveInstructions(localPreference);
        ConfigSyncService.Export(machines.SvcA, machines.Root.Path, "test.profile");
        var path = ConfigSyncService.ConfigPathFor(machines.Root.Path);
        var json = ConfigFileCrypto.TryDecrypt(File.ReadAllBytes(path));
        var payload = JsonNode.Parse(json!)!.AsObject();
        Assert.False(payload.ContainsKey("interactive_instructions"));

        // Даже конфиг от клиента, который ошибочно отправил личную настройку, её не меняет.
        payload["interactive_instructions"] = (!localPreference).ToString().ToLowerInvariant();
        var incoming = Path.Combine(machines.Root.Path, "incoming.json");
        File.WriteAllText(incoming, payload.ToJsonString());
        ConfigSyncService.Apply(machines.SvcB, incoming, machines.Root.Path);
        Assert.Equal(localPreference, machines.CfgB.InteractiveInstructions());
    }
}
