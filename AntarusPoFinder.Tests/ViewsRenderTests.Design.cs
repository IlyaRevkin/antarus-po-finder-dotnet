using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AntarusPoFinder.App;
using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    [Theory]
    [InlineData("superadmin")]
    [InlineData("administrator")]
    [InlineData("programmer")]
    [InlineData("naladchik")]
    public void DesignTab_IsBetaOnly_ForEveryRole_AndSwitchesNormally(string role)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var config = new ConfigService(db);
            config.SetRole(role);
            var services = new AppServices(db, config, new HierarchyService(db));
            var view = new SettingsView(services, new SilentHost());
            view.ApplyRoleVisibility();
            var isBeta = AppIdentity.IsBeta;
            Assert.Equal(isBeta ? Visibility.Visible : Visibility.Collapsed, view.TabBtnDesign.Visibility);
            Assert.Empty(view.TabsMissingFromSidebar());
            view.TabBtnDesign.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (isBeta)
            {
                Assert.Equal(Visibility.Visible, view.DesignTab.Visibility);
                Assert.Equal(Visibility.Collapsed, view.GeneralTab.Visibility);
                Render(view);
                var content = Assert.IsType<DesignExperimentsView>(view.DesignTab.Content);
                Assert.Equal(DesignExperiments.Groups.Count, content.ExperimentGroups.Items.Count);
                view.ApplyRoleVisibility();
                Assert.Equal(Visibility.Visible, view.DesignTab.Visibility);
                view.TabBtnGeneral.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Collapsed, view.DesignTab.Visibility);
                Assert.Equal(Visibility.Visible, view.GeneralTab.Visibility);
            }
            else
            {
                Assert.Equal(Visibility.Collapsed, view.DesignTab.Visibility);
                Assert.Null(view.DesignTab.Content);
                Assert.Equal(Visibility.Visible, view.GeneralTab.Visibility);
            }
        });
    }

    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public void DesignExperiments_BuildsAllRows_AndAppliesPreviewImmediately(string theme)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var config = new ConfigService(db);
            var resources = new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/AntarusPoFinder.App;component/Themes/{theme}.xaml"),
            };
            var view = new DesignExperimentsView(config);
            view.Resources.MergedDictionaries.Add(resources);
            // События жизненного цикла проверяем без показа окна и запуска фоновых служб настроек.
            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            try
            {
                Render(view);
                var groups = view.ExperimentGroups.Items.Cast<DesignExperimentOptionsGroup>().ToArray();
                Assert.Equal(DesignExperiments.Groups.Select(x => x.Name), groups.Select(x => x.Name));
                var checkboxes = DesignDescendants(view).OfType<CheckBox>().ToArray();
                Assert.Equal(DesignExperiments.All.Count, checkboxes.Length);
                foreach (var experiment in DesignExperiments.All)
                    Assert.Contains(checkboxes, checkbox => Equals(checkbox.Tag, experiment.Key));

                var demo = DesignExperiments.FirmwareCard.CompactPreview;
                var toggle = checkboxes.Single(checkbox => Equals(checkbox.Tag, demo.Key));
                Assert.False(toggle.IsChecked);
                var originalPadding = view.PreviewCard.Padding;
                toggle.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
                Assert.True(config.DesignExperimentEnabled(demo));
                Assert.True(view.PreviewCard.Padding.Left < originalPadding.Left);
                Render(view);
                config.SetDesignExperimentEnabled(demo, false);
                Assert.False(toggle.IsChecked);
                Assert.Equal(originalPadding, view.PreviewCard.Padding);
                Render(view);
            }
            finally { view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); }

            // Повторный заход перечитывает флаг, изменённый пока вкладка была выгружена.
            config.SetDesignExperimentEnabled(DesignExperiments.FirmwareCard.CompactPreview, true);
            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            Assert.Equal(new Thickness(8), view.PreviewCard.Padding);
            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        });
    }

    private static IEnumerable<DependencyObject> DesignDescendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in DesignDescendants(child)) yield return descendant;
        }
    }
}
