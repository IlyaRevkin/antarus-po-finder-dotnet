using System.IO;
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
    private static SchematicWebServer? _schematicServer;
    private bool _schematicSettingsLoaded;
    private static string? _schematicUrl;
    private bool CanManageSchematics => AppSessions.IsAdmin(_services.Cfg.CurrentRole());
    private static string SchematicSettingsPath => Path.Combine(ConfigService.AppData, "schematic-web-settings.json");

    public MobileAccessView(AppServices services, IAppHost host)
    {
        InitializeComponent();
        _services = services;
        _host = host;
        Loaded += (_, _) => Load();
        Unloaded += (_, _) => SaveSchematicSettings();
    }

    private void Load()
    {
        if (!_schematicSettingsLoaded)
        {
            var settings = SchematicWebLocalSettings.Load(SchematicSettingsPath);
            SchematicAddress.Text = settings.Address;
            SchematicPort.Text = settings.Port.ToString();
            SchematicAllowed.Text = string.Join(System.Environment.NewLine, settings.Allowed);
            SchematicRoot.Text = settings.Root;
            _schematicSettingsLoaded = true;
        }
        SchematicAdminPanel.Visibility = CanManageSchematics ? Visibility.Visible : Visibility.Collapsed;
        SchematicState.Text = _schematicUrl is null ? "Поиск схем выключен. Настроить его может администратор." : $"Поиск схем: {_schematicUrl}";
        EnabledCheck.IsChecked = _services.Cfg.MobileAccessEnabled();
        Apply(_services.Cfg.MobileAccessEnabled());
    }

    private void SchematicSettings_LostFocus(object sender, RoutedEventArgs e) => SaveSchematicSettings();

    private void SaveSchematicSettings()
    {
        if (!CanManageSchematics || !_schematicSettingsLoaded || !int.TryParse(SchematicPort.Text, out var port) || port is < 1 or > 65535 ||
            string.IsNullOrWhiteSpace(SchematicAddress.Text)) return;
        try
        {
            var allowed = SchematicAllowed.Text.Split(new[] { '\r', '\n' }, System.StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
            new SchematicWebLocalSettings(SchematicAddress.Text.Trim(), port, allowed, SchematicRoot.Text.Trim()).Save(SchematicSettingsPath);
        }
        catch (System.Exception ex) when (ex is System.ArgumentException or System.IO.IOException or System.UnauthorizedAccessException)
        {
            SchematicState.Text = "Не удалось сохранить локальные настройки поиска схем.";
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

    private void StartSchematics_Click(object sender, RoutedEventArgs e)
    {
        if (!CanManageSchematics) return;
        if (System.Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX") == "1") { SchematicState.Text = "В тестовом профиле сетевой сервер отключён."; return; }
        if (_schematicServer is not null) { SchematicState.Text = "Сервер уже запущен. Для изменения списка сначала остановите его."; return; }
        if (!int.TryParse(SchematicPort.Text, out var port) || port is < 1 or > 65535) { SchematicState.Text = "Укажите корректный порт."; return; }
        SaveSchematicSettings();
        try
        {
            var allowed = SchematicAllowed.Text.Split(new[] { '\r', '\n' }, System.StringSplitOptions.RemoveEmptyEntries);
            var address = SchematicAddress.Text.Trim();
            _schematicServer = new SchematicWebServer(address, port, SchematicRoot.Text.Trim(), allowed);
            _schematicUrl = $"https://{address}:{port}/schematics/";
            SchematicState.Text = $"Запущен: https://{address}:{port}/schematics/ — вход только для указанных пользователей AD. Требуется доверенный TLS-сертификат с этим IP в SAN и привязка сертификата к порту в HTTP.sys.";
        }
        catch (System.Exception ex) when (ex is System.ArgumentException or System.IO.IOException or System.Net.HttpListenerException or System.UnauthorizedAccessException)
        {
            SchematicState.Text = $"Не запущено: {ex.Message}. Проверьте папку схем и разрешение URL HTTP.sys.";
        }
    }

    private void StopSchematics_Click(object sender, RoutedEventArgs e)
    {
        if (!CanManageSchematics) return;
        _schematicUrl = null;
        _schematicServer?.Dispose();
        _schematicServer = null;
        SchematicState.Text = "Выключено.";
    }

    private void Apply(bool on)
    {
        if (!on)
        {
            _server?.Dispose();
            _server = null;
            UrlBox.Text = "";
            QrImage.Source = null;
            CopyButton.IsEnabled = false;
            ResetButton.IsEnabled = false;
            StateText.Text = "Выключено — программа сеть не слушает.";
            return;
        }

        CopyButton.IsEnabled = true;
        ResetButton.IsEnabled = true;

        try
        {
            _server ??= new MobileAccessServer(
                _services.Cfg.MobileServerPort(),
                _services.Cfg.MobileAccessToken(),
                Render,
                IoMap,
                SubmitBug);
        }
        catch (System.Net.Sockets.SocketException)
        {
            UrlBox.Text = "";
            QrImage.Source = null;
            StateText.Text = $"Порт {_services.Cfg.MobileServerPort()} занят — измените «mobile_server_port» в настройках.";
            return;
        }

        UrlBox.Text = _server.Url;
        StateText.Text = _server.Url.StartsWith("http://127.0.0.1", System.StringComparison.Ordinal)
            ? "Сети нет — с телефона этот адрес не откроется."
            : "Откройте адрес в браузере телефона и добавьте в закладки — дальше код сканировать не нужно.";
        ShowQr(_server.Url);
    }

    /// <summary>Мост между потоком сервера и базой. Исключение здесь нельзя выпускать наружу: оно
    /// ушло бы в поток сокета, где его никто не ловит, и уронило бы приложение целиком из-за одного
    /// кривого запроса с телефона.</summary>
    private MobileSite.Page Render(string path, string query)
    {
        try
        {
            return Dispatcher.Invoke(() => MobileSite.Render(_services.Db, path, query, "/" + _server!.Token, IoMap, _schematicUrl));
        }
        catch (System.Exception ex)
        {
            return new MobileSite.Page(500,
                $"<!doctype html><meta charset=\"utf-8\"><p>Ошибка: {MobileSite.Esc(ex.Message)}</p>");
        }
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
    private (MobileSite.Page Page, bool Created) SubmitBug(string body)
    {
        var created = false;
        try
        {
            var page = Dispatcher.Invoke(() => MobileSite.SubmitBug(
                _services.Db, body, "/" + _server!.Token, _services.CurrentUserName,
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
        Apply(EnabledCheck.IsChecked == true);
        _host.ShowStatus("Адрес мобильного доступа заменён");
    }
}
