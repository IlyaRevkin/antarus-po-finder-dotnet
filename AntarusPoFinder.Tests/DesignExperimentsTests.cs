using System.Text.Json.Nodes;
using AntarusPoFinder.App;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Infrastructure;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class DesignExperimentsTests
{
    [Fact]
    public void Registry_HasThreeGroups_UniqueLocalKeys_AndDescriptions()
    {
        Assert.Equal(new[] { "Карточка прошивки", "Меню настроек", "Боковое меню" },
            DesignExperiments.Groups.Select(group => group.Name));
        Assert.NotEmpty(DesignExperiments.All);
        Assert.Equal(DesignExperiments.All.Count, DesignExperiments.All.Select(x => x.Key).Distinct().Count());
        foreach (var experiment in DesignExperiments.All)
        {
            Assert.StartsWith(DesignExperiments.KeyPrefix, experiment.Key);
            Assert.False(string.IsNullOrWhiteSpace(experiment.Name));
            Assert.False(string.IsNullOrWhiteSpace(experiment.Description));
            Assert.Contains(experiment.Key, ConfigSyncSkipKeys.Read());
            Assert.True(DesignExperiments.TryGet(experiment.Key, out var registered));
            Assert.Same(experiment, registered);
        }
    }

    [Fact]
    public void Оформление_ПоУмолчаниюВыключено_ИВыборСохраняетсяЛокально()
    {
        using var firstFile = new TempDb();
        using var secondFile = new TempDb();
        using var first = new Database(firstFile.Path);
        using var second = new Database(secondFile.Path);
        var config = new ConfigService(first);
        foreach (var experiment in DesignExperiments.All)
        {
            Assert.Equal("false", config.Get(experiment.Key));
            Assert.False(config.DesignExperimentEnabled(experiment));
            Assert.False(config.UseDesignExperiment(experiment));
            config.SetDesignExperimentEnabled(experiment, true);
            Assert.Equal("true", first.GetSetting(experiment.Key));
            Assert.True(new ConfigService(first).DesignExperimentEnabled(experiment));
            Assert.False(new ConfigService(second).DesignExperimentEnabled(experiment));
            Assert.True(config.UseDesignExperiment(experiment));
            config.SetDesignExperimentEnabled(experiment, false);
            Assert.False(config.UseDesignExperiment(experiment));
        }
    }

    [Fact]
    public void Changes_NotifyAfterSaving_OnlyWhenBooleanChanges_IncludingGenericSet()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var config = new ConfigService(db);
        var experiment = DesignExperiments.FirmwareCard.CompactPreview;
        var changes = new List<bool>();
        config.DesignExperimentChanged += (_, args) =>
        {
            Assert.Same(experiment, args.Experiment);
            Assert.Equal(args.Enabled, config.DesignExperimentEnabled(args.Experiment));
            changes.Add(args.Enabled);
        };

        config.SetDesignExperimentEnabled(experiment, false);
        config.SetDesignExperimentEnabled(experiment, true);
        config.Set(experiment.Key, "TRUE");
        config.Set("theme", "dark");
        config.Set(experiment.Key, "false");
        Assert.Equal(new[] { true, false }, changes);
    }

    [Fact]
    public void InvalidValues_StayDisabled_AndUnregisteredExperimentsAreRejected()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var config = new ConfigService(db);
        var experiment = DesignExperiments.FirmwareCard.CompactPreview;
        foreach (var value in new[] { "", "1", "invalid" })
        {
            config.Set(experiment.Key, value);
            Assert.False(config.DesignExperimentEnabled(experiment));
        }
        var unknown = new DesignExperiment("design_unknown", "Проба", "Не зарегистрирована");
        Assert.Throws<ArgumentException>(() => config.SetDesignExperimentEnabled(unknown, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedConfig_ExcludesExperiments_AndCannotOverwriteLocalChoice(bool localChoice)
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        using var root = new TempRoot();
        var config = new ConfigService(db);
        config.SetRootPath(root.Path);
        var services = new AppServices(db, config, new HierarchyService(db));
        foreach (var experiment in DesignExperiments.All) config.SetDesignExperimentEnabled(experiment, localChoice);
        // Неизвестный флаг будущей версии тоже должен остаться личным.
        const string futureKey = "design_future_surface";
        config.Set(futureKey, localChoice ? "true" : "false");
        ConfigSyncService.Export(services, root.Path, "test.design");
        var path = ConfigSyncService.ConfigPathFor(root.Path);
        var payload = JsonNode.Parse(ConfigFileCrypto.TryDecrypt(File.ReadAllBytes(path))!)!.AsObject();
        Assert.DoesNotContain(payload, pair => pair.Key.StartsWith(DesignExperiments.KeyPrefix, StringComparison.Ordinal));

        // Даже ошибочно присланные чужие флаги не должны менять местный выбор.
        foreach (var experiment in DesignExperiments.All) payload[experiment.Key] = localChoice ? "false" : "true";
        payload[futureKey] = localChoice ? "false" : "true";
        payload["exported_at"] = "2099-01-01 00:00:00";
        File.SetAttributes(path, FileAttributes.Normal);
        File.WriteAllBytes(path, ConfigFileCrypto.Encrypt(payload.ToJsonString()));
        ConfigSyncService.Apply(services, path, root.Path);
        foreach (var experiment in DesignExperiments.All) Assert.Equal(localChoice, config.DesignExperimentEnabled(experiment));
        Assert.Equal(localChoice ? "true" : "false", config.Get(futureKey));
    }
}
