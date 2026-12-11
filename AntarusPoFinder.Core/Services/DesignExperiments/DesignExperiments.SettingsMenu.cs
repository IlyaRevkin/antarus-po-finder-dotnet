namespace AntarusPoFinder.Core.Services;

public static partial class DesignExperiments
{
    public static class SettingsMenu
    {
        // Эксперименты меню настроек добавляются здесь следующей задачей.
        public static DesignExperimentGroup Group { get; } = new("Меню настроек",
            Array.AsReadOnly(Array.Empty<DesignExperiment>()));
    }
}
