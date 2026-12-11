namespace AntarusPoFinder.Core.Services;

public static partial class DesignExperiments
{
    public static class SettingsMenu
    {
        public static readonly DesignExperiment GroupedNavigation = new(
            "design_settings_grouped_navigation",
            "Группы и значки в настройках",
            "Разделы собраны в пять групп; сетевые диски рядом с данными и доступом. " +
            "У программиста скрыты настройки загрузки в ПЛК и печати наладчика.");

        public static DesignExperimentGroup Group { get; } = new("Меню настроек",
            Array.AsReadOnly(new[] { GroupedNavigation }));
    }
}
