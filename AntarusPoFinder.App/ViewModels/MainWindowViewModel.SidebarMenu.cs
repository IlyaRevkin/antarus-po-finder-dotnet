using System.Windows;
using System.Windows.Threading;
using AntarusPoFinder.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AntarusPoFinder.App.ViewModels;

public partial class MainWindowViewModel
{
    private readonly Dispatcher _sidebarDispatcher = Dispatcher.CurrentDispatcher;
    private bool _sidebarSubscribed;
    private bool _sidebarCollapsedPreference;
    [ObservableProperty] private bool _sidebarExperimentEnabled;

    public bool IsSidebarCompact => SidebarExperimentEnabled && _sidebarCollapsedPreference;
    public GridLength SidebarWidth => new(IsSidebarCompact ? 64 : SidebarExperimentEnabled ? 240 : 215);
    public NavItem SidebarToggleItem => IsSidebarCompact ? ExpandMenuItem : CollapseMenuItem;
    private static NavItem CollapseMenuItem { get; } = new("collapse", "Свернуть меню");
    private static NavItem ExpandMenuItem { get; } = new("expand", "Развернуть меню");
    public NavItem StickersMenuItem { get; } = new("stickers", "Наклейки");
    public NavItem PassportMenuItem { get; } = new("passport", "Сформировать паспорт");
    public NavItem OnboardingMenuItem { get; } = new("onboarding", "Обучение");

    public void StartSidebarExperimentUpdates()
    {
        if (!_sidebarSubscribed)
        {
            _services.Cfg.DesignExperimentChanged += SidebarExperimentChanged;
            _sidebarSubscribed = true;
        }
        RefreshSidebarExperiment();
    }

    public void StopSidebarExperimentUpdates()
    {
        _services.Cfg.DesignExperimentChanged -= SidebarExperimentChanged;
        _sidebarSubscribed = false;
    }

    private void SidebarExperimentChanged(object? sender, DesignExperimentChangedEventArgs args)
    {
        if (args.Experiment != DesignExperiments.SidebarMenu.Collapsible) return;
        if (_sidebarDispatcher.CheckAccess()) RefreshSidebarExperiment();
        else _sidebarDispatcher.BeginInvoke(() =>
        {
            if (_sidebarSubscribed) RefreshSidebarExperiment();
        });
    }

    private void RefreshSidebarExperiment()
    {
        SidebarExperimentEnabled = _services.Cfg.UseDesignExperiment(DesignExperiments.SidebarMenu.Collapsible);
        RefreshSidebarRoleVisibility();
        NotifySidebarLayout();
    }

    private void RefreshSidebarRoleVisibility()
    {
        foreach (var item in NavItems)
            item.IsVisible = RolesConfig.ShowSidebarPage(CurrentRole, item.PageId, SidebarExperimentEnabled);
        OnPropertyChanged(nameof(SetupToolsVisible));
        RecomputeSectionBadges();
    }

    private void NotifySidebarLayout()
    {
        OnPropertyChanged(nameof(IsSidebarCompact));
        OnPropertyChanged(nameof(SidebarWidth));
        OnPropertyChanged(nameof(SidebarToggleItem));
    }

    [RelayCommand]
    private void ToggleSidebar()
    {
        if (!SidebarExperimentEnabled) return;
        var collapsed = !_sidebarCollapsedPreference;
        _services.Cfg.SetSidebarMenuCollapsed(collapsed);
        _sidebarCollapsedPreference = collapsed;
        NotifySidebarLayout();
    }
}
