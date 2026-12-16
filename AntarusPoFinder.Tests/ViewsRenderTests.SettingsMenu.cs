using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AntarusPoFinder.App;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    private static SettingsView SettingsMenuTestView(Database db, ConfigService cfg, SilentHost? host = null)
    {
        cfg.SetRootPath(Path.GetTempPath());
        var view = new SettingsView(new AppServices(db, cfg, new HierarchyService(db)), host ?? new SilentHost());
        // Loaded заполняет общие настройки. Старый обработчик автозапуска пишет в HKCU
        // даже при заполнении формы; тест меню не должен менять автозапуск машины.
        var autostart = typeof(SettingsView).GetMethod("Autostart_Changed", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<RoutedEventHandler>(view);
        view.AutostartCheck.Checked -= autostart;
        view.AutostartCheck.Unchecked -= autostart;
        return view;
    }

    public static IEnumerable<object[]> SettingsMenuRenderCases()
    {
        foreach (var role in new[] { "superadmin", "administrator", "programmer", "naladchik" })
        foreach (var theme in new[] { "Dark", "Light" })
        foreach (var small in new[] { false, true })
            yield return new object[] { role, theme, small };
    }

    [Theory]
    [MemberData(nameof(SettingsMenuRenderCases))]
    public void SettingsMenu_RendersBothFlags_AndRestoresExactLegacyMenu(string role, string theme, bool small)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetRole(role);
            var view = SettingsMenuTestView(db, cfg);
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/AntarusPoFinder.App;component/Themes/{theme}.xaml"),
            });
            view.FontSize = small ? 17 : 13;
            var isBeta = AppIdentity.IsBeta;
            Assert.False(cfg.DesignExperimentEnabled(DesignExperiments.SettingsMenu.GroupedNavigation));
            // Сохраняем реальные кнопки XAML до их переподчинения боковому списку.
            var xamlButtons = view.TabBar.Children.OfType<Button>().Where(b => b != view.TabBtnMore).ToArray();
            Assert.Equal(21, xamlButtons.Length);
            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            try
            {
                view.TabBtnQuickApps.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                view.LoaderExePathInput.Text = "unsaved menu test";
                var legacy = SettingsMenuAppearance(view);
                Assert.Equal(224, view.TabBarScroll.Width);
                Assert.Contains(view.TabBtnConnections, view.TabBar.Children.Cast<UIElement>());
                Assert.Contains(view.TabBtnNetwork, view.TabBar.Children.Cast<UIElement>());
                foreach (var button in xamlButtons.Where(b => b.Visibility == Visibility.Visible))
                    Assert.Contains(button, view.TabBar.Children.Cast<UIElement>());
                Assert.Equal(new[] { "РАБОТА", "СЕРВИС", "ОБОРУДОВАНИЕ", "АДМИНИСТРИРОВАНИЕ" }
                        .Where(group => legacy.Any(row => row.Label == group)),
                    view.TabBar.Children.OfType<TextBlock>().Select(block => block.Text));
                var legacyPixels = RenderSettingsMenu(view, theme, role, small, "off");

                for (var cycle = 0; cycle < 2; cycle++)
                {
                    cfg.SetDesignExperimentEnabled(DesignExperiments.SettingsMenu.GroupedNavigation, true);
                    if (isBeta)
                    {
                        Assert.Equal(256, view.TabBarScroll.Width);
                        Assert.Equal(Visibility.Visible, view.TabBtnNetwork.Visibility);
                        Assert.Equal(role == "programmer" ? Visibility.Collapsed : Visibility.Visible, view.TabBtnLoader.Visibility);
                        Assert.Equal(view.TabBtnLoader.Visibility, view.TabBtnPrinting.Visibility);
                        Assert.Equal(Visibility.Collapsed, view.TabBtnTags.Visibility);
                        Assert.Equal(Visibility.Visible, view.QuickAppsTab.Visibility);
                        Assert.Equal(Visibility.Collapsed, view.TabBtnMore.Visibility);
                        Assert.Empty(view.TabsMissingFromSidebar());
                        // Полнота именно по XAML, в том числе Connections, а не по AllTabButtons.
                        foreach (var button in xamlButtons.Where(b => b.Visibility == Visibility.Visible))
                        {
                            Assert.Contains(button, view.TabBar.Children.Cast<UIElement>());
                            var content = Assert.IsType<Grid>(button.Content);
                            var path = Assert.Single(content.Children.OfType<System.Windows.Shapes.Path>());
                            Assert.NotNull(path.Data);
                            Assert.False(path.Data.IsEmpty());
                            Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(button)));
                        }
                        AssertSettingsMenuGroups(view, role);
                        // У вертикального списка больше нет перехвата под горизонтальную ленту.
                        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                            { RoutedEvent = Mouse.PreviewMouseWheelEvent };
                        view.TabBarScroll.RaiseEvent(wheel);
                        Assert.False(wheel.Handled);
                    }
                    else Assert.Equal(legacy, SettingsMenuAppearance(view));

                    if (cycle == 0)
                    {
                        RenderSettingsMenu(view, theme, role, small, "on");
                        if (isBeta)
                        {
                            var content = Assert.IsType<Grid>(view.TabBtnQuickApps.Content);
                            Assert.Same(view.TabBtnQuickApps.Foreground, Assert.Single(content.Children.OfType<TextBlock>()).Foreground);
                            Assert.Same(view.TabBtnQuickApps.Foreground, Assert.Single(content.Children.OfType<System.Windows.Shapes.Path>()).Stroke);
                            Assert.Equal(Visibility.Visible, Assert.IsType<Border>(view.TabBtnQuickApps.Template
                                .FindName("ActiveMarker", view.TabBtnQuickApps)).Visibility);
                        }
                        var pinned = view.MoveAppDownButton.TransformToAncestor(view)
                            .TransformBounds(new Rect(view.MoveAppDownButton.RenderSize));
                        Assert.True(pinned.Bottom <= view.ActualHeight && pinned.Right <= view.ActualWidth);
                        Assert.Same(view.SettingsBody, view.QuickAppsTab.Parent);
                        if (isBeta && (role is "administrator" or "superadmin"))
                        {
                            Assert.True(view.TabBarScroll.ScrollableHeight > 0);
                            var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                                { RoutedEvent = Mouse.MouseWheelEvent };
                            view.TabBarScroll.RaiseEvent(wheel);
                            view.UpdateLayout();
                            Assert.True(view.TabBarScroll.VerticalOffset > 0);
                            Assert.Equal(0, view.MainScrollViewer.VerticalOffset);
                            view.TabBarScroll.ScrollToBottom();
                            RenderSettingsMenu(view, theme, role, small, "bottom");
                            var last = view.TabBtnCleanup.TransformToAncestor(view.TabBarScroll)
                                .TransformBounds(new Rect(view.TabBtnCleanup.RenderSize));
                            Assert.InRange(last.Bottom, 0, view.TabBarScroll.ActualHeight);
                        }
                    }
                    cfg.SetDesignExperimentEnabled(DesignExperiments.SettingsMenu.GroupedNavigation, false);
                    Assert.Equal(legacy, SettingsMenuAppearance(view));
                    Assert.Equal(224, view.TabBarScroll.Width);
                    Assert.Equal(Visibility.Visible, view.QuickAppsTab.Visibility);
                    Assert.Equal("Active", view.TabBtnQuickApps.Tag);
                    Assert.Equal("unsaved menu test", view.LoaderExePathInput.Text);
                    Assert.NotEqual("unsaved menu test", cfg.LoaderExePath());
                    Assert.Equal(Visibility.Visible, view.TabBtnLoader.Visibility);
                    Assert.Equal(Visibility.Visible, view.TabBtnPrinting.Visibility);
                    Assert.Contains(view.TabBtnConnections, view.TabBar.Children.Cast<UIElement>());
                    Assert.True(legacyPixels.AsSpan().SequenceEqual(RenderSettingsMenu(view, theme, role, small, "restored")),
                        "Отключение эксперимента должно пиксельно восстановить прежнее меню.");
                }
            }
            finally { view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); }
        });
    }

    private static void AssertSettingsMenuGroups(SettingsView view, string role)
    {
        var groups = view.TabBar.Children.OfType<TextBlock>().Select(block => block.Text).ToArray();
        var expected = new[] { "Личное", "Прошивки и справочники", "Загрузка и печать", "Данные и доступ", "Сервис и обслуживание" };
        Assert.Equal(expected.Where(group => role != "programmer" || group != "Загрузка и печать"), groups);
        var section = "";
        var visibleInSection = 0;
        foreach (var child in view.TabBar.Children.Cast<UIElement>())
        {
            if (child is TextBlock heading)
            {
                if (section.Length > 0) Assert.True(visibleInSection > 0, $"Empty group: {section}");
                section = heading.Text;
                visibleInSection = 0;
            }
            else if (child is Button button && button.Visibility == Visibility.Visible)
            {
                visibleInSection++;
                if (new[] { view.TabBtnNetwork, view.TabBtnConnection, view.TabBtnHosting, view.TabBtnUsers,
                        view.TabBtnConnections, view.TabBtnSessions, view.TabBtnRemoteAccess }.Contains(button))
                    Assert.Equal("Данные и доступ", section);
            }
        }
        Assert.True(visibleInSection > 0);
    }

    private sealed record SettingsMenuRow(string Name, string Label, object? Content, Style? Style,
        Visibility Visibility, Thickness Margin, Thickness Padding, double MinHeight, object? ToolTip, string AutomationName);

    private static SettingsMenuRow[] SettingsMenuAppearance(SettingsView view) =>
        view.TabBar.Children.Cast<UIElement>().Select(child => child switch
        {
            Button button => new SettingsMenuRow(button.Name, (button.Content as TextBlock)?.Text ?? "", button.Content,
                button.Style, button.Visibility, button.Margin, button.Padding, button.MinHeight, button.ToolTip,
                AutomationProperties.GetName(button)),
            TextBlock heading => new SettingsMenuRow("", heading.Text, null, heading.Style, heading.Visibility,
                heading.Margin, default, heading.MinHeight, heading.ToolTip, ""),
            _ => throw new InvalidOperationException("Unexpected settings menu child"),
        }).ToArray();

    private static byte[] RenderSettingsMenu(SettingsView view, string theme, string role, bool small, string state)
    {
        var width = small ? 1100 : 1280;
        var height = small ? 720 : 800;
        view.Background = (Brush)view.FindResource("BgBrush");
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        var output = Environment.GetEnvironmentVariable("SETTINGS_MENU_RENDER_DIR");
        if (string.IsNullOrEmpty(output)) return pixels;
        Directory.CreateDirectory(output);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(output, $"settings-{role}-{theme}-{width}-{state}.png"));
        encoder.Save(stream);
        return pixels;
    }

    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public void SettingsDesign_InstructionFormat_Renders(string theme)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetRole("naladchik");
            var view = SettingsMenuTestView(db, cfg);
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/AntarusPoFinder.App;component/Themes/{theme}.xaml"),
            });
            view.ShowTabForSnapshot("design");
            RenderSettingsMenu(view, theme, "naladchik", false, "instruction-format");
            view.InteractiveInstructionsCheck.IsChecked = true;
            Assert.True(cfg.InteractiveInstructions());
            RenderSettingsMenu(view, theme, "naladchik", false, "instruction-format-on");
            view.InteractiveInstructionsCheck.IsChecked = false;
            Assert.False(cfg.InteractiveInstructions());
        });
    }

    [Fact]
    public void SettingsMenu_RoleChanges_CloseForbiddenTab_AndKeepDesignAccessible()
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetRole("naladchik");
            cfg.SetDesignExperimentEnabled(DesignExperiments.SettingsMenu.GroupedNavigation, true);
            var view = SettingsMenuTestView(db, cfg);
            view.ApplyRoleVisibility();
            view.TabBtnPrinting.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Visible, view.PrintingTab.Visibility);
            cfg.SetRole("programmer");
            view.ApplyRoleVisibility();
            var isBeta = AppIdentity.IsBeta;
            if (isBeta)
            {
                Assert.Equal(Visibility.Collapsed, view.PrintingTab.Visibility);
                Assert.Equal(Visibility.Visible, view.GeneralTab.Visibility);
                foreach (var forbidden in new[] { view.TabBtnLoader, view.TabBtnPrinting, view.TabBtnModeration })
                {
                    Assert.Equal(Visibility.Collapsed, forbidden.Visibility);
                    forbidden.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(Visibility.Visible, view.GeneralTab.Visibility);
                }
                // Внешний вход для самоснимков тоже не открывает скрытый Лоадер.
                view.ShowTabForSnapshot("loader");
                Assert.Equal(Visibility.Collapsed, view.LoaderTab.Visibility);
                view.ShowTabForSnapshot("design");
                foreach (var role in new[] { "administrator", "superadmin", "naladchik", "programmer" })
                {
                    cfg.SetRole(role);
                    view.ApplyRoleVisibility();
                    Assert.Equal(Visibility.Visible, view.DesignTab.Visibility);
                    Assert.Equal("Active", view.TabBtnDesign.Tag);
                    AssertSettingsMenuGroups(view, role);
                }
                cfg.SetRole("administrator");
                view.ApplyRoleVisibility();
                view.TabBtnConnections.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Visible, view.ConnectionsTab.Visibility);
                Assert.Equal(Visibility.Collapsed, view.DesignTab.Visibility);
                view.TabBtnGeneral.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Null(view.TabBtnConnections.Tag);
                Assert.Equal(Visibility.Collapsed, view.ConnectionsTab.Visibility);
            }
            else Assert.Equal(Visibility.Visible, view.PrintingTab.Visibility);
            Render(view);
        });
    }

    [Fact]
    public void SettingsMenu_NetworkStaysInSettings_AndCountKeepsIcon()
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetRole("administrator");
            var host = new SilentHost();
            var view = SettingsMenuTestView(db, cfg, host);
            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            try
            {
                cfg.SetDesignExperimentEnabled(DesignExperiments.SettingsMenu.GroupedNavigation, true);
                view.TabBtnNetwork.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Null(host.LastNavigatedPage);
                Assert.IsType<NetworkSyncView>(view.NetworkTab.Content);
                Assert.Equal(Visibility.Visible, view.NetworkTab.Visibility);
                Assert.Equal(Visibility.Collapsed, view.GeneralTab.Visibility);
                Assert.Equal("Active", view.TabBtnNetwork.Tag);
                var group = db.GetAllEquipmentGroups().First();
                var subtype = db.GetSubtypesForGroup(group.Id!.Value).First();
                var controller = db.GetAllControllerModels().First();
                db.AddFwVersion(new FwVersionRecord
                {
                    SubtypeId = subtype.Id!.Value, ControllerId = controller.Id!.Value,
                    VersionRaw = "menu-test", Filename = "test.psl", Released = false,
                });
                // Тот же обновляющийся счётчик, что при обновлении списка прошивок.
                typeof(SettingsView).GetMethod("UpdateModerationCount", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(view, null);
                var isBeta = AppIdentity.IsBeta;
                if (isBeta)
                {
                    var content = Assert.IsType<Grid>(view.TabBtnModeration.Content);
                    Assert.Single(content.Children.OfType<System.Windows.Shapes.Path>());
                    Assert.Equal("Модерация (1)", Assert.Single(content.Children.OfType<TextBlock>()).Text);
                    Assert.Equal(Visibility.Collapsed, view.GeneralTab.Visibility);
                }
                cfg.SetDesignExperimentEnabled(DesignExperiments.SettingsMenu.GroupedNavigation, false);
                Assert.Equal("Модерация (1)", view.TabBtnModeration.Content);
                host.Navigate("sentinel");
                view.TabBtnNetwork.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("sentinel", host.LastNavigatedPage);
                Assert.Equal(Visibility.Visible, view.NetworkTab.Visibility);
                view.TabBtnGeneral.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Visible, view.GeneralTab.Visibility);
                Assert.Equal(Visibility.Collapsed, view.NetworkTab.Visibility);
                var changedRoot = Path.Combine(Path.GetTempPath(), "network-settings-new-root");
                cfg.SetRootPath(changedRoot);
                view.TabBtnNetwork.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(changedRoot, Assert.IsType<NetworkSyncView>(view.NetworkTab.Content).RootPathInput.Text);
                cfg.SetDesignExperimentEnabled(DesignExperiments.SettingsMenu.GroupedNavigation, true);
                if (isBeta)
                    Assert.Equal("Модерация (1)", Assert.Single(Assert.IsType<Grid>(view.TabBtnModeration.Content).Children.OfType<TextBlock>()).Text);
                Render(view);
            }
            finally { view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); }
        });
    }

    [Fact]
    public void SettingsMenu_Lifecycle_RechecksFlag_AndUnsubscribesWhileUnloaded()
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetRole("programmer");
            var view = SettingsMenuTestView(db, cfg);
            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            var before = SettingsMenuAppearance(view);
            cfg.SetDesignExperimentEnabled(DesignExperiments.SettingsMenu.GroupedNavigation, true);
            Assert.Equal(before, SettingsMenuAppearance(view));
            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            try
            {
                Assert.Equal(AppIdentity.IsBeta ? Visibility.Collapsed : Visibility.Visible, view.TabBtnPrinting.Visibility);
                cfg.SetDesignExperimentEnabled(DesignExperiments.SettingsMenu.GroupedNavigation, false);
                Assert.Equal(Visibility.Visible, view.TabBtnPrinting.Visibility);
                Assert.Equal(224, view.TabBarScroll.Width);
            }
            finally { view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); }
        });
    }
}
