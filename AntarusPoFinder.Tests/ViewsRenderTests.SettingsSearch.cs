using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    public static IEnumerable<object[]> SettingsSearchRenderCases()
    {
        foreach (var theme in new[] { "Dark", "Light" })
        foreach (var small in new[] { false, true })
        foreach (var grouped in new[] { false, true })
            yield return new object[] { theme, small, grouped };
    }

    [Theory]
    [MemberData(nameof(SettingsSearchRenderCases))]
    public void SettingsSearch_RendersListAndHighlight_AndNavigatesWithKeyboard(string theme, bool small, bool grouped)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetRole("administrator");
            cfg.SetDesignExperimentEnabled(DesignExperiments.SettingsMenu.GroupedNavigation, grouped);
            var view = SettingsMenuTestView(db, cfg);
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/AntarusPoFinder.App;component/Themes/{theme}.xaml"),
            });
            view.FontSize = small ? 17 : 13;
            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            try
            {
                var state = grouped ? "grouped" : "legacy";
                RenderSettingsMenu(view, theme, "search", small, $"{state}-empty");
                Assert.True(view.SettingsSearchInput.ActualHeight >= 34);
                Assert.Equal(Visibility.Collapsed, view.SettingsSearchResultsPanel.Visibility);
                Assert.Null(SearchField(view, "_settingsSearchIndex"));

                // A new caption in a collapsed XAML panel is indexed without opening that tab.
                var addedCaption = new TextBlock { Text = "Настройка из дерева для проверки переноса длинного названия настройки на несколько строк без обрезания списка результатов" };
                view.LoaderTab.Children.Add(addedCaption);
                view.LoaderExePathInput.Text = "private-input-value";
                view.SettingsSearchInput.Text = "настройк";
                var index = SearchField(view, "_settingsSearchIndex");
                Assert.NotNull(index);
                Assert.Contains(SearchResults(view), entry => entry.Caption == addedCaption.Text);
                Assert.Equal(Visibility.Collapsed, view.LoaderTab.Visibility);
                var resultPixels = RenderSettingsMenu(view, theme, "search", small, $"{state}-results");
                AssertSettingsSearchTextVisible(view, resultPixels, small ? 1100 : 1280);
                Assert.InRange(view.SettingsSearchResultsPanel.ActualHeight, 30, 260);
                var top = view.SettingsSearchResultsPanel.TranslatePoint(new Point(), view);
                Assert.True(top.Y + view.SettingsSearchResultsPanel.ActualHeight <= (small ? 720 : 800) - 24);
                Assert.True(view.SettingsSearchResults.ActualWidth > 200);
                // There must be a working viewport when results exceed the visible list height.
                var listScroll = FindVisualChild<ScrollViewer>(view.SettingsSearchResults);
                Assert.NotNull(listScroll);
                Assert.True(listScroll.ScrollableHeight > 0);

                PressSettingsSearchKey(view, Key.Down);
                Assert.Equal(0, view.SettingsSearchResults.SelectedIndex);
                PressSettingsSearchKey(view, Key.Down);
                Assert.Equal(1, view.SettingsSearchResults.SelectedIndex);
                PressSettingsSearchKey(view, Key.Up);
                Assert.Equal(0, view.SettingsSearchResults.SelectedIndex);
                PressSettingsSearchKey(view, Key.Escape);
                Assert.Equal(Visibility.Collapsed, view.SettingsSearchResultsPanel.Visibility);
                PressSettingsSearchKey(view, Key.Up);
                Assert.Equal(view.SettingsSearchResults.Items.Count - 1, view.SettingsSearchResults.SelectedIndex);

                view.SettingsSearchInput.Text = "private-input-value";
                Assert.Empty(SearchResults(view));
                Assert.Equal(Visibility.Visible, view.SettingsSearchEmpty.Visibility);
                RenderSettingsMenu(view, theme, "search", small, $"{state}-no-results");

                // This existing label is below the fold on a different tab, not a catalog fixture.
                view.TabBtnQuickApps.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                view.SettingsSearchInput.Text = "Множитель популярности:";
                var result = Assert.Single(SearchResults(view));
                Assert.Equal(view.TabBtnGeneral.Name, result.TabId);
                Assert.Same(index, SearchField(view, "_settingsSearchIndex"));
                PressSettingsSearchKey(view, Key.Enter);
                view.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(Visibility.Visible, view.GeneralTab.Visibility);
                Assert.Equal("Active", view.TabBtnGeneral.Tag);
                Assert.True(view.MainScrollViewer.VerticalOffset > 0);
                Assert.Equal(Visibility.Collapsed, view.SettingsSearchResultsPanel.Visibility);
                RenderSettingsMenu(view, theme, "search", small, $"{state}-highlight");
                var highlight = Assert.IsAssignableFrom<Adorner>(SearchField(view, "_settingsSearchHighlight"));
                Assert.True(highlight.AdornedElement.RenderSize.Height > 0);
                var location = highlight.AdornedElement.TranslatePoint(new Point(), view.MainScrollViewer);
                Assert.InRange(location.Y, -0.5, view.MainScrollViewer.ViewportHeight - highlight.AdornedElement.RenderSize.Height + 0.5);
                Assert.NotNull(AdornerLayer.GetAdornerLayer(highlight.AdornedElement));
                var outline = Assert.IsType<Border>(VisualTreeHelper.GetChild(highlight, 0));
                Assert.Equal(view.FindResource("AccentBrush"), outline.BorderBrush);
                var timer = Assert.IsType<DispatcherTimer>(SearchField(view, "_settingsSearchHighlightTimer"));
                Assert.True(timer.IsEnabled);
                Assert.Equal(TimeSpan.FromSeconds(4), timer.Interval);
                if (theme == "Light" && small && !grouped)
                {
                    var frame = new DispatcherFrame();
                    EventHandler expired = (_, _) => frame.Continue = false;
                    timer.Tick += expired;
                    Dispatcher.PushFrame(frame);
                    timer.Tick -= expired;
                    Assert.Null(SearchField(view, "_settingsSearchHighlight"));
                    Assert.False(timer.IsEnabled);
                }

                // An empty query must not switch tabs or discard form edits.
                view.SettingsSearchInput.Clear();
                Assert.Equal(Visibility.Visible, view.GeneralTab.Visibility);
                Assert.Equal("private-input-value", view.LoaderExePathInput.Text);
                view.TabBtnQuickApps.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Null(SearchField(view, "_settingsSearchHighlight"));
                Assert.False(timer.IsEnabled);
            }
            finally { view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SettingsSearch_ReusesIndexButRechecksRolesAndGroupedMenu(bool grouped)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetRole("superadmin");
            cfg.SetDesignExperimentEnabled(DesignExperiments.SettingsMenu.GroupedNavigation, grouped);
            var view = SettingsMenuTestView(db, cfg);
            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            try
            {
                view.SettingsSearchInput.Text = "ИТ";
                Assert.Contains(SearchResults(view), entry => entry.TabId == view.TabBtnIt.Name);
                var index = SearchField(view, "_settingsSearchIndex");
                foreach (var role in new[] { "administrator", "programmer", "naladchik", "superadmin" })
                {
                    cfg.SetRole(role);
                    view.ApplyRoleVisibility();
                    view.SettingsSearchInput.Text = "доступ";
                    Assert.Equal(role == "superadmin", SearchResults(view).Any(entry => entry.TabId == view.TabBtnRemoteAccess.Name));
                    view.SettingsSearchInput.Text = "ИТ";
                    Assert.Equal(role == "superadmin", SearchResults(view).Any(entry => entry.TabId == view.TabBtnIt.Name));
                    view.SettingsSearchInput.Text = "Лоадер";
                    // Лоадер и Печать прячутся у программиста ровно по включённому эксперименту
                    // группировки, а не по сборке: с 3.0.2 оформление выбирает человек, и в
                    // рабочей программе тоже (ConfigService.UseDesignExperiment, бета-замок снят).
                    Assert.Equal(!(grouped && role == "programmer"),
                        SearchResults(view).Any(entry => entry.TabId == view.TabBtnLoader.Name));
                    view.SettingsSearchInput.Text = "Почтовый сервер";
                    Assert.Equal(AppSessions.IsAdmin(role), SearchResults(view).Any());
                    Assert.Same(index, SearchField(view, "_settingsSearchIndex"));
                }

                // Permission changes must refresh an already open result list immediately.
                view.SettingsSearchInput.Text = "ИТ";
                cfg.SetRole("naladchik");
                view.ApplyRoleVisibility();
                Assert.DoesNotContain(SearchResults(view), entry => entry.TabId == view.TabBtnIt.Name);
                view.TabBtnIt.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                view.TabBtnRemoteAccess.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Collapsed, view.ItTab.Visibility);
                Assert.Equal(Visibility.Collapsed, view.RemoteAccessTab.Visibility);
            }
            finally { view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); }
        });
    }

    private static object? SearchField(SettingsView view, string name) => typeof(SettingsView)
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view);

    private static SettingsSearchEntry[] SearchResults(SettingsView view) => view.SettingsSearchResults.Items.Cast<SettingsSearchEntry>().ToArray();

    private static void AssertSettingsSearchTextVisible(SettingsView view, byte[] pixels, int width)
    {
        var topLeft = view.SettingsSearchInput.TranslatePoint(new Point(), view);
        var foreground = Assert.IsType<SolidColorBrush>(view.FindResource("TextBrush")).Color;
        var textRows = new List<int>();
        // Inspect the rendered page, excluding the field's border. Layout bounds alone cannot
        // detect clipping caused by the TextBox template and vertical padding in an Auto row.
        for (var y = (int)topLeft.Y + 3; y < topLeft.Y + view.SettingsSearchInput.ActualHeight - 3; y++)
        {
            var count = 0;
            for (var x = (int)topLeft.X + 4; x < topLeft.X + 250; x++)
            {
                var offset = (y * width + x) * 4;
                if (Math.Abs(pixels[offset] - foreground.B) + Math.Abs(pixels[offset + 1] - foreground.G)
                    + Math.Abs(pixels[offset + 2] - foreground.R) < 100) count++;
            }
            if (count >= 3) textRows.Add(y);
        }
        Assert.NotEmpty(textRows);
        Assert.True(textRows.Last() - textRows.First() >= 8, "Search query text is vertically clipped");
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T result) return result;
            if (FindVisualChild<T>(child) is { } descendant) return descendant;
        }
        return null;
    }

    private static void PressSettingsSearchKey(SettingsView view, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, new SettingsSearchPresentationSource(), 0, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
        view.SettingsSearchInput.RaiseEvent(args);
        Assert.True(args.Handled);
    }

    private sealed class SettingsSearchPresentationSource : PresentationSource
    {
        public override Visual RootVisual { get; set; } = null!;
        public override bool IsDisposed => false;
        protected override CompositionTarget GetCompositionTargetCore() => null!;
    }
}
