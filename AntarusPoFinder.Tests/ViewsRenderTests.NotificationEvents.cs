using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    [Theory]
    [InlineData("Dark", "superadmin", false)]
    [InlineData("Light", "superadmin", true)]
    [InlineData("Dark", "naladchik", true)]
    [InlineData("Light", "naladchik", false)]
    public void NotificationEventPanel_RendersAndPersistsIndependentChannels(string theme, string role, bool grouped)
    {
        Ui.Run(() =>
        {
            using var temp = new TempDb();
            using var db = new Database(temp.Path);
            var cfg = new ConfigService(db);
            cfg.SetRole(role);
            cfg.SetDesignExperimentEnabled(DesignExperiments.SettingsMenu.GroupedNavigation, grouped);
            var view = SettingsMenuTestView(db, cfg);
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/AntarusPoFinder.App;component/Themes/{theme}.xaml"),
            });
            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            try
            {
                view.TabBtnEmail.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Visible, view.EmailTab.Visibility);
                var sections = view.NotificationCategoriesPanel.Children.OfType<Expander>().ToArray();
                Assert.Equal(NotificationCategoryInfo.Events.Select(e => e.Group).Distinct().Count(), sections.Length);
                var rows = sections.SelectMany(e => ((StackPanel)e.Content).Children.OfType<StackPanel>()).ToArray();
                Assert.Equal(NotificationCategoryInfo.All.Length, rows.Length);
                CheckBox Box(NotificationCategory category, string channel) => rows.Single(r => Equals(r.Tag, category))
                    .Children.OfType<WrapPanel>().Single().Children.OfType<CheckBox>().Single(b => Equals(b.Tag, channel));
                Box(NotificationCategory.PlcTransferCompleted, "show").IsChecked = false;
                Box(NotificationCategory.FirmwarePublished, "show").IsChecked = true;
                Box(NotificationCategory.FirmwarePublished, "personal").IsChecked = false;
                Box(NotificationCategory.PlcTransferCompleted, "personal").IsChecked = true;
                Assert.True(cfg.IsNotificationCategoryEnabled(NotificationCategory.FirmwarePublished));
                Assert.False(cfg.IsNotificationCategoryEnabled(NotificationCategory.PlcTransferCompleted));
                Assert.False(cfg.IsPersonalEmailEventEnabled(NotificationCategory.FirmwarePublished));
                Assert.True(cfg.IsPersonalEmailEventEnabled(NotificationCategory.PlcTransferCompleted));
                if (role == "superadmin")
                {
                    Box(NotificationCategory.FirmwarePublished, "email").IsChecked = true;
                    Box(NotificationCategory.PlcTransferCompleted, "email").IsChecked = false;
                    Assert.True(cfg.IsEmailEventEnabled(NotificationCategory.FirmwarePublished));
                    Assert.False(cfg.IsEmailEventEnabled(NotificationCategory.PlcTransferCompleted));
                }
                else Assert.All(rows, r => Assert.Equal(3, r.Children.OfType<WrapPanel>().Single().Children.Count));

                // Reopening never changes or reinitializes saved channel choices.
                typeof(SettingsView).GetMethod("LoadEmailTab", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(view, null);
                Assert.False(cfg.IsNotificationCategoryEnabled(NotificationCategory.PlcTransferCompleted));
                Assert.False(cfg.IsPersonalEmailEventEnabled(NotificationCategory.FirmwarePublished));
                // Render just the subscription surface too, to cover every row below the page fold.
                var panel = view.NotificationCategoriesPanel;
                panel.SetResourceReference(Panel.BackgroundProperty, "BgCardBrush");
                panel.Measure(new Size(650, double.PositiveInfinity));
                panel.Arrange(new Rect(0, 0, 650, panel.DesiredSize.Height));
                panel.UpdateLayout();
                var bitmap = new RenderTargetBitmap(650, (int)Math.Ceiling(panel.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(panel);
                Assert.True(bitmap.PixelHeight > 800);
                var output = Environment.GetEnvironmentVariable("NOTIFICATION_RENDER_DIR");
                if (!string.IsNullOrEmpty(output))
                {
                    System.IO.Directory.CreateDirectory(output);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = System.IO.File.Create(System.IO.Path.Combine(output, $"notifications-{theme}-{role}-{grouped}.png"));
                    encoder.Save(stream);
                }
            }
            finally { view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); }
        });
    }
}
