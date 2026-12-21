namespace AntarusPoFinder.Core.Services;

public sealed class DesignExperimentChangedEventArgs(DesignExperiment experiment, bool enabled) : EventArgs
{
    public DesignExperiment Experiment { get; } = experiment;
    public bool Enabled { get; } = enabled;
}

public partial class ConfigService
{
    /// <summary>Событие после сохранения. Получатели обновляют живые поверхности в своём UI-потоке.
    /// Подписки снимаются при Unloaded/Dispose, чтобы кэш страниц не удерживал закрытые карточки.</summary>
    public event EventHandler<DesignExperimentChangedEventArgs>? DesignExperimentChanged;

    /// <summary>Личная настройка. Без явного включения действует прежнее оформление.</summary>
    public bool DesignExperimentEnabled(DesignExperiment experiment) =>
        Get(RegisteredExperiment(experiment).Key).Equals("true", StringComparison.OrdinalIgnoreCase);

    /// <summary>В обеих сборках оформление определяется личным выбором пользователя.</summary>
    public bool UseDesignExperiment(DesignExperiment experiment) =>
        DesignExperimentEnabled(experiment);

    public void SetDesignExperimentEnabled(DesignExperiment experiment, bool enabled) =>
        Set(RegisteredExperiment(experiment).Key, enabled ? "true" : "false");

    private static DesignExperiment RegisteredExperiment(DesignExperiment experiment) =>
        DesignExperiments.TryGet(experiment.Key, out var registered)
            ? registered
            : throw new ArgumentException("Эксперимент отсутствует в реестре.", nameof(experiment));
}
