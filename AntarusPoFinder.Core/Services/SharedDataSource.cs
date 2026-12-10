using System.Text.Json;

namespace AntarusPoFinder.Core.Services;

public enum SharedDataSourceKind { FileShare, Bridge }

/// <summary>Источник общих данных отделён от строки пути, чтобы будущий мост не притворялся диском.</summary>
public abstract record SharedDataSource(SharedDataSourceKind Kind)
{
    public ISyncTransport CreateConfigTransport() => this switch
    {
        FileShareDataSource folder => new FileShareTransport(folder.RootPath),
        // Пока нет согласованного протокола, наличие реквизитов не должно включать обмен через мост.
        BridgeDataSource => throw new NotSupportedException("Обмен данными через мост ещё не реализован."),
        _ => throw new NotSupportedException("Неизвестный источник общих данных."),
    };
}

public sealed record FileShareDataSource(string RootPath) : SharedDataSource(SharedDataSourceKind.FileShare);

// Для моста пока существует только адрес назначения: протокол и операции обмена ещё не согласованы.
public sealed record BridgeDataSource(BridgeEndpoint Endpoint) : SharedDataSource(SharedDataSourceKind.Bridge);

public sealed record SharedDataDiagnostics(FileShareDataSource Source, bool? Available, string Message,
    DateTimeOffset? LastReadAt, DateTimeOffset? LastWriteAt);

public partial class ConfigService
{
    public const string SharedDataActivityKey = "shared_data_activity";

    private sealed record Activity(string ReadRoot, DateTimeOffset? ReadAt, string WriteRoot, DateTimeOffset? WriteAt);

    private Activity ReadActivity()
    {
        try { return JsonSerializer.Deserialize<Activity>(Get(SharedDataActivityKey)) ?? new("", null, "", null); }
        catch (JsonException) { return new("", null, "", null); }
    }

    public (DateTimeOffset? ReadAt, DateTimeOffset? WriteAt) SharedDataLastAccess(FileShareDataSource source)
    {
        var activity = ReadActivity();
        return (SameRoot(activity.ReadRoot, source.RootPath) ? activity.ReadAt : null,
            SameRoot(activity.WriteRoot, source.RootPath) ? activity.WriteAt : null);
    }

    private static bool SameRoot(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Только факт успешного I/O общего конфига, а не время снимка или нажатия кнопки.</summary>
    public void RecordSharedDataAccess(FileShareDataSource source, bool write)
    {
        try
        {
            var activity = ReadActivity();
            var now = DateTimeOffset.UtcNow;
            activity = write ? activity with { WriteRoot = source.RootPath, WriteAt = now }
                : activity with { ReadRoot = source.RootPath, ReadAt = now };
            Set(SharedDataActivityKey, JsonSerializer.Serialize(activity));
        }
        catch
        {
            // Сбой местной диагностики не должен отменять уже состоявшийся обмен с сетевой папкой.
        }
    }
}
