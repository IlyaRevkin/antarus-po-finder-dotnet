using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using QRCoder;

namespace AntarusPoFinder.App.Views;

/// <summary>ВКЛЮЧИТЬ МОБИЛЬНЫЙ ДОСТУП И ПОКАЗАТЬ АДРЕС. Страница только бета-сборки (см.
/// RolesConfig.BetaNavItems) — в рабочей программе её нет вовсе.
///
/// Разбор того, почему страницу раздаёт сам Finder по локальной сети, а не хостинг, и какие решения
/// за Ильёй, — в docs/mobile-access-plan.md. Разметка телефона — MobileSite (Core), транспорт —
/// MobileAccessServer.
///
/// <b>База читается ЭТИМ потоком.</b> Сервер зовёт отрисовку из своего потока, а SQLite-соединение у
/// Database одно и без блокировок, поэтому вызов тут же перебрасывается в Dispatcher. Запросов с
/// телефона единицы, и цена переброски нулевая — а вот гонка за одним соединением стоила бы порчи
/// базы.
///
/// <b>Сервер переживает уход со страницы.</b> Он привязан не к вкладке (как приём фото в «Осмотре»),
/// а к галке в профиле: человек включил доступ один раз, и телефон достучится, пока открыта
/// программа. Иначе «зайти с телефона» означало бы «сначала найди и открой нужную вкладку на
/// компьютере», то есть ровно ту возню, от которой уходили.</summary>
public partial class MobileAccessView : UserControl
{
    private readonly AppServices _services;
    private readonly IAppHost _host;

