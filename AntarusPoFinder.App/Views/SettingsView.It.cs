using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

public partial class SettingsView
{
    private readonly ItSettingsService _itSettings;
    private CancellationTokenSource? _itChecks;

    private void CancelItChecks()
    {
        _itChecks?.Cancel();
        _itChecks?.Dispose();
        _itChecks = null;
    }

    private bool ItResultVisible(CancellationToken token) => !token.IsCancellationRequested &&
        ItSettingsService.CanAccess(_services.Cfg.CurrentRole()) && ItTab.Visibility == Visibility.Visible;

    private void LoadItTab()
    {
        if (!ItSettingsService.CanAccess(_services.Cfg.CurrentRole())) return;
        CancelItChecks();
        _itChecks = new CancellationTokenSource();
        var settings = _itSettings.LoadSettings();
        ItBridgeAddress.Text = settings.Address;
        ItBridgePort.Text = settings.Port.ToString();
        ItBridgeTls.IsChecked = settings.UseTls;
        ItBridgeUser.Text = settings.UserName;
        ItBridgePassword.Password = settings.Password;
        ItBridgeStatus.Text = "";
        ItBridgeCheck.IsEnabled = true;
        ItDiagnosticsRefresh.IsEnabled = true;
        _ = RefreshItDiagnosticsAsync(_itChecks.Token);
    }

    private BridgeSettings ReadItForm()
    {
        if (!int.TryParse(ItBridgePort.Text, out var port))
            throw new ArgumentException("Порт должен быть числом от 1 до 65535.");
        return new BridgeSettings
        {
            Address = ItBridgeAddress.Text,
            Port = port,
            UseTls = ItBridgeTls.IsChecked == true,
            UserName = ItBridgeUser.Text,
            Password = ItBridgePassword.Password,
        };
    }

    private void SaveItBridge_Click(object sender, RoutedEventArgs e)
    {
        if (!ItSettingsService.CanAccess(_services.Cfg.CurrentRole())) return;
        try
        {
            _itSettings.SaveSettings(ReadItForm());
            ItBridgeStatus.Text = "Настройки моста сохранены. Обмен продолжает работать через сетевую папку.";
        }
        catch (ArgumentException ex) { ItBridgeStatus.Text = ex.Message; }
        catch (UnauthorizedAccessException) { }
        catch (Exception) { ItBridgeStatus.Text = "Не удалось сохранить настройки моста в локальную базу."; }
    }

    private async void CheckItBridge_Click(object sender, RoutedEventArgs e)
    {
        if (!ItSettingsService.CanAccess(_services.Cfg.CurrentRole()) || _itChecks is null) return;
        var token = _itChecks.Token;
        ItBridgeCheck.IsEnabled = false;
        ItBridgeStatus.Text = "Проверяем связь…";
        try
        {
            var result = await _itSettings.CheckConnectionAsync(ReadItForm(), token);
            if (ItResultVisible(token))
                ItBridgeStatus.Text = $"{result.Message} Время: {result.ElapsedMilliseconds} мс.";
        }
        catch (ArgumentException ex) { if (ItResultVisible(token)) ItBridgeStatus.Text = ex.Message; }
        catch (UnauthorizedAccessException) { }
        finally { if (ItResultVisible(token)) ItBridgeCheck.IsEnabled = true; }
    }

    private async void RefreshItDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (!ItSettingsService.CanAccess(_services.Cfg.CurrentRole()) || _itChecks is null) return;
        await RefreshItDiagnosticsAsync(_itChecks.Token);
    }

    private async Task RefreshItDiagnosticsAsync(CancellationToken token)
    {
        ItDiagnosticsRefresh.IsEnabled = false;
        ItDiagnostics.Text = "Проверяем сетевую папку…";
        try
        {
            var state = await _itSettings.ReadDiagnosticsAsync(token);
            if (!ItResultVisible(token)) return;
            string Stamp(DateTimeOffset? at) => at?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") ?? "ещё не зафиксировано";
            ItDiagnostics.Text = $"Транспорт: сетевая папка\nПуть обмена: {state.Source.RootPath}\n{state.Message}\n" +
                $"Общий конфиг — последнее успешное чтение (включая маркер): {Stamp(state.LastReadAt)}\n" +
                $"Общий конфиг — последняя успешная запись: {Stamp(state.LastWriteAt)}\n" +
                "Отметки локальные, собираются с этой версии. Проверка папки не создаёт и не изменяет файлы.";
        }
        catch (UnauthorizedAccessException) { }
        catch (Exception) { if (ItResultVisible(token)) ItDiagnostics.Text = "Не удалось получить диагностику обмена."; }
        finally { if (ItResultVisible(token)) ItDiagnosticsRefresh.IsEnabled = true; }
    }
}
