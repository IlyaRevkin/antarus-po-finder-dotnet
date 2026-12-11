namespace AntarusPoFinder.Core.Services;

public partial class ConfigService
{
    // Личное состояние ширины, отдельно от флага эксперимента и раскрытия секций.
    public const string SidebarMenuCollapsedKey = "sidebar_menu_collapsed";
    public bool SidebarMenuCollapsed() => Get(SidebarMenuCollapsedKey) == "true";
    public void SetSidebarMenuCollapsed(bool collapsed) => Set(SidebarMenuCollapsedKey, collapsed ? "true" : "false");
}
