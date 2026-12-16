using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

public partial class SettingsView
{
    private sealed record SettingsSearchTarget(SettingsMenuItem Tab, FrameworkElement Element);

    private SettingsSearchIndex? _settingsSearchIndex;
    private readonly Dictionary<string, SettingsSearchTarget> _settingsSearchTargets = new();
    private readonly DispatcherTimer _settingsSearchHighlightTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private SettingsSearchHighlight? _settingsSearchHighlight;
    private AdornerLayer? _settingsSearchHighlightLayer;
    private int _settingsSearchNavigationVersion;

    private void InitializeSettingsSearch()
    {
        _settingsSearchHighlightTimer.Tick += (_, _) => ClearSettingsSearchHighlight();
        Unloaded += (_, _) =>
        {
            ClearSettingsSearchHighlight();
            SettingsSearchResultsPanel.Visibility = Visibility.Collapsed;
        };
    }

    // Shared with Tab_Click. Keep its legacy access rules; search additionally excludes every
    // hidden menu button, including role restrictions and entries replaced by other navigation.
    private bool CanOpenSettingsTab(Button button) =>
        (!GroupedSettingsMenu || button.Visibility == Visibility.Visible)
        && (button != TabBtnIt || ItSettingsService.CanAccess(_services.Cfg.CurrentRole()))
        && (button != TabBtnRemoteAccess || AppSessions.IsSuperAdmin(_services.Cfg.CurrentRole()));

    private bool CanSearchSettingsTab(SettingsMenuItem tab) =>
        tab.Button.Visibility == Visibility.Visible && CanOpenSettingsTab(tab.Button);

    private void EnsureSettingsSearchIndex()
    {
        if (_settingsSearchIndex is not null) return;
        var entries = new List<SettingsSearchEntry>();
        foreach (var tab in _settingsMenuItems)
        {
            if (tab.Panel is null) continue;
            // Even an uninstantiated service page can be reached by its existing menu title.
            AddCaption(tab.Panel, tab.Label, "tab");
            Collect(tab.Panel, "root");

            void AddCaption(FrameworkElement element, string caption, string path)
            {
                if (string.IsNullOrWhiteSpace(caption)) return;
                var id = $"{tab.Button.Name}/{path}";
                entries.Add(new SettingsSearchEntry(id, tab.Button.Name, tab.Label, caption.Trim()));
                _settingsSearchTargets.Add(id, new SettingsSearchTarget(tab, element));
            }

            void Collect(DependencyObject node, string path)
            {
                // Logical children only: no control templates, field contents, dropdown choices,
                // user data rows, or materialization of collapsed/lazy pages.
                if (node is ItemsControl or TextBox or PasswordBox) return;
                if (node is TextBlock text)
                {
                    if (!BindingOperations.IsDataBound(text, TextBlock.TextProperty))
                        AddCaption(text, text.Text, path);
                    return;
                }
                if (node is ContentControl { Content: string caption } control
                    && !BindingOperations.IsDataBound(control, ContentControl.ContentProperty))
                    AddCaption(control, caption, path);

                var index = 0;
                foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                    Collect(child, $"{path}/{index++}");
            }
        }
        _settingsSearchIndex = new SettingsSearchIndex(entries);
    }

    private static bool IsSettingsSearchTargetVisible(SettingsSearchTarget target)
    {
        // IsVisible would reject every inactive tab. Ignore only the tab root; all restrictions
        // inside it (admin cards, beta-only sections, etc.) still apply, using their current state.
        for (DependencyObject? node = target.Element; node is not null; node = LogicalTreeHelper.GetParent(node))
        {
            if (node == target.Tab.Panel) return true;
            if (node is UIElement { Visibility: not Visibility.Visible }) return false;
        }
        return false;
    }

