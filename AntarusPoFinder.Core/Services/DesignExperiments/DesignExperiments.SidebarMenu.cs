namespace AntarusPoFinder.Core.Services;

public static partial class DesignExperiments
{
    public static class SidebarMenu
    {
        public static readonly DesignExperiment Collapsible = new(
            "design_sidebar_menu_collapsible",
            "Иконки и сворачивание бокового меню",
            "Значки рядом с названиями и кнопка сворачивания до узкой полосы. У программиста скрыты наладочные пункты; ширина меню запоминается только на этом компьютере.");

        public static DesignExperimentGroup Group { get; } = new("Боковое меню",
            Array.AsReadOnly(new[] { Collapsible }));
    }
}
