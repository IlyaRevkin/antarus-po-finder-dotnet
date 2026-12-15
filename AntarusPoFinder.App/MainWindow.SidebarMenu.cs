using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using AntarusPoFinder.App.ViewModels;

namespace AntarusPoFinder.App;

public partial class MainWindow
{
    // Настоящая разметка оболочки без старта сеанса, трея и фоновых служб в render-тестах.
    internal MainWindow(AppServices services, MainWindowViewModel viewModel)
    {
        _services = services;
        _vm = viewModel;
        InitializeComponent();
        DataContext = _vm;
        SettingsIconButton.Visibility = Visibility.Visible;
        SettingsNavButton.Visibility = Visibility.Collapsed;
    }

    private void SidebarMenu_Loaded(object sender, RoutedEventArgs e) => _vm.StartSidebarExperimentUpdates();
    private void SidebarMenu_Unloaded(object sender, RoutedEventArgs e)
    {
        _vm.StopSidebarExperimentUpdates();
        CloseSidebarFocusToolTip();
    }

    internal ToolTip? SidebarFocusToolTip { get; private set; }

    private void CloseSidebarFocusToolTip()
    {
        if (SidebarFocusToolTip is { } tooltip) tooltip.IsOpen = false;
        SidebarFocusToolTip = null;
    }

    internal FrameworkElement? ResolveSidebarRoute(string pageId)
    {
        Button? Find(DependencyObject parent)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is Button { IsVisible: true } button && Equals(button.CommandParameter, pageId)) return button;
                if (Find(child) is { } match) return match;
            }
            return null;
        }

        var target = Find(ExperimentSidebar);
        target?.BringIntoView();
        return target;
    }

    private Button? ExperimentButton(object source)
    {
        DependencyObject? current = source as DependencyObject;
        Button? button = null;
        while (current is not null)
        {
            button ??= current as Button;
            if (current == ExperimentSidebar || current == ExperimentSidebarHeader) return button;
            current = current switch
            {
                Visual or System.Windows.Media.Media3D.Visual3D => VisualTreeHelper.GetParent(current),
                FrameworkContentElement content => content.Parent,
                _ => null,
            };
        }
        return null;
    }

    private void SidebarMenu_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ExperimentButton(e.NewFocus) is { } button)
        {
            CloseSidebarFocusToolTip();
            // Отдельный popup на фокус: ToolTip в Setter стиля иначе разделяется всеми кнопками
            // и после клавиатуры может показываться мышью у предыдущего владельца.
            var tooltip = new ToolTip { PlacementTarget = button };
            tooltip.SetBinding(ContentControl.ContentProperty, new Binding(nameof(Button.ToolTip)) { Source = button });
            SidebarFocusToolTip = tooltip;
            tooltip.IsOpen = true;
        }
    }

    private void SidebarMenu_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ExperimentButton(e.OldFocus) is not null) CloseSidebarFocusToolTip();
    }
}