    private void SettingsSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        // TextChanged can be raised while InitializeComponent is still creating named elements.
        if (_settingsMenuItems is null || SettingsSearchResultsPanel is null) return;
        UpdateSettingsSearch();
    }

    private void RefreshSettingsSearchIfOpen()
    {
        if (SettingsSearchResultsPanel.Visibility == Visibility.Visible) UpdateSettingsSearch();
    }

    private void UpdateSettingsSearch()
    {
        if (string.IsNullOrWhiteSpace(SettingsSearchInput.Text))
        {
            SettingsSearchResultsPanel.Visibility = Visibility.Collapsed;
            SettingsSearchResults.ItemsSource = null;
            return;
        }

        EnsureSettingsSearchIndex();
        var allowed = _settingsMenuItems.Where(CanSearchSettingsTab).Select(tab => tab.Button.Name).ToHashSet();
        var results = _settingsSearchIndex!.Search(SettingsSearchInput.Text, allowed.Contains)
            .Where(entry => IsSettingsSearchTargetVisible(_settingsSearchTargets[entry.Id]))
            // The tab's own heading and menu title often coincide; show just one such row.
            .DistinctBy(entry => (entry.TabId, entry.Caption)).ToArray();
        SettingsSearchResults.ItemsSource = results;
        SettingsSearchResults.SelectedIndex = -1;
        SettingsSearchResults.Visibility = results.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SettingsSearchEmpty.Visibility = results.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SettingsSearchResultsPanel.Visibility = Visibility.Visible;
    }

    private void SettingsSearch_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SettingsSearchResultsPanel.Visibility = Visibility.Collapsed;
            SettingsSearchInput.Focus();
            e.Handled = true;
        }
        else if (e.Key is Key.Down or Key.Up)
        {
            if (SettingsSearchResultsPanel.Visibility != Visibility.Visible) UpdateSettingsSearch();
            var count = SettingsSearchResults.Items.Count;
            if (count > 0)
            {
                var index = SettingsSearchResults.SelectedIndex;
                SettingsSearchResults.SelectedIndex = index < 0 ? (e.Key == Key.Down ? 0 : count - 1)
                    : Math.Clamp(index + (e.Key == Key.Down ? 1 : -1), 0, count - 1);
                SettingsSearchResults.ScrollIntoView(SettingsSearchResults.SelectedItem);
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && SettingsSearchResultsPanel.Visibility == Visibility.Visible)
        {
            if ((SettingsSearchResults.SelectedItem ?? SettingsSearchResults.Items.Cast<object>().FirstOrDefault())
                is SettingsSearchEntry entry) ActivateSettingsSearchResult(entry);
            e.Handled = true;
        }
    }

    private void SettingsSearchResults_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(SettingsSearchResults, source) is ListBoxItem { Content: SettingsSearchEntry entry })
        {
            ActivateSettingsSearchResult(entry);
            e.Handled = true;
        }
    }

    private void ActivateSettingsSearchResult(SettingsSearchEntry entry)
    {
        var target = _settingsSearchTargets[entry.Id];
        if (!CanSearchSettingsTab(target.Tab) || !IsSettingsSearchTargetVisible(target))
        {
            UpdateSettingsSearch();
            return;
        }
        Tab_Click(target.Tab.Button, new RoutedEventArgs());
        SettingsSearchInput.Focus();
        var version = _settingsSearchNavigationVersion;
        // The formerly collapsed panel must be laid out before BringIntoView calculates its offset.
        Dispatcher.InvokeAsync(() =>
        {
            if (version != _settingsSearchNavigationVersion || !CanSearchSettingsTab(target.Tab)
                || target.Tab.Panel?.Visibility != Visibility.Visible || !IsSettingsSearchTargetVisible(target)) return;
            UpdateLayout();
            // Leave room around a caption so the adjacent field is visible as well.
            target.Element.BringIntoView(new Rect(0, -12, target.Element.ActualWidth,
                Math.Min(target.Element.ActualHeight, 48) + 24));
            UpdateLayout();
            var layer = AdornerLayer.GetAdornerLayer(target.Element);
            if (layer is null) return;
            _settingsSearchHighlightLayer = layer;
            _settingsSearchHighlight = new SettingsSearchHighlight(target.Element);
            layer.Add(_settingsSearchHighlight);
            _settingsSearchHighlightTimer.Start();
        }, DispatcherPriority.Loaded);
    }

    private void ClearSettingsSearchHighlight()
    {
        _settingsSearchNavigationVersion++;
        _settingsSearchHighlightTimer.Stop();
        if (_settingsSearchHighlight is not null) _settingsSearchHighlightLayer?.Remove(_settingsSearchHighlight);
        _settingsSearchHighlight = null;
        _settingsSearchHighlightLayer = null;
    }

    private sealed class SettingsSearchHighlight : Adorner
    {
        private readonly Border _outline = new() { BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(3) };

        public SettingsSearchHighlight(UIElement element) : base(element)
        {
            IsHitTestVisible = false;
            _outline.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            AddVisualChild(_outline);
        }

        protected override int VisualChildrenCount => 1;
        protected override Visual GetVisualChild(int index) => _outline;
        protected override Size MeasureOverride(Size constraint)
        {
            _outline.Measure(AdornedElement.RenderSize);
            return AdornedElement.RenderSize;
        }
        protected override Size ArrangeOverride(Size finalSize)
        {
            _outline.Arrange(new Rect(finalSize));
            return finalSize;
        }
    }
}
