namespace AntarusPoFinder.Core.Services;

public static partial class DesignExperiments
{
    public static class SidebarMenu
    {
        // Эксперименты бокового меню добавляются здесь следующей задачей.
        public static DesignExperimentGroup Group { get; } = new("Боковое меню",
            Array.AsReadOnly(Array.Empty<DesignExperiment>()));
    }
}
