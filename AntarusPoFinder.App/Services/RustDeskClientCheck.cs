using System.Windows;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Core.Services.RemoteAssist;

namespace AntarusPoFinder.App.Services;

public static class RustDeskClientCheck
{
    public static bool Confirm(ConfigService cfg)
    {
        var state = RustDeskService.CheckClientSettings(cfg.RustDeskRendezvousServer(), cfg.RustDeskRelayServer(), cfg.RustDeskKey());
        if (state == RustDeskService.ClientSettingsState.Match) return true;
        if (state == RustDeskService.ClientSettingsState.UseExisting)
        {
            AppMessageBox.Show("В Finder сервер RustDesk не задан. Используются текущие настройки установленного RustDesk; оба компьютера должны использовать один сервер. Настройки не изменяются.", "RustDesk", MessageBoxButton.OK, MessageBoxImage.Information);
            return true;
        }
        AppMessageBox.Show(state == RustDeskService.ClientSettingsState.Incomplete
                ? "Настройки RustDesk в Finder заполнены не полностью. Проверьте их перед подключением; текущие настройки RustDesk не изменены."
                : "Настройки установленного RustDesk не совпадают с настройками Finder. Согласуйте их перед подключением; текущие настройки не изменены.",
            "RustDesk", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }
}
