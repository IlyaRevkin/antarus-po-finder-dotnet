namespace AntarusPoFinder.Core.Services;

public sealed record DesignExperiment(string Key, string Name, string Description, bool RequiresRestart = false)
{
    public string ApplicationHint => RequiresRestart
        ? "Применится после перезапуска"
        : "Применяется сразу, без перезапуска";
}

public sealed record DesignExperimentGroup(string Name, IReadOnlyList<DesignExperiment> Experiments);

/// <summary>Единый реестр редизайна. Наполнение каждой поверхности хранится в отдельном файле.
/// Все эксперименты выключены по умолчанию; ключи автоматически исключаются из синхронизации.</summary>
public static partial class DesignExperiments
{
    public const string KeyPrefix = "design_";

    public static IReadOnlyList<DesignExperimentGroup> Groups { get; } = Array.AsReadOnly(new[]
    {
        FirmwareCard.Group, SettingsMenu.Group, SidebarMenu.Group,
    });

    public static IReadOnlyList<DesignExperiment> All { get; } =
        Array.AsReadOnly(Groups.SelectMany(group => group.Experiments).ToArray());

    private static readonly IReadOnlyDictionary<string, DesignExperiment> ByKey =
        All.ToDictionary(experiment => experiment.Key, StringComparer.Ordinal);

    public static bool TryGet(string key, out DesignExperiment experiment) => ByKey.TryGetValue(key, out experiment!);
}
