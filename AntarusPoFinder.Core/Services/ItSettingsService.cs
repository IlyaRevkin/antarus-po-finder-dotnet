namespace AntarusPoFinder.Core.Services;

/// <summary>Все действия раздела проверяют текущую роль заново: видимость кнопки не даёт полномочий.</summary>
public sealed class ItSettingsService(ConfigService config, BridgeConnectionProbe? probe = null,
    Func<string, bool>? directoryExists = null, TimeSpan? diagnosticsTimeout = null)
{
    private readonly BridgeConnectionProbe _probe = probe ?? new();
    private readonly Func<string, bool> _directoryExists = directoryExists ?? Directory.Exists;
    private Task<bool>? _availability;
    private string? _availabilityRoot;

    public static bool CanAccess(string? role) => AppSessions.IsSuperAdmin(role);

    private void DemandAccess()
    {
        if (!CanAccess(config.CurrentRole()))
            throw new UnauthorizedAccessException("Раздел «ИТ» доступен только супер-администратору.");
    }

    public BridgeSettings LoadSettings()
    {
        DemandAccess();
        return config.ReadBridgeSettings();
    }

    public void SaveSettings(BridgeSettings settings)
    {
        DemandAccess();
        config.WriteBridgeSettings(settings);
    }

    public async Task<BridgeProbeResult> CheckConnectionAsync(BridgeSettings settings, CancellationToken token = default)
    {
        DemandAccess();
        var result = await _probe.CheckAsync(settings, token);
        DemandAccess();
        return result;
    }

    public async Task<SharedDataDiagnostics> ReadDiagnosticsAsync(CancellationToken token = default)
    {
        DemandAccess();
        var source = config.SharedDataSource();
        var stamps = config.SharedDataLastAccess(source);
        if (_availability is null || _availability.IsCompleted || _availabilityRoot != source.RootPath)
        {
            _availabilityRoot = source.RootPath;
            _availability = Task.Run(() => _directoryExists(source.RootPath));
        }
        bool? available = null;
        string message;
        try
        {
            // SMB-вызов нельзя надёжно прервать; повторная кнопка использует ту же незавершённую
            // задачу, чтобы недоступная шара не породила очередь зависших фоновых потоков.
            available = await _availability.WaitAsync(diagnosticsTimeout ?? BridgeConnectionProbe.DefaultTimeout, token);
            message = available.Value ? "Папка существует. Права записи этим не проверяются."
                : "Папка недоступна или не существует. Проверьте сеть и путь обмена.";
        }
        catch (TimeoutException) { message = "Проверка папки не завершилась за отведённое время. Сетевой диск не отвечает."; }
        catch (OperationCanceledException) { message = "Проверка отменена."; }
        catch (Exception) { message = "Не удалось проверить папку. Проверьте сеть и права доступа."; }
        DemandAccess();
        return new SharedDataDiagnostics(source, available, message, stamps.ReadAt, stamps.WriteAt);
    }
}
