namespace AntarusPoFinder.Core.Services;

/// <summary>Действия карточки определяются файлами именно этой версии. Возможность Loader собрать
/// PSL не означает, что опубликована проверенная сборка: один исходник нужно открыть в SMLogix.</summary>
public readonly record struct FirmwareCardActions(bool ShowLoad, bool ShowOpen)
{
    public static FirmwareCardActions Decide(bool hasLfs, bool hasPsl, bool hasPlcFile,
        bool supportsLoader, bool scanPending = false)
    {
        if (scanPending) return default;
        var load = hasLfs && supportsLoader;
        return new(load, !load && (hasPsl || hasLfs || hasPlcFile));
    }
}
