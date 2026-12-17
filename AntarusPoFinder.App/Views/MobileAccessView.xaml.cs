using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

public partial class MobileAccessView : UserControl
{
    private readonly AppServices _services;
    private readonly IAppHost _host;

    private FinderMobileServer Mobile => _services.MobileServer;
    private bool _securitySettingsLoaded;
    internal static bool MayManageSecurity(string? role) => AppSessions.IsAdmin(role);
    internal static bool UseLegacyAccess(string? address, string? thumbprint) =>
        new MobileSecuritySettings(address ?? "", thumbprint ?? "").IsEmpty;

    private bool CanManageSecurity => MayManageSecurity(_services.Cfg.CurrentRole());
    public MobileAccessView(AppServices services, IAppHost host)
    {
        InitializeComponent();
        _services = services;
        _host = host;
        Loaded += (_, _) => Load();
        Unloaded += (_, _) => SaveMobileSecuritySettings();
    }

    private void Load()
    {
        EnabledCheck.IsEnabled = !Mobile.Managed;
        if (Mobile.Managed)
        {
            MobileSecurityAdminPanel.Visibility = Visibility.Collapsed;
            EnabledCheck.IsChecked = Mobile.Session != null;
            ResetButton.IsEnabled = false;
            CopyButton.IsEnabled = Mobile.Session != null;
            UrlBox.Text = Mobile.Session?.Server.Url ?? "";
            QrImage.Source = Mobile.Session == null ? null : MobileQr.Create(UrlBox.Text);
            StateText.Text = Mobile.Session == null ? "Сервер остановлен. Проверьте раздел «ИТ»."
                : "Сервер работает. Настройки доступны в разделе «ИТ».";
            return;
        }
        if (!_securitySettingsLoaded)
        {
            try
            {
                var settings = MobileSecuritySettings.Read();
                MobileSecurityAddress.Text = settings?.Address ?? "";
                MobileCertificateThumbprint.Text = settings?.Thumbprint ?? "";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            _securitySettingsLoaded = true;
        }
        MobileSecurityAdminPanel.Visibility = CanManageSecurity ? Visibility.Visible : Visibility.Collapsed;
        EnabledCheck.IsChecked = _services.Cfg.MobileAccessEnabled();
        Apply(_services.Cfg.MobileAccessEnabled());
    }

    private void MobileSecuritySettings_LostFocus(object sender, RoutedEventArgs e) => SaveMobileSecuritySettings();

    private void SaveMobileSecuritySettings()
    {
        if (Mobile.Managed || !CanManageSecurity || !_securitySettingsLoaded) return;
        try
        {
            Directory.CreateDirectory(ConfigService.AppData);
            File.WriteAllText(MobileSecuritySettings.SettingsPath, JsonSerializer.Serialize(new MobileSecuritySettings(MobileSecurityAddress.Text.Trim(), MobileCertificateThumbprint.Text.Trim())));
        }
        catch (System.Exception ex) when (ex is System.ArgumentException or System.IO.IOException or System.UnauthorizedAccessException)
        {
            StateText.Text = "Не удалось сохранить локальные настройки мобильного доступа.";
        }
    }

    private void Enabled_Changed(object sender, RoutedEventArgs e)
    {
        // Пока страница ещё не загрузилась, Checked прилетает от присваивания в Load() — сохранять
        // в этот момент нечего, и состояние уже и так применяется там же.
        if (!IsLoaded || Mobile.Managed) return;

        var on = EnabledCheck.IsChecked == true;
        _services.Cfg.SetMobileAccessEnabled(on);
        Apply(on);
    }

    private void Apply(bool on)
    {
        if (!on)
        {
            Mobile.Stop();
            UrlBox.Text = "";
            QrImage.Source = null;
            CopyButton.IsEnabled = false;
            ResetButton.IsEnabled = false;
            StateText.Text = "Выключено — программа сеть не слушает.";
            return;
        }

        if (FinderMobileServer.Sandbox)
        {
            Mobile.Stop();
            StateText.Text = "В тестовом профиле мобильный сервер отключён.";
            UrlBox.Text = "";
            QrImage.Source = null;
            CopyButton.IsEnabled = false;
            ResetButton.IsEnabled = false;
            return;
        }

        CopyButton.IsEnabled = true;
        ResetButton.IsEnabled = true;

        try
        {
            Mobile.StartTemporary(_services, new MobileSecuritySettings(
                MobileSecurityAddress.Text.Trim(), MobileCertificateThumbprint.Text.Trim()));
        }
        catch (System.Net.Sockets.SocketException)
        {
            UrlBox.Text = "";
            QrImage.Source = null;
            StateText.Text = $"Порт {_services.Cfg.MobileServerPort()} занят — измените «mobile_server_port» в настройках.";
            return;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            UrlBox.Text = "";
            QrImage.Source = null;
            CopyButton.IsEnabled = false;
            ResetButton.IsEnabled = false;
            StateText.Text = $"Мобильный доступ не запущен: {ex.Message}";
            return;
        }

        var url = Mobile.Session!.Server.Url;
        UrlBox.Text = url;
        StateText.Text = url.Contains("://127.0.0.1", System.StringComparison.Ordinal)
            ? "Сети нет — с телефона этот адрес не откроется."
            : url.StartsWith("http://", System.StringComparison.Ordinal)
                ? "Откройте QR на телефоне. Доступ защищён только секретным адресом, без входа; поиск схем отключён до настройки HTTPS."
                : "Откройте адрес в браузере телефона и добавьте в закладки — дальше код сканировать не нужно.";
        ShowQr(url);
    }

    private void ShowQr(string url)
    {
        QrImage.Source = MobileQr.Create(url);
    }

    private void Copy_Click(object sender, RoutedEventArgs e) =>
        ClipboardSafe.TrySetTextWithNote(UrlBox.Text, this, _host, "Адрес скопирован");

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (Mobile.Managed) return;
        if (MessageBox.Show(
                "Выдать новый адрес? Прежние закладки на телефонах перестанут работать.",
                "Мобильный доступ", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        _services.Cfg.ResetMobileAccessToken();
        // Токен зашит в уже поднятый сервер, поэтому его недостаточно перечитать — слушателя надо
        // поднять заново, иначе старая ссылка продолжила бы работать.
        Mobile.Stop();
        Apply(EnabledCheck.IsChecked == true);
        _host.ShowStatus("Адрес мобильного доступа заменён");
    }
}
