using System.ComponentModel;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.ViewModels;

public sealed class DesignExperimentOption(ConfigService config, DesignExperiment experiment, Action changed)
    : INotifyPropertyChanged
{
    public DesignExperiment Experiment { get; } = experiment;
    public bool IsEnabled
    {
        get => config.DesignExperimentEnabled(Experiment);
        set
        {
            if (value == IsEnabled) return;
            config.SetDesignExperimentEnabled(Experiment, value);
            Refresh();
            changed();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
}

public sealed record DesignExperimentOptionsGroup(string Name, IReadOnlyList<DesignExperimentOption> Experiments)
{
    public bool IsEmpty => Experiments.Count == 0;
}
