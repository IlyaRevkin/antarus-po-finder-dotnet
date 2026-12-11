using System.Windows;
using System.Windows.Controls;
using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

public partial class DesignExperimentsView : UserControl
{
    private readonly ConfigService _config;
    private readonly DesignExperimentOption[] _options;

    public DesignExperimentsView(ConfigService config)
    {
        InitializeComponent();
        _config = config;
        var groups = DesignExperiments.Groups.Select(group => new DesignExperimentOptionsGroup(group.Name,
            group.Experiments.Select(experiment => new DesignExperimentOption(config, experiment, UpdatePreview)).ToArray())).ToArray();
        _options = groups.SelectMany(group => group.Experiments).ToArray();
        ExperimentGroups.ItemsSource = groups;
        UpdatePreview();
        Loaded += (_, _) =>
        {
            _config.DesignExperimentChanged -= OnExperimentChanged;
            _config.DesignExperimentChanged += OnExperimentChanged;
            Refresh();
        };
        Unloaded += (_, _) => _config.DesignExperimentChanged -= OnExperimentChanged;
    }

    private void OnExperimentChanged(object? sender, DesignExperimentChangedEventArgs e)
    {
        if (Dispatcher.CheckAccess()) Refresh();
        else Dispatcher.InvokeAsync(Refresh);
    }

    private void Refresh()
    {
        foreach (var option in _options) option.Refresh();
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        // Только учебный образец: поверхности следующих задач пока не затрагиваем.
        var compact = _config.DesignExperimentEnabled(DesignExperiments.FirmwareCard.CompactPreview);
        PreviewCard.Padding = new Thickness(compact ? 8 : 20);
        PreviewDetails.Margin = new Thickness(0, compact ? 4 : 12, 0, 0);
    }
}
