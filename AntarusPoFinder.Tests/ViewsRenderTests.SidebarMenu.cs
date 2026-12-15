using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AntarusPoFinder.App;
using AntarusPoFinder.App.Converters;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    [Fact]
    public void SidebarMenu_KeyboardFocusOnGitHubLink_DoesNotThrow()
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            var services = new AppServices(db, cfg, new HierarchyService(db));
            var window = SidebarWindow(services, out _);
            var link = DesignDescendants((DependencyObject)window.Content).OfType<TextBlock>()
                .SelectMany(text => text.Inlines.OfType<System.Windows.Documents.Hyperlink>())
                .Single(item => item.NavigateUri?.Host == "github.com");
            window.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, null, link)
                { RoutedEvent = Keyboard.GotKeyboardFocusEvent });
            window.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, link, null)
                { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
            Assert.Null(window.SidebarFocusToolTip);
        });
    }

    [Theory]
    [InlineData("programmer")]
    [InlineData("administrator")]
    public void FirmwareBugBadge_UpdatesWithoutTicketsSidebarItem(string role)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetRole(role);
            var services = new AppServices(db, cfg, new HierarchyService(db));
            var vm = new MainWindowViewModel(services, startBackgroundServices: false);
            Assert.DoesNotContain(vm.NavItems, n => n.PageId == "tickets");
            var badge = Assert.Single(vm.NavItems, n => n.PageId == "fwbugs");
            var refresh = typeof(MainWindowViewModel).GetMethod("RefreshTicketsBadge",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            refresh.Invoke(vm, new object[] { false });
            Assert.Equal(0, badge.BadgeCount);

            db.InsertTicketIfMissing(new Ticket
            {
                Id = "foreign-bug", Type = TicketType.FwBug, Status = TicketStatus.Open,
                Text = "Баг прошивки", CreatedBy = "pavlov", CreatedByRole = "naladchik",
                CreatedAt = "2026-12-11T10:00:00", UpdatedAt = "2026-12-11T10:00:00",
            });
            refresh.Invoke(vm, new object[] { true });
            Assert.Equal(1, badge.BadgeCount);

            db.ApplyTicketStatusIfNewer("foreign-bug", TicketStatus.Closed, "2026-12-11T11:00:00");
            refresh.Invoke(vm, new object[] { false });
            Assert.Equal(0, badge.BadgeCount);
        });
    }

    private static bool SidebarBuildIsBeta => AppIdentity.IsBeta;
    public static IEnumerable<object[]> SidebarCases()
    {
        foreach (var role in RolesConfig.Roles.Select(role => role.RoleId))
        foreach (var theme in new[] { "light", "dark" })
        foreach (var compact in new[] { false, true })
        foreach (var minimumSize in new[] { false, true })
            yield return new object[] { role, theme, compact, minimumSize };
    }

    private static MainWindow SidebarWindow(AppServices services, out MainWindowViewModel vm)
    {
        // Как в App.xaml: конвертеры уровня приложения нужны также исходному дереву оболочки.
        var resources = Application.Current.Resources;
        resources["BoolToVis"] = new BooleanToVisibilityConverter();
        resources["BoolToVisInverse"] = new InverseBoolToVisibilityConverter();
        resources["CountToVis"] = new CountToVisibilityConverter();
        resources["NullToVis"] = new NullToVisibilityConverter();
        resources["ActiveTagConverter"] = new ActiveTagConverter();
        vm = new MainWindowViewModel(services, startBackgroundServices: false);
        return new MainWindow(services, vm);
    }

    private static RenderTargetBitmap RenderSidebarWindow(MainWindow window)
    {
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(window.Width, window.Height));
        root.Arrange(new Rect(0, 0, window.Width, window.Height));
        root.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)window.Width, (int)window.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        return bitmap;
    }

    private static IEnumerable<Button> VisibleSidebarButtons(DependencyObject root) =>
        DesignDescendants(root).OfType<Button>().Where(button =>
        {
            DependencyObject? current = button;
            while (current is UIElement element)
            {
                if (element.Visibility != Visibility.Visible) return false;
                if (current == root) return true;
                current = VisualTreeHelper.GetParent(current);
            }
            return false;
        });

    [Theory]
    [MemberData(nameof(SidebarCases))]
    public void SidebarMenu_RendersBothModesAndThemes_WithRoleFiltering(string role, string theme, bool compact, bool minimumSize)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetRole(role);
            cfg.Set("theme", theme);
            cfg.SetSidebarMenuCollapsed(compact);
            cfg.SetDesignExperimentEnabled(DesignExperiments.SidebarMenu.Collapsible, true);
            var services = new AppServices(db, cfg, new HierarchyService(db));
            var window = SidebarWindow(services, out var vm);
            window.Width = minimumSize ? 1100 : 1280;
            window.Height = minimumSize ? 720 : 800;
            window.FontSize = minimumSize ? 18 : 13;
            // Секция может быть скрыта в исходной раскладке; компактное меню обязано показать маршруты.
            vm.SetupSectionExpanded = false;
            vm.DevSectionExpanded = false;
            vm.QuickApps.Add(new QuickAppItem("Программа без значка", @"Z:\missing-sidebar-test.exe"));
            vm.QuickAppsSidebarVisible = true;
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            try
            {
                var moderation = vm.NavItems.First(item => item.PageId == "newversions");
                moderation.BadgeCount = 123;
                var bitmap = RenderSidebarWindow(window);
                Assert.Equal(AppIdentity.IsBeta, vm.SidebarExperimentEnabled);
                Assert.Equal(AppIdentity.IsBeta && compact, vm.IsSidebarCompact);
                Assert.Equal(AppIdentity.IsBeta ? compact ? 64 : 240 : 215, window.SidebarColumn.Width.Value);
                Assert.Equal(AppIdentity.IsBeta ? Visibility.Collapsed : Visibility.Visible, window.SidebarBorder.Visibility);
                Assert.Equal(AppIdentity.IsBeta ? Visibility.Visible : Visibility.Collapsed, window.ExperimentSidebar.Visibility);

                foreach (var item in vm.NavItems)
                {
                    Assert.IsAssignableFrom<Geometry>(Application.Current.FindResource(item.IconKey));
                    Assert.Equal(RolesConfig.ShowSidebarPage(role, item.PageId, AppIdentity.IsBeta), item.IsVisible);
                }

                if (SidebarBuildIsBeta)
                {
                    var buttons = VisibleSidebarButtons(window.ExperimentSidebar).ToArray();
                    var routes = buttons.Where(button => button.CommandParameter is string).ToArray();
                    Assert.Equal(vm.NavItems.Where(item => item.IsVisible).Select(item => item.PageId).Order(),
                        routes.Select(button => (string)button.CommandParameter).Order());
                    if (role == "programmer")
                    {
                        Assert.False(vm.SetupSectionVisible);
                        Assert.False(vm.SetupToolsVisible);
                        Assert.DoesNotContain(routes, button => new[] { "inspection", "params", "newversions", "mobile" }.Contains(button.CommandParameter));
                        Assert.DoesNotContain(buttons, button => button.Content == vm.StickersMenuItem || button.Content == vm.PassportMenuItem);
                    }
                    else
                    {
                        Assert.Contains(buttons, button => button.Content == vm.StickersMenuItem);
                        Assert.Contains(buttons, button => button.Content == vm.PassportMenuItem);
                    }
                    foreach (var button in buttons)
                    {
                        Assert.True(button.ActualHeight >= 36);
                        Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(button)));
                        Assert.Equal(AutomationProperties.GetName(button), button.ToolTip);
                        Assert.True(button.Focusable);
                        var captions = DesignDescendants(button).OfType<TextBlock>()
                            .Where(text => text.Style == Application.Current.FindResource("SidebarMenuLabel"));
                        Assert.All(captions, text => Assert.Equal(compact ? Visibility.Collapsed : Visibility.Visible, text.Visibility));
                    }
                    var quickApp = buttons.Single(button => button.Content is QuickAppItem);
                    Assert.Contains(DesignDescendants(quickApp).OfType<System.Windows.Shapes.Path>(), path => path.Visibility == Visibility.Visible);
                    var active = routes.Single(button => Equals(button.CommandParameter, "search"));
                    Assert.Equal(((SolidColorBrush)Application.Current.FindResource("TextOnAccentBrush")).Color, ((SolidColorBrush)active.Foreground).Color);
                    Assert.Equal(Visibility.Visible, ((UIElement)active.Template.FindName("ActiveMarker", active)).Visibility);

                    var page = vm.CurrentPageContent;
                    vm.ToggleSidebarCommand.Execute(null);
                    RenderSidebarWindow(window);
                    Assert.Equal(!compact, vm.IsSidebarCompact);
                    Assert.Same(page, vm.CurrentPageContent);
                    Assert.Equal(123, moderation.BadgeCount);
                    Assert.Equal(!compact, cfg.SidebarMenuCollapsed());
                    vm.ToggleSidebarCommand.Execute(null);
                    bitmap = RenderSidebarWindow(window);
                    Assert.Equal(compact, vm.IsSidebarCompact);
                    Assert.Equal(compact ? "Развернуть меню" : "Свернуть меню", AutomationProperties.GetName(window.SidebarWidthToggle));

                    // При смене роли ширина и выбранная страница не сбрасываются.
                    vm.ApplyRole("programmer");
                    RenderSidebarWindow(window);
                    Assert.False(vm.SetupSectionVisible);
                    Assert.Equal(compact, vm.IsSidebarCompact);
                    Assert.Same(page, vm.CurrentPageContent);
                    vm.ApplyRole(role);
                    RenderSidebarWindow(window);
                }

                var output = Environment.GetEnvironmentVariable("ANTARUS_SIDEBAR_RENDER_DIR");
                if (!string.IsNullOrEmpty(output))
                {
                    Directory.CreateDirectory(output);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = File.Create(Path.Combine(output, $"{role}-{theme}-{(compact ? "compact" : "expanded")}-{(minimumSize ? "1100-large-text" : "1280")}.png"));
                    encoder.Save(stream);
                }
            }
            finally { window.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); }
        });
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public void SidebarMenu_DisablingRestoresLegacyPixels_AndReloadRefreshesFlag(string theme)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetRole("programmer");
            cfg.Set("theme", theme);
            var services = new AppServices(db, cfg, new HierarchyService(db));
            var window = SidebarWindow(services, out var vm);
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            try
            {
                var baseline = RenderSidebarWindow(window);
                var page = vm.CurrentPageContent;
                var originalVisibility = vm.NavItems.Select(item => item.IsVisible).ToArray();
                cfg.SetDesignExperimentEnabled(DesignExperiments.SidebarMenu.Collapsible, true);
                Assert.Equal(AppIdentity.IsBeta, vm.SidebarExperimentEnabled);
                vm.ToggleSidebarCommand.Execute(null);
                RenderSidebarWindow(window);
                cfg.SetDesignExperimentEnabled(DesignExperiments.SidebarMenu.Collapsible, false);
                var restored = RenderSidebarWindow(window);
                Assert.Equal(215, window.SidebarColumn.Width.Value);
                Assert.Same(page, vm.CurrentPageContent);
                Assert.Equal(originalVisibility, vm.NavItems.Select(item => item.IsVisible));
                Assert.True(vm.SetupToolsVisible);
                var before = new byte[baseline.PixelWidth * baseline.PixelHeight * 4];
                var after = new byte[before.Length];
                baseline.CopyPixels(before, baseline.PixelWidth * 4, 0);
                restored.CopyPixels(after, restored.PixelWidth * 4, 0);
                Assert.Equal(before, after);
                window.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                cfg.SetDesignExperimentEnabled(DesignExperiments.SidebarMenu.Collapsible, true);
                Assert.False(vm.SidebarExperimentEnabled);
                window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                Assert.Equal(AppIdentity.IsBeta, vm.SidebarExperimentEnabled);
                Assert.Equal(AppIdentity.IsBeta, vm.IsSidebarCompact);
                Assert.Equal(AppIdentity.IsBeta, new ConfigService(db).SidebarMenuCollapsed());
            }
            finally { window.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); }
        });
    }

    [Fact]
    public void SidebarMenu_IconMapCoversEveryRoute_AndCollapsePreferenceStaysLocal()
    {
        Ui.Run(() =>
        {
            foreach (var route in RolesConfig.NavItemsFor(beta: true))
            {
                var item = new NavItem(route.PageId, route.Label, route.Section);
                Assert.NotEqual("Icon.File", item.IconKey);
                Assert.IsAssignableFrom<Geometry>(Application.Current.FindResource(item.IconKey));
            }
            Assert.NotEqual(new NavItem("upload", "").IconKey, new NavItem("newversions", "").IconKey);
            Assert.Contains(ConfigService.SidebarMenuCollapsedKey, ConfigSyncSkipKeys.Read());
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            Assert.False(cfg.SidebarMenuCollapsed());
            cfg.SetSidebarMenuCollapsed(true);
            Assert.True(new ConfigService(db).SidebarMenuCollapsed());
        });
    }

    [Theory]
    [InlineData("top")]
    [InlineData("top_labeled")]
    public void SidebarMenu_KeyboardToggleAndTopAppsRemainAvailable(string placement)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetRole("naladchik");
            cfg.SetSidebarMenuCollapsed(true);
            cfg.SetDesignExperimentEnabled(DesignExperiments.SidebarMenu.Collapsible, true);
            var services = new AppServices(db, cfg, new HierarchyService(db));
            var window = SidebarWindow(services, out var vm);
            vm.QuickApps.Add(new QuickAppItem("Программа без значка", @"Z:\missing-sidebar-test.exe"));
            vm.QuickAppsSidebarVisible = false;
            vm.QuickAppsTopVisible = true;
            vm.QuickAppsTopShowLabels = placement == "top_labeled";
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            try
            {
                RenderSidebarWindow(window);
                var button = DesignDescendants(window.Content as DependencyObject ?? window).OfType<Button>()
                    .Single(item => item.Command == vm.QuickApps[0].LaunchCommand &&
                        item.Style == Application.Current.FindResource("QuickAppBubbleButton"));
                Assert.Equal("Программа без значка", button.ToolTip);
                var fallback = DesignDescendants(button).OfType<System.Windows.Shapes.Path>().Single();
                Assert.Equal(SidebarBuildIsBeta ? Visibility.Visible : Visibility.Collapsed, fallback.Visibility);
                if (SidebarBuildIsBeta)
                {
                    var toggle = window.SidebarWidthToggle;
                    Assert.True(toggle.Focusable);
                    Assert.True(toggle.IsTabStop);
                    toggle.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, null, toggle)
                    { RoutedEvent = Keyboard.GotKeyboardFocusEvent });
                    var tooltip = Assert.IsType<ToolTip>(window.SidebarFocusToolTip);
                    Assert.True(tooltip.IsOpen);
                    Assert.Equal("Развернуть меню", tooltip.Content);
                    vm.ToggleSidebarCommand.Execute(null);
                    RenderSidebarWindow(window);
                    Assert.Equal("Свернуть меню", tooltip.Content);
                    toggle.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, toggle, null)
                    { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
                    Assert.False(tooltip.IsOpen);
                    Assert.Equal(Visibility.Visible, window.SettingsIconButton.Visibility);
                    Assert.Equal(Visibility.Visible, window.NotificationsNavButton.Visibility);
                    Assert.Equal(Visibility.Visible, window.ExperimentOnboardingButton.Visibility);
                }
                Assert.True(vm.QuickAppsTopVisible);
                Assert.False(vm.QuickAppsSidebarVisible);
            }
            finally { window.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); }
        });
    }
}
