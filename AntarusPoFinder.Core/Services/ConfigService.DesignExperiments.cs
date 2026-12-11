using AntarusPoFinder.Core.Domain;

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

    /// <summary>Сохранённый личный выбор; доступен также тестам стабильной сборки.</summary>
    public bool DesignExperimentEnabled(DesignExperiment experiment) =>
        Get(RegisteredExperiment(experiment).Key).Equals("true", StringComparison.OrdinalIgnoreCase);

    /// <summary>Поверхности используют этот метод: в стабильной сборке новый вид всегда выключен.</summary>
    public bool UseDesignExperiment(DesignExperiment experiment) =>
        AppIdentity.IsBeta && DesignExperimentEnabled(experiment);

    public void SetDesignExperimentEnabled(DesignExperiment experiment, bool enabled) =>
        Set(RegisteredExperiment(experiment).Key, enabled ? "true" : "false");

    private static DesignExperiment RegisteredExperiment(DesignExperiment experiment) =>
        DesignExperiments.TryGet(experiment.Key, out var registered)
            ? registered
            : throw new ArgumentException("Эксперимент отсутствует в реестре.", nameof(experiment));
}