    /// <summary>Один на всё приложение: страница кэшируется, но даже если бы пересоздавалась, второй
    /// слушатель на том же порту просто не поднялся бы.</summary>
    private static MobileAccessServer? _server;
    private static MobileSchematicSearch? _schematics;
    private bool _securitySettingsLoaded;
    internal static bool MayManageSecurity(string? role) => AppSessions.IsAdmin(role);
    internal static bool UseLegacyAccess(string? address, string? thumbprint) =>
        string.IsNullOrWhiteSpace(address) && string.IsNullOrWhiteSpace(thumbprint);
    private bool CanManageSecurity => MayManageSecurity(_services.Cfg.CurrentRole());
    private static string MobileSecuritySettingsPath => Path.Combine(ConfigService.AppData, "mobile-security-settings.json");
    private sealed record MobileSecuritySettings(string Address, string Thumbprint);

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
        if (!_securitySettingsLoaded)
        {
            try
            {
                var settings = File.Exists(MobileSecuritySettingsPath) ? JsonSerializer.Deserialize<MobileSecuritySettings>(File.ReadAllText(MobileSecuritySettingsPath)) : null;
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
        if (!CanManageSecurity || !_securitySettingsLoaded) return;
        try
        {
            Directory.CreateDirectory(ConfigService.AppData);
            File.WriteAllText(MobileSecuritySettingsPath, JsonSerializer.Serialize(new MobileSecuritySettings(MobileSecurityAddress.Text.Trim(), MobileCertificateThumbprint.Text.Trim())));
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
        if (!IsLoaded) return;

        var on = EnabledCheck.IsChecked == true;
        _services.Cfg.SetMobileAccessEnabled(on);
        Apply(on);
    }

    private void Apply(bool on)
    {
        if (!on)
        {
            _server?.Dispose();
            _server = null;
            _schematics?.Dispose();
            _schematics = null;
            UrlBox.Text = "";
            QrImage.Source = null;
            CopyButton.IsEnabled = false;
            ResetButton.IsEnabled = false;
            StateText.Text = "Выключено — программа сеть не слушает.";
            return;
        }

        if (System.Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX") == "1")
        {
            _server?.Dispose();
            _server = null;
            _schematics?.Dispose();
            _schematics = null;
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
            _schematics ??= new MobileSchematicSearch();
            _server ??= new MobileAccessServer(
                _services.Cfg.MobileServerPort(),
                _services.Cfg.MobileAccessToken(),
                Render,
                IoMap,
                SubmitBug,
                UseLegacyAccess(MobileSecurityAddress.Text, MobileCertificateThumbprint.Text)
                    ? null : CreateAuthentication(),
                SubmitAuthenticatedBug,
                OpenSchematic);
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

        UrlBox.Text = _server.Url;
        StateText.Text = _server.Url.Contains("://127.0.0.1", System.StringComparison.Ordinal)
            ? "Сети нет — с телефона этот адрес не откроется."
            : _server.Url.StartsWith("http://", System.StringComparison.Ordinal)
                ? "Откройте QR на телефоне. Доступ защищён только секретным адресом, без входа; поиск схем отключён до настройки HTTPS."
                : "Откройте адрес в браузере телефона и добавьте в закладки — дальше код сканировать не нужно.";
        ShowQr(_server.Url);
    }

    private MobileAccessAuthentication CreateAuthentication()
    {
        var address = MobileSecurityAddress.Text.Trim();
        var fingerprint = new string(MobileCertificateThumbprint.Text.Where(Uri.IsHexDigit).ToArray());
        if (fingerprint.Length == 0) throw new ArgumentException("Администратор должен указать HTTPS-сертификат и адрес компьютера.");
        if (!System.Net.IPAddress.TryParse(address, out var ip) || !System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Any(x => x.Address.Equals(ip)))
            throw new ArgumentException("Указанный IP-адрес не принадлежит этому компьютеру.");
        foreach (var location in new[] { StoreLocation.LocalMachine, StoreLocation.CurrentUser })
        {
            using var store = new X509Store(StoreName.My, location);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var matches = store.Certificates.Find(X509FindType.FindByThumbprint, fingerprint, validOnly: false);
            foreach (var certificate in matches)
                if (certificate.HasPrivateKey)
                    return new MobileAccessAuthentication(new X509Certificate2(certificate), address, _services.Cfg.Get("ad_domain"));
        }
        throw new ArgumentException("Сертификат с закрытым ключом не найден в хранилище Windows.");
    }

    /// <summary>Мост между потоком сервера и базой. Исключение здесь нельзя выпускать наружу: оно
    /// ушло бы в поток сокета, где его никто не ловит, и уронило бы приложение целиком из-за одного
    /// кривого запроса с телефона.</summary>
    private MobileSite.Page Render(string path, string query)
    {
        try
        {
            MobileSite.SchematicResult? result = null;
            if (path.Trim('/') == "s")
            {
                var (root, extensions) = Dispatcher.Invoke(() => (_services.Cfg.SecondDiskPath(), _services.Db.GetAllowedExtensionsSchematic()));
                var term = MobileSite.ParseQuery(query).GetValueOrDefault("q", "");
                result = _schematics?.Search(root, extensions, term);
            }
            return Dispatcher.Invoke(() => MobileSite.Render(_services.Db, path, query, "/" + _server!.Token, IoMap, schematics: result));
        }
        catch (System.Exception ex)
        {
            return new MobileSite.Page(500,
                $"<!doctype html><meta charset=\"utf-8\"><p>Ошибка: {MobileSite.Esc(ex.Message)}</p>");
        }
    }

    private (FileStream Stream, string FileName)? OpenSchematic(string id)
    {
        try { return _schematics?.Open(Dispatcher.Invoke(() => _services.Cfg.SecondDiskPath()), id); }
        catch (Exception) { return null; }
    }

    /// <summary>Карта ВВ версии — для страницы и для выдачи самого файла.
    ///
    /// Через Dispatcher по той же причине, что и отрисовка: поиск файла начинается с чтения записи
    /// версии, то есть с того самого единственного соединения SQLite. Сам поход на диск при этом
    /// происходит уже в потоке интерфейса — карта лежит на сетевой шаре, и при отвалившейся сети
    /// это секунды ожидания. Терпимо ровно потому, что запросов с телефона единицы и приходят они
    /// по одному; альтернатива (второе соединение к базе) стоит дороже, чем лечит.</summary>
    private IoMapDoc? IoMap(int fwVersionId)
    {
        try { return Dispatcher.Invoke(() => IoMapDocs.For(_services.Db, fwVersionId)); }
        catch (System.Exception) { return null; }
    }

    /// <summary>Приём жалобы на прошивку с телефона — единственное, что отсюда пишется в базу.
    ///
    /// <b>Тикет заводится ТЕМ ЖЕ вызовом, что и жучок на карточке в программе</b>
    /// (<see cref="TicketSyncService.CreateTicket(AppServices,string,string,string,string,string)"/>):
    /// автор, роль, строка в базе, событие в исходящей очереди на сетевой диск и запись в
    /// автовыгрузку — всё это уже внутри него. Соберись тикет здесь руками, он остался бы виден
    /// только на этой машине и не доехал бы ни до коллег, ни до того, кто правит прошивки.
    ///
    /// <b>Разбор тела — в Core</b> (MobileSite.SubmitBug): тип тикета там прошит константой, и
    /// подменить его запросом нечем. Сюда возвращается уже проверенная заготовка.
    ///
    /// Через Dispatcher — по той же причине, что отрисовка: соединение SQLite одно.</summary>
    private (MobileSite.Page Page, bool Created) SubmitBug(string body) => SubmitBug(body, _services.CurrentUserName);

    private (MobileSite.Page Page, bool Created) SubmitAuthenticatedBug(string body, string user) =>
        SubmitBug(body, $"(доменная учётная запись {user}; оформлено через Finder пользователя {_services.CurrentUserName})");

    private (MobileSite.Page Page, bool Created) SubmitBug(string body, string who)
    {
        var created = false;
        try
        {
            var page = Dispatcher.Invoke(() => MobileSite.SubmitBug(
                _services.Db, body, "/" + _server!.Token, who,
                draft =>
                {
                    try
                    {
                        TicketSyncService.CreateTicket(_services, TicketType.FwBug, draft.Text,
                            draft.Severity, draft.FwSyncId, draft.FwLabel);
                        created = true;
                        return true;
                    }
                    catch (System.Exception)
                    {
                        // Отказ базы или диска не должен выглядеть на телефоне как «отправлено»:
                        // человек у шкафа решил бы, что жалоба уехала, и больше к ней не вернулся.
                        return false;
                    }
                }));
            return (page, created);
        }
        catch (System.Exception ex)
        {
            return (new MobileSite.Page(500, MobileSite.Message("Баг прошивки",
                "Не удалось принять жалобу: " + ex.Message)), false);
        }
    }

    private void ShowQr(string url)
    {
        var qr = new QRCodeGenerator().CreateQrCode(url, QRCodeGenerator.ECCLevel.Q);
        var bytes = new PngByteQRCode(qr).GetGraphic(16);
        var bmp = new BitmapImage();
        using var ms = new MemoryStream(bytes);
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        QrImage.Source = bmp;
    }

    private void Copy_Click(object sender, RoutedEventArgs e) =>
        ClipboardSafe.TrySetTextWithNote(UrlBox.Text, this, _host, "Адрес скопирован");

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
                "Выдать новый адрес? Прежние закладки на телефонах перестанут работать.",
                "Мобильный доступ", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        _services.Cfg.ResetMobileAccessToken();
        // Токен зашит в уже поднятый сервер, поэтому его недостаточно перечитать — слушателя надо
        // поднять заново, иначе старая ссылка продолжила бы работать.
        _server?.Dispose();
        _server = null;
        _schematics?.Dispose();
        _schematics = null;
        Apply(EnabledCheck.IsChecked == true);
        _host.ShowStatus("Адрес мобильного доступа заменён");
    }
}
