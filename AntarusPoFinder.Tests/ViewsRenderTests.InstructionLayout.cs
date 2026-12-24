using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Linq;
using System.Windows.Media.Imaging;
using AntarusPoFinder.App;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public void InstructionLayout_RendersWithTopApps(string theme)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetRole("naladchik");
            cfg.Set("theme", theme);
            cfg.SetDesignExperimentEnabled(DesignExperiments.SidebarMenu.Collapsible, true);
            cfg.SetDesignExperimentEnabled(DesignExperiments.SettingsMenu.GroupedNavigation, true);
            var services = new AppServices(db, cfg, new HierarchyService(db));
            var previousTheme = ThemeManager.Current;
            var window = SidebarWindow(services, out var vm);
            window.Width = 1100;
            window.Height = 720;
            foreach (var name in new[] { "ATM", "FMR", "TV7", "MbPoll", "Loader", "Meterus", "Диспетчер", "Центр управления" })
                vm.QuickApps.Add(new QuickAppItem(name, file.Path + ".exe"));
            vm.QuickAppsTopVisible = vm.QuickAppsTopShowLabels = true;
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            try
            {
                ThemeManager.Apply(theme);
                void Save(string name, RenderTargetBitmap bitmap)
                {
                    var path = Environment.GetEnvironmentVariable("ANTARUS_INSTRUCTION_RENDER_DIR");
                    if (string.IsNullOrEmpty(path)) return;
                    Directory.CreateDirectory(path);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = File.Create(Path.Combine(path, $"{theme}-{name}.png"));
                    encoder.Save(stream);
                }
                Save("expanded", RenderSidebarWindow(window));
                Assert.Equal(0, window.QuickAppsTopScroll.ScrollableWidth);
                Assert.InRange(window.ExperimentSidebarHeader.ActualHeight, 1, 85);
                // Ширина задана в XAML как 22, но ActualWidth сравнивать точно нельзя: при
                // масштабе экрана 125 % WPF округляет 22 DIP до целых 28 пикселей и возвращает
                // обратно 22,4. Проверяем то, ради чего проверка и стоит, — что кнопка осталась
                // значком и её не растянуло содержимым.
                Assert.InRange(window.ExperimentRoleSwitchButton.ActualWidth, 21.5, 23);
                vm.ToggleSidebarCommand.Execute(null);
                Save("compact", RenderSidebarWindow(window));
                Assert.InRange(window.ExperimentSidebarHeader.ActualWidth, 63, 65);
                Assert.InRange(window.ExperimentSidebarHeader.ActualHeight, 1, 85);
                for (int i = 0; i < 20; i++)
                    vm.QuickApps.Add(new QuickAppItem($"Программа {i}", file.Path + ".exe"));
                RenderSidebarWindow(window);
                var scroll = window.QuickAppsTopScroll;
                Assert.True(scroll.ScrollableWidth > 0);
                scroll.ScrollToRightEnd();
                Save("overflow", RenderSidebarWindow(window));
                Assert.Equal(scroll.ScrollableWidth, scroll.HorizontalOffset);
                Assert.InRange(window.ExperimentSidebarHeader.ActualHeight, 1, 85);

                void Render(string name, FrameworkElement root)
                {
                    root.Measure(new Size(1080, 620));
                    root.Arrange(new Rect(0, 0, 1080, 620));
                    root.UpdateLayout();
                    var bitmap = new RenderTargetBitmap(1080, 620, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    bitmap.Render(root);
                    Save(name, bitmap);
                }
                var draft = InstructionQueueView.CreateLocalDraft(null);
                Assert.Equal("Черновик инструкции без привязки к прошивке", draft.Title);
                Render("draft", (FrameworkElement)draft.Content);
                var queue = new InstructionQueueView(services, new SilentHost());
                var queueHost = new Window { Content = queue };
                Render("queue", queue);
                var controller = new ControllerConfigurationWindow(null, []);
                Render("controller", (FrameworkElement)controller.Content);
                var tabs = Assert.Single(((DockPanel)controller.Content).Children.OfType<TabControl>());
                void CheckTheme()
                {
                    foreach (Control control in new Control[] { draft, queue, controller })
                    {
                        Assert.Same(control.FindResource("BgBrush"), control.Background);
                        Assert.Same(control.FindResource("TextBrush"), control.Foreground);
                    }
                    Assert.Same(queueHost.FindResource("BgBrush"), queueHost.Background);
                    Assert.Same(queueHost.FindResource("TextBrush"), queueHost.Foreground);
                    Assert.Same(tabs.FindResource("BorderBrush2"), tabs.BorderBrush);
                    Assert.Same(tabs.FindResource("TextOnAccentBrush"), ((TabItem)tabs.SelectedItem).Foreground);
                }
                CheckTheme();
                ThemeManager.Apply(theme == "light" ? "dark" : "light");
                CheckTheme();
                queueHost.Content = null;
            }
            finally
            {
                window.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                ThemeManager.Apply(previousTheme);
            }
        });
    }
}
