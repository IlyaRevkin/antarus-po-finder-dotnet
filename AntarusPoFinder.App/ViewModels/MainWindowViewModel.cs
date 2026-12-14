using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.ViewModels;

public partial class MainWindowViewModel : ObservableObject, IAppHost
{
    private readonly AppServices _services;
    private readonly Dictionary<string, object> _pageCache = new();
    private DispatcherTimer? _sync1500msTimer;
    private DispatcherTimer? _syncRepeatTimer;
    private DispatcherTimer? _hierarchy2sTimer;
    private DispatcherTimer? _statusClearTimer;
    private DispatcherTimer? _updateCheckTimer;
    private DispatcherTimer? _periodicUpdateCheckTimer;
    /// <summary>Разовый таймер показа окна «Что нового» после автообновления — см. CheckWhatsNewAsync.</summary>
    private DispatcherTimer? _whatsNewCheckTimer;
    private DispatcherTimer? _fwUpdateCheckTimer;
    private DispatcherTimer? _qrSweepTimer;
    private DispatcherTimer? _sandboxFirmwareQrTimer;
    private int _sandboxFirmwareQrRunning;
    private DispatcherTimer? _localCleanupTimer;
    private DispatcherTimer? _configCheckTimer;
    private DispatcherTimer? _configPullRepeatTimer;
    private DispatcherTimer? _configPushTimer;
    /// <summary>Задача 3: лёгкий fallback-опрос маркера ревизии — работает НЕЗАВИСИМО от
    /// sync_interval_min (который может быть равен 0, т.е. отключён пользователем) на фиксированном
    /// малом интервале, потому что сама проверка дешёвая (см. ConfigSyncService.ReadShared — читает
    /// только Конфиг\revision.json, пока ревизия не выросла).</summary>
    private DispatcherTimer? _revisionPollTimer;
    private DispatcherTimer? _remoteAssistSyncTimer;
    private DispatcherTimer? _sessionTimer;
    private DispatcherTimer? _sessionTerminationTimer;
    private readonly SessionFilePoller _sessionTerminationPoller =
        new(ConfigSyncService.ReadSessionsForTermination);
    private bool _sessionTerminationPolling;
    private bool _sessionShutdownStarted;
    private bool _sessionTerminationNoticeOpen;
    /// <summary>Best-effort триггер по изменению файла (Задача 3) — ДОПОЛНЕНИЕ к опросу выше, не
    /// замена: по SMB FileSystemWatcher ненадёжен (событие может не долететь/задвоиться/опоздать).
    /// См. SetupConfigWatcher.</summary>
    private System.IO.FileSystemWatcher? _configWatcher;
    private UpdateRelease? _pendingUpdate;
    private int? _lastModerationCount;
    private List<FirmwareUpdateInfo> _pendingFwUpdates = new();
    private List<UnknownEntry> _pendingUnknownItems = new();
    private bool _configPushLastFailed;
    private bool _fwAutoUpdateLastFailed;
    private bool _appUpdateCheckLastFailed;
    /// <summary>Папка обновлений задана, но недоступна — работаем с GitHub. Отдельный флаг от
    /// _appUpdateCheckLastFailed: проверка при этом формально удалась, но настроенный источник
    /// молча подменился запасным, и об этом надо сказать один раз на переходе (а не каждые 30 минут).</summary>
    private bool _appUpdateFolderLastFailed;
    private Version? _lastNotifiedUpdateVersion;

    /// <summary>Тикеты приходят с других машин в любой момент, а PullNewEvents раньше срабатывал
    /// только при открытии страницы «Тикеты» — о новом тикете оператор не узнавал, пока сам туда не
    /// заходил. Теперь тянем их тем же фоном, что и конфиг; _ticketSyncRunning гасит наложение тиков,
    /// _lastUnseenTickets — прежнее число непросмотренных (всплывашку показываем только на РОСТ, как
    /// у бейджа модерации), чтобы каждый тик не гудел о том же.</summary>
    private bool _ticketSyncRunning;
    /// <summary>Замок обмена тикетами с хранилищем на хостинге. Отдельный от _ticketSyncRunning:
    /// это два независимых канала (сетевой диск конторы и бакет), и занятость одного не повод
    /// пропускать другой — см. SyncTicketsWithStorageAsync.</summary>
    private bool _ticketStorageSyncRunning;
    private bool _ticketStorageLastFailed;
    private DateTime _lastTicketStorageSyncAt = DateTime.MinValue;
    /// <summary>Как часто фон ходит в бакет за тикетами. Не привязано к sync_interval_min: та
    /// настройка про сетевой диск конторы (он бесплатный и быстрый), а здесь платный хостинг.</summary>
    private static readonly TimeSpan TicketStorageQuietPeriod = TimeSpan.FromMinutes(5);
    private int? _lastUnseenTickets;

    /// <summary>Сколько операций синхронизации (приём/отправка конфига, тикеты) идёт прямо сейчас —
    /// СВОЙ счётчик, отдельный от Busy (тот общий с поиском и обходом диска). По просьбе из тикета
    /// коллеги индикатор синхронизации крутится ровно на синхре, а не на любой фоновой работе.</summary>
    private int _syncActivity;

    /// <summary>Текст последней ошибки синхронизации и когда она случилась — сбрасывается любой
    /// успешной синхрой. Держит пилюлю статуса в состоянии «ошибка» (оранжевый треугольник), пока не
    /// пройдёт удачный тик.</summary>
    private string? _syncLastError;

    /// <summary>Тик синхронизации теперь асинхронный, значит следующий может прийти, пока предыдущий
    /// ещё ждёт сетевой диск (диск отвечает медленнее, чем sync_interval_min). Раньше такого быть не
    /// могло — всё выполнялось внутри одного Tick на потоке интерфейса. Наложение прогонов не даёт
    /// ничего, кроме второй порции нагрузки на тот же диск, поэтому лишний тик просто пропускается.</summary>
    private bool _syncRunning;
    private bool _configSyncRunning;

    private bool _suppressThemeToggleHandler;

    [ObservableProperty] private string _roleLabel = "";
    /// <summary>Кто сейчас залогинен — показывается слева сверху вместо роли (по просьбе оператора):
    /// AD-логин, если вход был по AD, иначе имя учётной записи Windows (см. AppServices.CurrentUserName,
    /// тот же источник, что и автор тикетов). Обновляется в ApplyRole (старт + смена роли) и после
    /// повторного входа через кнопку «Выход».</summary>
    [ObservableProperty] private string _currentUserLabel = "";
    [ObservableProperty] private bool _isDarkTheme;
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private string _diskStatusText = "Диск: …";
    [ObservableProperty] private object? _currentPageContent;
    [ObservableProperty] private bool _settingsVisible;
    [ObservableProperty] private bool _isSettingsActive;
    [ObservableProperty] private bool _updateBannerVisible;
    [ObservableProperty] private string _updateBannerText = "";
    [ObservableProperty] private bool _updateActionEnabled = true;
    [ObservableProperty] private bool _fwUpdateBannerVisible;
    [ObservableProperty] private string _fwUpdateBannerText = "";
    [ObservableProperty] private bool _unknownItemsBannerVisible;
    [ObservableProperty] private string _unknownItemsBannerText = "";
    [ObservableProperty] private bool _hierarchyConflictBannerVisible;
    [ObservableProperty] private string _hierarchyConflictBannerText = "";
    /// <summary>Задача 4 (отправитель) — «Изменений готово к отправке: N», см. RefreshPendingChangesBanner.
    /// В отличие от остальных баннеров эта плашка не самоскрывается по таймеру: пока накопитель не
    /// пуст, ей положено оставаться на виду (по дизайну — «неисчезающая плашка»).</summary>
    [ObservableProperty] private bool _pendingChangesBannerVisible;
    [ObservableProperty] private string _pendingChangesSummary = "";
    [ObservableProperty] private int _pendingChangesCount;
    /// <summary>Задача 4 (приёмник) — «Поступили изменения (N): […]», см. ShowIncomingChangesBanner.</summary>
    [ObservableProperty] private bool _incomingChangesBannerVisible;
    [ObservableProperty] private string _incomingChangesBannerText = "";
    // Счётчик уведомлений отдельным числом больше не хранится — он считается по самой истории, см.
    // NotificationCenter.UnreadCount и привязку {Binding Notifications.UnreadCount} в MainWindow.xaml.
    // Прежнее число расходилось с содержимым: оно обнулялось по факту ОТКРЫТИЯ окна истории.
    /// <summary>Сумма бейджей компактных пунктов (Тикеты/Сетевые диски), спрятанных в свёрнутой по
    /// умолчанию секции «ДОПОЛНИТЕЛЬНО». Всплывает на её заголовок, пока секция не раскрыта — иначе
    /// пришедший тикет ставит бейдж на пункт, которого на экране НЕТ, и оператор его не видит (ровно
    /// жалоба «не вижу, когда прилетают новые тикеты»). Раскрыл секцию — виден сам бейдж пункта, тогда
    /// заголовочный прячется (см. MainWindow.xaml).</summary>
    [ObservableProperty] private int _moreSectionBadgeCount;

    /// <summary>То же для секции «ДЛЯ НАЛАДЧИКА»: сумма бейджей спрятанных в ней пунктов. Сейчас
    /// бейдж там один — очередь модерации прошивок, и она как раз тот случай, ради которого
    /// заголовочный счётчик и нужен: пункт «Модерация прошивок» переехал из основного списка в
    /// свёрнутую секцию, и без этого числа администратор перестал бы видеть, что версии ждут
    /// разметки.</summary>
    [ObservableProperty] private int _setupSectionBadgeCount;

    /// <summary>Развёрнута ли секция «ДЛЯ НАЛАДЧИКА». Пишется в настройки при каждом переключении —
    /// см. ConfigService.SidebarSetupExpanded.</summary>
    [ObservableProperty] private bool _setupSectionExpanded;

    /// <summary>Показывать ли секцию «ДЛЯ НАЛАДЧИКА» вообще. Пустая секция — это заголовок, который
    /// ничего не открывает: у роли, которой не досталось ни одного её пункта, он был бы просто
    /// обманом. Сегодня такой роли нет (наклейки и «Сформировать паспорт» доступны всем), но
    /// достаточно закрыть кому-то параметры в RolesConfig.RoleAccess, чтобы это стало правдой, и
    /// проверка обязана быть на месте раньше, чем это случится.</summary>
    [ObservableProperty] private bool _setupSectionVisible = true;

    /// <summary>Развёрнута ли секция «ДЛЯ ПРОГРАММИСТА» (бета 2.0). В отличие от соседней, состояние
    /// НЕ запоминается между запусками: пунктов в ней пока один, и восстанавливать свёрнутость
    /// нечего — лишняя настройка в конфиге дороже.</summary>
    [ObservableProperty] private bool _devSectionExpanded = true;

    /// <summary>Показывать ли секцию «ДЛЯ ПРОГРАММИСТА». Та же причина, что и у соседней: пустой
    /// заголовок, который ничего не открывает, — обман. У наладчика пунктов этой секции нет вовсе
    /// (баг прошивки он заводит жучком на карточке), поэтому у него секции не будет.</summary>
    [ObservableProperty] private bool _devSectionVisible;

    /// <summary>Сворачиваются ли секции бокового меню. НЕТ: «по умолчанию эти поля развернуты и
    /// убери вообще чтобы они сворачивались просто отдельно отображались в боковой панели». Секции
    /// здесь не ящики, которые открывают, а просто подписанные группы.
    ///
    /// Свойство, а не выкинутая из разметки стрелка: на него завязаны и разделители, и заголовки
    /// секций в MainWindow.xaml, и вернуть сворачивание — это по-прежнему правка одной строки.
    /// До 2.2 стояло <c>!AppIdentity.IsBeta</c> — перестройка меню обкатывалась в бете.</summary>
    public bool SectionsCollapsible => false;

    /// <summary>Показывать ли секцию «ДОПОЛНИТЕЛЬНО». Её нет вовсе: пункты разошлись по секциям,
    /// которым принадлежат, а настройки открываются значком внизу («все ещё висит пункт
    /// дополнительно который нужно было перенести»). До 2.2 — только в бете.</summary>
    public bool MoreSectionVisible => false;

    /// <summary>Состояние пилюли синхронизации в статус-строке (отдельный от поиска индикатор — см.
    /// _syncActivity и тикет коллеги «отделить анимацию синхронизации от анимации поиска»):
    /// "syncing" — идёт синхра (стрелки крутятся), "error" — последний тик упал (оранжевый ⚠),
    /// "pending" — есть неотправленное (свои правки/теги в накопителе или тикеты в очереди),
    /// "synced" — всё синхронизировано (приглушённые стрелки). XAML разбирает строку в глиф/цвет/
    /// анимацию через DataTrigger — так одно поле правит и вид, и подсказку.</summary>
    [ObservableProperty] private string _syncStatusState = "synced";
    [ObservableProperty] private string _syncStatusTooltip = "Синхронизация";
    /// <summary>Быстрый доступ display mode — see ConfigService.QuickAppsDisplayMode. Two separate
    /// Visibility-driving flags (rather than one enum bound with a converter) because MainWindow.xaml
    /// needs to combine this with "QuickApps.Count > 0" (an empty list never shows a bar/strip either
    /// way, in EITHER mode) and XAML has no clean way to AND two bindings without a multi-converter.</summary>
    [ObservableProperty] private bool _quickAppsSidebarVisible;
    [ObservableProperty] private bool _quickAppsTopVisible;
    /// <summary>Only meaningful while QuickAppsTopVisible is true — whether each bubble in the top
    /// row also shows its shortcut name underneath ("top_labeled" mode) or is icon-only ("top").</summary>
    [ObservableProperty] private bool _quickAppsTopShowLabels;

    /// <summary>Индикатор фоновой работы в статус-строке (рядом с «Диск: …»). Всё, что ходит на
    /// сетевой диск, обязано открывать здесь область на время работы — иначе для пользователя это
    /// выглядит как зависшая программа, ровно на что и жаловались.</summary>
    public BusyTracker Busy { get; } = new();

    public string CurrentRole { get; private set; } = "naladchik";
    public string CurrentTheme { get; private set; } = "light";
    public string CurrentPageId { get; private set; } = "search";

    public ObservableCollection<NavItem> NavItems { get; } = new();
    public ObservableCollection<QuickAppItem> QuickApps { get; } = new();
    /// <summary>История уведомлений и счётчик к ней. Заводится в конструкторе — ей нужна база.</summary>
    public NotificationCenter Notifications { get; private set; } = null!;

    public ObservableCollection<NotificationEntry> NotificationHistory => Notifications.History;

    private const int BannerAutoHideMs = 10000;
    /// <summary>Задача 3 — интервал fallback-опроса маркера ревизии, см. _revisionPollTimer.</summary>
    private static readonly TimeSpan RevisionPollInterval = TimeSpan.FromSeconds(75);

    /// <summary>How often the app re-checks for a new self-update after the one-time startup check —
    /// see StartTimers/_periodicUpdateCheckTimer. Deliberately not a user-facing setting (unlike
    /// sync_interval_min) — 30 minutes is frequent enough to notice a fresh release same-day without
    /// hammering GitHub/the update folder. Exposed as internal so a live UI test can temporarily swap
    /// in a shorter interval without touching the timer wiring itself.</summary>
    internal static TimeSpan PeriodicUpdateCheckInterval { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Как часто пересматривать таблицу QR-кодов (бета, см. FirmwareQrSweep). Настройкой
    /// намеренно не делается: ручка на то, что человек не видит, — это ещё один способ сломать
    /// программу и ни одного — её починить. Десять минут — это «залили прошивку, сходили за
    /// кофе, наклейка уже печатается без диска», и при этом холостой проход ничего не стоит.</summary>
    internal static TimeSpan QrSweepInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Как часто СПРАШИВАТЬ, не пора ли убрать локальные копии — не то же, что частота
    /// самой уборки (та в настройках, см. ConfigService.LocalCleanupMode).</summary>
    internal static TimeSpan LocalCleanupCheckInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Уборка локальных копий — МОЛЧА и ФОНОМ. Ни окна, ни подтверждения, ни
    /// строки состояния: человек эту работу не заказывал и не должен о ней узнавать.
    ///
    /// В Task.Run, в отличие от прохода QR рядом: здесь считаются размеры сотен папок и удаляются
    /// деревья файлов — файловая работа на потоке интерфейса и есть то самое «программа
    /// задумалась, когда что-то делает в фоне». Базы уборка не касается совсем: настройки
    /// читаются до ухода в фон, отметка пишется после возврата.</summary>
    private async Task RunLocalCacheCleanupAsync()
    {
        try
        {
            var policy = new LocalCacheCleanup.Policy(
                _services.Cfg.LocalCleanupMode(),
                _services.Cfg.LocalCleanupKeepDays(),
                _services.Cfg.LocalCleanupMaxGb());
            if (!LocalCacheCleanup.IsDue(policy, _services.Cfg.LocalCleanupLastRun(), DateTime.Now)) return;

            var root = ConfigService.LocalFw;
            await Task.Run(() => LocalCacheCleanup.Apply(LocalCacheCleanup.Build(root, policy, DateTime.Now)));

            // Отметка ставится ДАЖЕ если удалять было нечего: смысл её — «проверяли тогда-то»,
            // иначе на пустом кэше полный обход крутился бы каждый час.
            _services.Cfg.SetLocalCleanupLastRun(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        }
        catch
        {
            // Папка занята, прав нет, приложение закрывается — следующая проверка попробует снова.
            // Отметка при этом НЕ ставится: неудавшаяся уборка не должна считаться состоявшейся.
        }
    }

    /// <summary>Проход по таблице QR-кодов — МОЛЧА. Человеку он не адресован вовсе: строка в
    /// служебной таблице — не событие, о котором стоит сообщать, а ошибка здесь ничего не ломает:
    /// без сохранённого кода окно наклейки работает ровно как раньше, по живому диску.</summary>
    private void RunQrSweep()
    {
        try
        {
            FirmwareQrSweep.Run(_services.Db, Views.InstructionLabelWindow.QrOptions(_services),
                toUnc: path => Services.NetworkPathHelper.TryResolveUnc(path) ?? path);
        }
        catch
        {
            // База занята / файл заблокирован / приложение закрывается — следующий тик сделает то же самое.
        }
    }

    public MainWindowViewModel(AppServices services) : this(services, startBackgroundServices: true) { }

    internal MainWindowViewModel(AppServices services, bool startBackgroundServices)
    {
        _services = services;
        Notifications = new NotificationCenter(services.Db, services.Cfg);
        _services.RemoteAccess.Changed += OnRemoteAccessChanged;

        foreach (var (pageId, label, section) in RolesConfig.NavItems)
        {
            NavItems.Add(new NavItem(pageId, label, section));
        }

        // Секции бокового меню всегда раскрыты и не сворачиваются (см. SectionsCollapsible), так
        // что сохранённое состояние здесь ни при чём: прочитать его значило бы показать человеку
        // свёрнутую группу без способа её раскрыть. Настройка SidebarSetupExpanded из конфига не
        // выброшена — она пишется и читается прежним кодом и оживёт, если сворачивание вернут.
        _setupSectionExpanded = true;

        CurrentRole = _services.Cfg.CurrentRole();
        _sidebarCollapsedPreference = _services.Cfg.SidebarMenuCollapsed();
        RefreshSidebarExperiment();
        CurrentTheme = _services.Cfg.Theme();
        _suppressThemeToggleHandler = true;
        IsDarkTheme = CurrentTheme == "dark";
        _suppressThemeToggleHandler = false;

        CurrentAccent = AccentPalette.NormalizeStored(_services.Cfg.Accent());

        ApplyRole(CurrentRole);
        // Прозрачность стекла ставится ДО первого Apply: иначе окно на долю секунды показалось бы
        // с заводской альфой и перерисовалось — мигание на запуске, которое видно и раздражает.
        var glass = _services.Cfg.GlassOpacity();
        if (glass > 0) ThemeManager.GlassOpacity = GlassSurface.Clamp(glass);
        ThemeManager.Apply(CurrentTheme, CurrentAccent);
        ReloadSidebarApps();
        Navigate(FirstAllowedPageId(CurrentRole));

        // Пилюля статуса синхры и накопитель — показать актуальное состояние сразу, не дожидаясь
        // первого фонового тика (RefreshPendingChangesBanner сам зовёт RefreshSyncStatus).
        RefreshPendingChangesBanner();

        if (startBackgroundServices && !Services.FirmwareSandboxGuard.Active) StartTimers();
        if (startBackgroundServices && Services.FirmwareSandboxGuard.Active)
        {
            StartSandboxFirmwareQrPublication();
            _sandboxFirmwareQrTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
            _sandboxFirmwareQrTimer.Tick += (_, _) => StartSandboxFirmwareQrPublication();
            _sandboxFirmwareQrTimer.Start();
        }
    }

    private void StartSandboxFirmwareQrPublication()
    {
        var root = System.Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SOURCE") ?? "";
        var settings = _services.InstructionS3();
        if (!settings.CanPublish || string.IsNullOrWhiteSpace(root)) return;
        if (System.Threading.Interlocked.Exchange(ref _sandboxFirmwareQrRunning, 1) != 0) return;
        var records = _services.Db.GetFwVersions(includeArchived: true, includeRolledBack: true);
        _ = Task.Run(async () =>
        {
            try
            {
                var store = new FirmwareBinaryQrS3Store(settings);
                var ledger = new FirmwareBinaryQrLedger(System.IO.Path.Combine(ConfigService.AppData, "firmware-qr-published.json"));
                foreach (var record in records)
                {
                    try { await FirmwareBinaryQrAutoPublish.RunAsync(settings, record, root, true, store, ledger); }
                    catch (System.Exception ex) { AppLog.Warn(AppLog.AreaStore, "QR файла прошивки: " + ex.Message); }
                }
            }
            finally { System.Threading.Interlocked.Exchange(ref _sandboxFirmwareQrRunning, 0); }
        });
    }

    // ── Navigation ────────────────────────────────────────────────────────────

    [RelayCommand]
    private void Navigate(string pageId)
    {
        if (!_pageCache.ContainsKey(pageId) && !TryCreatePage(pageId, out _))
            return;

        CurrentPageId = pageId;
        CurrentPageContent = _pageCache[pageId];
        if (pageId == "search" && _pageCache[pageId] is SearchView searchView)
            searchView.RefreshIfActive();
        if (pageId == "newversions" && _pageCache[pageId] is NewVersionsView newVersionsView)
            newVersionsView.RefreshIfActive();
        if (pageId == "inspection" && _pageCache[pageId] is InspectionView inspectionView)
            inspectionView.RefreshIfActive();
        if (pageId == "hosting" && _pageCache[pageId] is HostingView hostingView)
            hostingView.RefreshIfActive();
        if (pageId == "network" && _pageCache[pageId] is NetworkSyncView networkView)
            networkView.RefreshIfActive();
        if (pageId == "tickets" && _pageCache[pageId] is TicketsView ticketsView)
        {
            ticketsView.RefreshIfActive();
            // Открыли страницу «Тикеты» — всё, что на ней сейчас видно, считается просмотренным:
            // сдвигаем watermark на самый свежий тикет и гасим бейдж (без всплывашки — это не новое
            // событие, оператор сам сюда пришёл).
            MarkTicketsSeen();
        }
        // Загрузка ПО / Параметры перечитывают справочники (типы шкафов, подтипы, контроллеры,
        // производители) — иначе в комбобоксах остаётся состояние на момент первой отрисовки
        // страницы, см. UploadView.RefreshIfActive.
        if (pageId == "upload" && _pageCache[pageId] is UploadView uploadView)
            uploadView.RefreshIfActive();
        if (pageId == "params" && _pageCache[pageId] is ParamsView paramsView)
            paramsView.RefreshIfActive();
        // «Чистка диска» переехала в Настройки: сбросом её списка находок при каждом заходе на
        // вкладку занимается сам SettingsView (см. SettingsView.Tab_Click).

        foreach (var item in NavItems)
            item.IsActive = item.PageId == pageId;
        IsSettingsActive = pageId == "settings";
        RefreshModerationBadge();
        RefreshTicketsBadge(notify: false);
    }

    /// <summary>Keeps the "Модерация прошивок" sidebar badge in sync with Settings→Прошивки→Модерация's
    /// own counter — refreshed on every navigation (cheap COUNT query) so it never goes stale after
    /// moderating a version and switching tabs, without needing a dedicated changed-event. Also
    /// notifies the administrator specifically (not just a passive badge) the moment the count goes
    /// up — i.e. a new firmware actually started needing moderation, not just "some still do".</summary>
    /// <summary>Счётчик на пункте «Баги прошивок» — сколько их ОТКРЫТО, а не сколько непрочитано.
    ///
    /// У «Тикетов» рядом счётчик считает непрочитанное: туда ходят читать переписку. У багов
    /// прошивок смысл другой — это очередь работы программиста, и ему важно «сколько висит», а не
    /// «сколько нового с моего последнего захода». Жалоба была ровно про отсутствие цифры:
    /// «счётчик тикетов по багам прошивок не показывает, сколько активных в левой панели».
    ///
    /// Закрытые не считаем, взятые в работу — считаем: пока баг не закрыт, он занимает место в
    /// очереди, и прятать его из счётчика значило бы показывать меньше работы, чем есть.</summary>
    /// <summary>Есть ли у багов прошивок свой пункт меню. Он заведён не для всех (только бета, и
    /// только программисту с администратором — см. RolesConfig), а от этого зависит, где их
    /// считать: там, где пункта нет, баги прошивок живут вкладкой на странице «Тикеты» и обязаны
    /// попадать в её счётчик.</summary>
    private bool HasFwBugsPage => NavItems.Any(n => n.PageId == "fwbugs");

    private void RefreshFwBugsBadge()
    {
        var item = NavItems.FirstOrDefault(n => n.PageId == "fwbugs");
        if (item is null) return;
        try
        {
            item.BadgeCount = _services.Db
                .GetTickets()
                .Count(t => t.Type == Core.Domain.TicketType.FwBug
                            && !string.Equals(t.Status, Core.Domain.TicketStatus.Closed, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            // Счётчик — удобство: не посчитался, значит пункт просто без цифры.
        }
    }

    private void RefreshModerationBadge()
    {
        var item = NavItems.FirstOrDefault(n => n.PageId == "newversions");
        if (item is null) return;
        try
        {
            var count = _services.Db.GetUnreleasedFwVersionsCount();
            item.BadgeCount = count;
            // «Модерация прошивок» переехала в свёрнутую секцию «ДЛЯ НАЛАДЧИКА» — её бейдж теперь
            // обязан всплывать на заголовок секции, иначе очередь модерации не видна вовсе, пока
            // секция закрыта.
            RecomputeSectionBadges();

            if (Core.Services.AppSessions.IsAdmin(CurrentRole) && _lastModerationCount.HasValue && count > _lastModerationCount.Value)
                ShowStatus($"Новая прошивка ожидает модерации (всего в очереди: {count})", 8000, NotificationCategory.FirmwareModeration);
            _lastModerationCount = count;
        }
        catch { /* best effort — badge just won't update this time */ }
    }

    // ── Тикеты: фоновый приём + бейдж/уведомление ───────────────────────────────
    // PullNewEvents раньше срабатывал ТОЛЬКО при открытии страницы «Тикеты», поэтому о тикете,
    // оставленном коллегой, оператор не узнавал, пока сам туда не заходил. Теперь тянем их тем же
    // фоном, что и конфиг (см. вызов в CheckForConfigUpdateAsync), и показываем счётчик на пункте
    // меню + всплывашку на КАЖДЫЙ прирост непросмотренных.

    /// <summary>Тянет новые события тикетов с диска и обновляет бейдж. DB-часть (InsertTicketIfMissing/
    /// ApplyTicketStatusIfNewer внутри PullNewEvents) идёт на потоке интерфейса — соединение SQLite одно
    /// и не потокобезопасно (см. HierarchyService), ровно так же тикеты синхронизирует TicketsView при
    /// открытии страницы. Тикеты малы и их немного, поэтому короткий поход на шару здесь допустим;
    /// _ticketSyncRunning гасит наложение тиков.</summary>
    private void SyncTicketsNow()
    {
        if (_ticketSyncRunning) return;
        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root) || !System.IO.Directory.Exists(root)) return;

        _ticketSyncRunning = true;
        using var activity = BeginSyncActivity("тикеты");
        try
        {
            TicketSyncService.FlushOutbox(_services, root, out var flushFailed);
            var applied = TicketSyncService.PullNewEvents(_services, root, out var pullFailed);
            if (flushFailed + pullFailed > 0)
                NoteSyncOutcome($"Тикеты: не удалось обработать файлов: {flushFailed + pullFailed}", isError: true);
            else
                NoteSyncOutcome(applied > 0 ? $"Тикеты: получено событий: {applied}" : null, isError: false);
            RefreshTicketsBadge(notify: true);
            // Приехало что-то новое, а страница тикетов открыта прямо сейчас — показываем это
            // сразу. Раньше открытый список молча оставался вчерашним до ухода со страницы и
            // возврата на неё, и исправляли это кнопкой «Обновить»; кнопки больше нет (бета), да и
            // быть её не должно: «сделать это автоматическими» — дословная просьба.
            if (applied > 0) ReloadOpenTicketsPage();
            // Тикет мог сменить статус на «в очереди на отправке нечего» — освежаем и пилюлю.
            RefreshSyncStatus();
        }
        catch { /* best effort — локальные тикеты всё равно видны, повтор на следующем тике */ }
        finally { _ticketSyncRunning = false; }
    }

    /// <summary>Перечитать строки страницы тикетов, если она открыта прямо сейчас. Страниц таких
    /// две — общие «Тикеты» и отдельные «Баги прошивок»: это один и тот же контрол в двух режимах,
    /// и приехавший с диска баг обязан появиться на обеих одинаково.
    ///
    /// Только строки: полный Activate() запустил бы со страницы встречный проход синхронизации, и
    /// два обмена ходили бы по кругу друг за другом.</summary>
    private void ReloadOpenTicketsPage()
    {
        if (CurrentPageId is not ("tickets" or "fwbugs")) return;
        if (_pageCache.TryGetValue(CurrentPageId, out var page) && page is TicketsView view)
            view.ReloadRows();
    }

    /// <summary>Обмен тикетами с хранилищем на хостинге — вторая половина синхронизации тикетов,
    /// см. TicketStorageSync. Сетевой диск и бакет тут независимы намеренно: у кого-то из двоих
    /// может не быть, и это не повод не синхронизироваться со вторым. Именно бакет и есть то
    /// единственное место, куда достаёт тот, кто тикеты чинит: сетевой диск конторы ему не виден.
    ///
    /// Ходит в сеть, поэтому асинхронно и БЕЗ ConfigureAwait(false) по всей цепочке до самой базы
    /// (см. TicketStorageSync.RunAsync): соединение SQLite одно и не потокобезопасно, работа с ним
    /// обязана остаться на потоке интерфейса, как и у синхронизации через диск выше.</summary>
    /// <param name="force">Человек нажал «Обновить» или открыл страницу «Тикеты» — идём в
    /// хранилище немедленно. Фоновые тики приходят каждые 75 секунд (опрос метки ревизии, см.
    /// RevisionPollInterval), и ходить в бакет так часто незачем: это платный хостинг, а тикеты —
    /// не то, что обязано доезжать за минуту. Поэтому фон соблюдает TicketStorageQuietPeriod.</param>
    public async Task SyncTicketsWithStorageAsync(bool force = false)
    {
        if (_ticketStorageSyncRunning) return;
        if (!force && DateTime.UtcNow - _lastTicketStorageSyncAt < TicketStorageQuietPeriod) return;

        // ЖУРНАЛЫ ЗАЛИВОК — своим каналом и ДО проверки бакета (см. LoaderDiagnostics).
        //
        // Именно до: ключей от бакета на цеховой машине может не быть вовсе, а журнал заливки нужен
        // как раз оттуда, где заливают. Поэтому диагностика ездит не бакетом, а страницей приёма
        // файлов, и выход из этого метода по «бакет не настроен» не должен её отменять.
        // Ошибку не показываем: это фоновая мелочь, человек её не просил и чинить ему нечего.
        _ = LoaderDiagnostics.FlushAsync(ConfigService.AppData,
            _services.Cfg.DiagnosticsDropUrl(), _services.Cfg.DiagnosticsDropCode());

        // ТИКЕТЫ — тем же каналом и по той же причине (см. Core/Services/TicketAutoDrop): жалоба
        // нужна тому, кто чинит программу, а он вне конторской сети, и ждать, пока кто-нибудь
        // вспомнит про кнопку «Выгрузить…», значит не узнать о поломке вовсе. Тоже ДО проверки
        // бакета: ключей от S3 на машине может не быть, а тикет завести могут как раз на ней.
        // Ошибку не показываем — фоновая работа обязана быть не слышна, очередь повторит сама.
        _ = TicketAutoDrop.FlushAsync(ConfigService.AppData,
            _services.Cfg.DiagnosticsDropUrl(), _services.Cfg.DiagnosticsDropCode());

        var storage = new S3TicketStorage(_services.Cfg.S3());
        // Ключей нет или выкладка выключена — ШТАТНОЕ состояние (см. S3Settings.CanPublish):
        // молча ничего не делаем, ровно как выкладка инструкций.
        if (!storage.CanSync) return;

        _ticketStorageSyncRunning = true;
        // Отметка ставится ДО прохода, а не после: медленный проход иначе разрешал бы следующий
        // сразу же, как только закончился.
        _lastTicketStorageSyncAt = DateTime.UtcNow;
        using var activity = BeginSyncActivity("тикеты в хранилище");
        try
        {
            var result = await TicketStorageSync.RunAsync(_services.Db, storage);

            if (!result.Ok)
            {
                NoteSyncOutcome($"Тикеты в хранилище: {result.Error}", isError: true);
                // Всплывашка — только на ПЕРЕХОД в неудачу, как у синхронизации через диск: бакет,
                // недоступный второй час, не должен гудеть каждый тик. Но и молчать нельзя —
                // молчащая синхронизация уже дважды стоила дней поисков (автообновление, автоотправка
                // конфига).
                if (!_ticketStorageLastFailed)
                {
                    _ticketStorageLastFailed = true;
                    // Формулировка начинается с того, что тикет НЕ ПОТЕРЯН. Прежняя («тикеты не
                    // синхронизируются с хранилищем: …») появлялась сразу после кнопки «Создать
                    // тикет» и читалась как «отправить не удалось» — хотя тикет к этому моменту уже
                    // записан и уехал на сетевой диск конторы, а не уехала только копия на хостинг.
                    ShowStatus($"Тикеты сохранены и ушли на сетевой диск. До хранилища на хостинге " +
                               $"копия пока не доехала: {result.Error}", 12000, NotificationCategory.TicketExchange);
                }
                return;
            }

            if (_ticketStorageLastFailed)
            {
                _ticketStorageLastFailed = false;
                ShowStatus("Синхронизация тикетов с хранилищем восстановлена", 6000, NotificationCategory.TicketExchange);
            }

            if (result.Failed > 0)
                NoteSyncOutcome($"Тикеты в хранилище: не разобрано объектов: {result.Failed}", isError: true);
            else if (!result.Quiet)
                NoteSyncOutcome($"Тикеты в хранилище: получено {result.Pulled}, отправлено {result.Pushed}", isError: false);

            if (result.Pulled > 0)
            {
                RefreshTicketsBadge(notify: true);
                // Страница открыта прямо сейчас — обновляем ТОЛЬКО строки (и на «Багах прошивок»
                // тоже: это та же страница в другом режиме, см. ReloadOpenTicketsPage).
                ReloadOpenTicketsPage();
            }
        }
        catch (Exception e)
        {
            NoteSyncOutcome($"Сбой обмена тикетами с хранилищем: {e.Message}", isError: true);
        }
        finally
        {
            _ticketStorageSyncRunning = false;
        }
    }

    /// <summary>Тикеты, видимые ТЕКУЩЕЙ роли (администратор — все, остальные — только свои, по имени
    /// Windows/AD, тот же фильтр, что в TicketsView), у которых что-то поменялось (UpdatedAt) после
    /// последнего просмотра страницы. Ставит бейдж на пункт «Тикеты» и, если непросмотренных стало
    /// БОЛЬШЕ (пришло новое), негромко уведомляет — на каждый тик подряд об одном и том же не гудит.</summary>
    private void RefreshTicketsBadge(bool notify)
    {
        var item = NavItems.FirstOrDefault(n => n.PageId == "tickets");
        try
        {
            // «Тикеты» теперь находятся в настройках и могут отсутствовать в NavItems.
            // Счётчик багов прошивок живёт отдельно и обязан обновляться без этого пункта.
            RefreshFwBugsBadge();
            RecomputeSectionBadges();
            if (item is null) return;
            var lastSeen = _services.Cfg.TicketsLastSeenAt();
            var me = _services.CurrentUserName;
            // Кто что видит, спрашиваем у ЕДИНСТВЕННОГО правила — TicketVisibility.CanSee, того же,
            // по которому строится сама страница. Здесь стояла своя копия («администратор — все,
            // остальные — свои»), и она уже разъехалась с правилом: баги прошивок видны всем ролям,
            // но чужой баг в бейдж наладчику не попадал — тикет на странице есть, цифры нет.
            var unseen = TicketBoard.UnseenCount(_services.Db.GetTickets(), CurrentRole, me, lastSeen, HasFwBugsPage);

            item.BadgeCount = unseen;
            RecomputeSectionBadges();

            if (notify && _lastUnseenTickets.HasValue && unseen > _lastUnseenTickets.Value && unseen > 0)
                ShowStatus(unseen == 1 ? "Новый тикет — нажмите «Показать»" : $"Новые тикеты/изменения: {unseen} — нажмите «Показать»",
                    8000, NotificationCategory.TicketsChanged, reopen: () => Navigate("tickets"));
            _lastUnseenTickets = unseen;
        }
        catch { /* best effort — бейдж просто не обновится в этот раз */ }
    }

    /// <summary>«Наклейки» и «Сформировать паспорт» в секции «ДЛЯ НАЛАДЧИКА» — окна, а не страницы,
    /// в эксперименте скрыты у программиста. Без эксперимента сохраняется прежняя видимость.
    /// Отдельное свойство учитывается и при проверке пустоты секции (SetupSectionVisible).</summary>
    public bool SetupToolsVisible => RolesConfig.ShowSidebarTools(CurrentRole, SidebarExperimentEnabled);

    /// <summary>Сумма непросмотренных по всем пунктам свёрнутых секций — заголовок секции показывает
    /// её, пока та свёрнута. Иначе пришедшее событие ставит бейдж на пункт, которого на экране нет.</summary>
    private void RecomputeSectionBadges()
    {
        MoreSectionBadgeCount = NavItems.Where(n => n.Section == NavSection.More && n.IsVisible).Sum(n => n.BadgeCount);
        SetupSectionBadgeCount = NavItems.Where(n => n.Section == NavSection.Setup && n.IsVisible).Sum(n => n.BadgeCount);
        SetupSectionVisible = NavItems.Any(n => n.Section == NavSection.Setup && n.IsVisible) || SetupToolsVisible;
        DevSectionVisible = NavItems.Any(n => n.Section == NavSection.Dev && n.IsVisible);
    }

    /// <summary>Секцию раскрыли/свернули — запомнить. Единственное состояние сайдбара, которое
    /// переживает перезапуск: см. ConfigService.SidebarSetupExpanded.</summary>
    partial void OnSetupSectionExpandedChanged(bool value)
    {
        try { _services.Cfg.SetSidebarSetupExpanded(value); }
        catch (Exception) { /* не смогли записать настройку — на работу секции это не влияет */ }
    }

    /// <summary>IAppHost — TicketsView зовёт после того, как показал страницу (и подтянул новые
    /// события с диска), чтобы пометка «просмотрено» ставилась по актуальному списку.</summary>
    public void OnTicketsViewed() => MarkTicketsSeen();

    /// <summary>Открыли страницу «Тикеты» — сдвигаем watermark на самый свежий видимый тикет (всё, что
    /// на ней сейчас показано, считается просмотренным) и гасим бейдж без всплывашки.</summary>
    private void MarkTicketsSeen()
    {
        try
        {
            var me = _services.CurrentUserName;
            var isAdmin = Core.Services.AppSessions.IsAdmin(CurrentRole);
            var newest = _services.Db.GetTickets()
                .Where(t => isAdmin || string.Equals(t.CreatedBy, me, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.UpdatedAt)
                .OrderBy(s => s, StringComparer.Ordinal)
                .LastOrDefault() ?? "";
            if (!string.IsNullOrEmpty(newest)) _services.Cfg.SetTicketsLastSeenAt(newest);
        }
        catch { /* не смогли — бейдж просто не сбросится до следующего открытия */ }
        RefreshTicketsBadge(notify: false);
    }

    // ── Пилюля статуса синхронизации (статус-строка) ────────────────────────────
    // Отдельный от Busy индикатор именно про синхру (тикет коллеги: «отделить анимацию синхронизации
    // конфига от анимации поиска, добавить иконку в виде скруглённых стрелок, ошибку — красными
    // стрелками / восклицательным знаком в оранжевом треугольнике»). Приоритет состояний:
    // идёт синхра → ошибка → есть неотправленное → всё синхронизировано.

    /// <summary>Отмечает начало операции синхронизации: пилюля переходит в «крутящиеся стрелки», пока
    /// scope не освобождён. Считает вложенно (несколько синхр разом — нормально), поэтому int-счётчик,
    /// а не bool.
    ///
    /// <paramref name="stage"/> — что именно синхронизируется («Приём конфига с диска», «Тикеты»…);
    /// попадает в подсказку пилюли. Синхронизация НЕ занимает индикатор фоновой работы (Busy) внизу:
    /// он остался за видимой работой страницы — поиском, копированием, сборкой PDF. Раньше обе
    /// работы делили одну полоску, и во время поиска снизу мог висеть текст про синхру — ровно
    /// жалоба «отделить анимацию синхронизации от анимации поиска».</summary>
    private IDisposable BeginSyncActivity(string? stage = null)
    {
        _syncActivity++;
        if (!string.IsNullOrEmpty(stage)) _syncStages.Add(stage!);
        RefreshSyncStatus();
        return new SyncActivityScope(this, stage);
    }

    /// <summary>IAppHost — то же самое для страниц (ручная синхронизация с «Сетевых дисков» и из
    /// Настроек): крутит пилюлю, а не полоску поиска.</summary>
    public IDisposable BeginSync(string stage) => BeginSyncActivity(stage);

    /// <summary>IAppHost — итог ручной синхронизации со страницы: ошибка красит пилюлю (и держится до
    /// следующего удачного тика), успех её гасит.</summary>
    public void NoteSyncResult(string? message, bool isError) => NoteSyncOutcome(message, isError);

    /// <summary>Что синхронизируется прямо сейчас — по строке на каждый живой scope; в подсказке
    /// показывается последняя начатая (как и в BusyTracker).</summary>
    private readonly List<string> _syncStages = new();

    private sealed class SyncActivityScope(MainWindowViewModel owner, string? stage) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner._syncActivity--;
            if (!string.IsNullOrEmpty(stage)) owner._syncStages.Remove(stage!);
            owner.RefreshSyncStatus();
        }
    }

    /// <summary>Итог одного синхро-тика: запомнить ошибку (пилюля станет «ошибка») либо стереть её
    /// (успех). Плюс в подробном режиме синхронизации (Сетевые диски → «Подробный режим») пишет в
    /// статус-строку, ЧТО именно синхронизировалось — обычно всё это происходит молча.</summary>
    private void NoteSyncOutcome(string? message, bool isError)
    {
        if (isError) _syncLastError = message;
        else _syncLastError = null;

        // НЕУДАЧИ СИНХРОНИЗАЦИИ — в журнал всегда, независимо от «подробного режима» ниже. Этот
        // метод — единственное место, через которое проходит итог каждого тика обмена (приём,
        // отправка, автоотправка), и до журнала неудача жила ровно до следующего тика: пилюля
        // перекрашивалась обратно, и вопрос «почему у коллеги не видно моих прошивок» снова
        // оставался без следов.
        if (isError && !string.IsNullOrEmpty(message)) AppLog.Warn(AppLog.AreaSync, message!);

        if (_services.Cfg.SyncVerbose() && !string.IsNullOrEmpty(message))
            ShowStatus((isError ? "⚠ " : "⟳ ") + message, isError ? 8000 : 4000,
                NotificationCategory.ConfigExchange, record: false);

        RefreshSyncStatus();
    }

    /// <summary>Пересчитывает состояние пилюли по приоритету и собирает подсказку. Дёшево (пара
    /// запросов COUNT + чтение настроек) — зовётся из каждой точки, где синхро-состояние могло
    /// поменяться.</summary>
    private void RefreshSyncStatus()
    {
        int outbox = 0;
        try { outbox = _services.Db.GetTicketOutbox().Count; } catch { /* БД занята — ноль, поправится на след. тике */ }
        var pendingLocal = PendingChangesCount + outbox;

        string state;
        string tip;
        if (_syncActivity > 0)
        {
            state = "syncing";
            tip = _syncStages.Count > 0
                ? $"Идёт синхронизация с сетевым диском: {_syncStages[^1]}"
                : "Идёт синхронизация с сетевым диском…";
        }
        else if (_syncLastError is not null)
        {
            state = "error";
            tip = "Ошибка синхронизации: " + _syncLastError + "\nПовторится автоматически. Открыть «Сетевые диски» →";
        }
        else if (pendingLocal > 0)
        {
            state = "pending";
            var parts = new List<string>();
            if (PendingChangesCount > 0) parts.Add($"правок справочника/тегов: {PendingChangesCount}");
            if (outbox > 0) parts.Add($"событий тикетов: {outbox}");
            tip = "Ожидает отправки на диск (" + string.Join(", ", parts) + ").\nОткрыть «Сетевые диски» →";
        }
        else
        {
            state = "synced";
            var last = _services.Cfg.ConfigLastSyncedAt();
            var when = last.Length >= 16 ? last[..16].Replace('T', ' ') : last;
            tip = string.IsNullOrEmpty(when) ? "Синхронизировано с сетевым диском" : $"Синхронизировано · последний приём: {when}";
            tip += "\nОткрыть «Сетевые диски» →";
        }

        SyncStatusState = state;
        SyncStatusTooltip = tip;
    }

    /// <summary>Клик по пилюле статуса — открывает «Сетевые диски» (там таймстемпы приёма/отправки,
    /// ревизия, конфликты и переключатель подробного режима синхронизации).</summary>
    [RelayCommand]
    private void ShowSyncDetails() => Navigate("network");

    private bool TryCreatePage(string pageId, out object? page)
    {
        page = pageId switch
        {
            "search" => new SearchView(_services, this),
            "inspection" => new InspectionView(_services, this),
            "newversions" => new NewVersionsView(_services, this),
            "upload" => new UploadView(_services, this),
            "instructions" => new InstructionQueueView(_services, this),
            "params" => new ParamsView(_services, this),
            "settings" => new SettingsView(_services, this),
            "network" => new NetworkSyncView(_services, this),
            // Та же страница, но открытая сразу багами прошивок и без пилюль — отдельный пункт
            // меню для программиста (бета 2.0, см. RolesConfig).
            "fwbugs" => new TicketsView(_services, this, fwBugsOnly: true),
            "hosting" => new HostingView(_services, this),
            // Только бета — пункт меню заведён лишь в бета-раскладке (RolesConfig).
            "mobile" => new MobileAccessView(_services, this),
            "tickets" => new TicketsView(_services, this),
            _ => null,
        };
        if (page is null) return false;
        _pageCache[pageId] = page;
        return true;
    }

    // ── Roles ─────────────────────────────────────────────────────────────────

    public void ApplyRole(string role)
    {
        CurrentRole = role;
        RoleLabel = RolesConfig.RoleLabel(role);
        CurrentUserLabel = _services.CurrentUserName;
        var allowed = RolesConfig.RoleAccess.GetValueOrDefault(role, new HashSet<string>());
        RefreshSidebarRoleVisibility();
        SettingsVisible = allowed.Contains("settings");
        // Роль сменилась — пункты секций появились/исчезли: пересчитать и заголовочные бейджи, и
        // «показывать ли секцию вообще».
        RecomputeSectionBadges();

        // Redirect to the first page this role actually has access to if the current page is no
        // longer allowed for the new role — landing on "search" regardless (the old behavior) sent
        // "programmer" (allowed = upload, params only) to a page it can't see, with no active nav
        // button to show for it.
        if (!allowed.Contains(CurrentPageId))
            Navigate(FirstAllowedPageId(role));

        // Settings' own tab/field visibility (see SettingsView.ApplyRoleVisibility) is role-dependent
        // TOO, on top of the whole page being allowed/not — and unlike other pages that just get
        // re-rendered wholesale on next Navigate, this one can still be the CURRENT page across a role
        // switch (both administrator and naladchik/programmer can reach "settings" now), so it needs
        // an explicit refresh here rather than relying on Navigate to have re-created it.
        if (_pageCache.TryGetValue("settings", out var settingsPage) && settingsPage is SettingsView settingsView)
            settingsView.ApplyRoleVisibility();

        RefreshConfigSync();
    }

    private static string FirstAllowedPageId(string role)
    {
        var allowed = RolesConfig.RoleAccess.GetValueOrDefault(role, new HashSet<string>());
        foreach (var (pageId, _, _) in RolesConfig.NavItems)
            if (allowed.Contains(pageId)) return pageId;
        return "search";
    }

    public void SwitchRole(string role)
    {
        CurrentRole = role;
        _services.Cfg.SetRole(role);
        ApplyRole(role);
    }

    // ── Theme ─────────────────────────────────────────────────────────────────

    public string ThemeLabel => IsDarkTheme ? "Тёмная тема" : "Светлая тема";

    partial void OnIsDarkThemeChanged(bool value)
    {
        OnPropertyChanged(nameof(ThemeLabel));
        if (_suppressThemeToggleHandler) return;
        CurrentTheme = value ? "dark" : "light";
        _services.Cfg.SetTheme(CurrentTheme);
        ThemeManager.Apply(CurrentTheme, CurrentAccent);
    }

    /// <summary>Выбранный цвет. Здесь он только запоминается, чтобы передать его в ThemeManager при
    /// смене темы: сам выбор цвета живёт в Настройках (см. SettingsView), а не в сайдбаре — с
    /// палитрой это полноценная настройка, а не одна кнопка.</summary>
    public string CurrentAccent { get; private set; } = AccentPalette.DefaultHex;

    // ── Status bar ────────────────────────────────────────────────────────────

    /// <summary>Показ строки состояния и история подчиняются подписке «В программе».
    /// Событие сначала передаётся в центр: подписка на почту проверяется независимо.
    /// record=false оставляет только строку состояния для диагностических логов.</summary>
    public void ShowStatus(string message, int ms = 4000, NotificationCategory category = NotificationCategory.UserActions,
        Action? reopen = null, bool record = true)
    {
        // Mail and application display have independent subscriptions.
        if (record && !string.IsNullOrEmpty(message)) AddNotification(message, category, reopen);
        if (!_services.Cfg.IsNotificationCategoryEnabled(category)) return;
        StatusMessage = message;
        _statusClearTimer?.Stop();
        _statusClearTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        _statusClearTimer.Tick += (_, _) =>
        {
            StatusMessage = "";
            _statusClearTimer!.Stop();
        };
        _statusClearTimer.Start();
    }

    // ── Notification center ───────────────────────────────────────────────────
    // Every ShowStatus() call and every banner appearance lands here — a status-bar message that
    // flashed for 4-8 seconds, or a banner that auto-hides after BannerAutoHideMs, is still visible
    // afterwards via the "Уведомления" sidebar button, not gone the moment nobody was looking.

    /// <summary>Передать событие независимо от показа баннера. Центр проверяет почту и историю
    /// отдельно; вызывающий код проверяет IsNotificationCategoryEnabled только для *BannerVisible.</summary>
    private void AddNotification(string text, NotificationCategory category, Action? reopen = null, bool reopenIsModal = false) =>
        Notifications.Add(text, category, reopen, reopenIsModal);

    /// <summary>Interactive banners (update available, firmware update available) get 10 seconds
    /// before hiding themselves — long enough to read, short enough not to sit there forever if the
    /// user just doesn't act on it. Reopening from history brings the same interactive banner back
    /// rather than just repeating its text, so "Обновить сейчас" is still one click away.</summary>
    private void ScheduleBannerAutoHide(Action hide)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(BannerAutoHideMs) };
        timer.Tick += (_, _) => { timer.Stop(); hide(); };
        timer.Start();
    }

    /// <summary>⚠️ Счётчик здесь НЕ обнуляется. Раньше обнулялся — и это была ровно та жалоба, что
    /// «из счётчика убирается не только прочитанное»: достаточно было нажать колокольчик и тут же
    /// закрыть окно. Теперь каждая запись гасит себя сама в тот момент, когда её показали в списке
    /// (NotificationHistoryWindow.NotificationRow_Loaded).</summary>
    [RelayCommand]
    private void ShowNotificationHistory()
    {
        var win = new NotificationHistoryWindow(Notifications, _services.Cfg) { Owner = Application.Current.MainWindow };
        win.ShowDialog();
    }

    // ── Startup timers (mirrors app.py's exact sequence) ─────────────────────

    private async void OnRemoteAccessChanged()
    {
        SyncTicketsNow();
        await SyncTicketsWithStorageAsync(force: true);
        ReloadOpenTicketsPage();
        if (_services.RemoteAccess.LastError is { } error) ShowStatus(error);
    }

    private void StartTimers()
    {
        // Access offers and remote closure must travel while the ticket page is open or
        // this machine hosts a session, independently of the ordinary five-minute quiet period.
        _remoteAssistSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _remoteAssistSyncTimer.Tick += async (_, _) =>
        {
            if (!_services.RemoteAccess.IsHostingAny && CurrentPageId is not ("fwbugs" or "tickets")) return;
            SyncTicketsNow();
            await SyncTicketsWithStorageAsync(force: true);
            ReloadOpenTicketsPage();
        };
        _remoteAssistSyncTimer.Start();
        // 1000ms once: ensure disk folder structure exists. Deliberately BEFORE the 1500ms sync tick
        // below (was 2000ms/after, until live-testing Task 3 exposed the race that ordering caused —
        // see EnsureHierarchy's own doc): EnsureStructure silently auto-moves top-level unrecognised
        // names into «Неизвестное» as a side effect, so if CheckForUnknownItems' scan (part of
        // RunSync) ran first, its list could reference a path that got moved out from under it a
        // moment later, and the operator's very first unknown-items banner would already be stale
        // before they ever clicked "Показать". Running structure-and-cleanup first means the first
        // scan the operator sees reflects reality: only genuinely still-unresolved items.
        _hierarchy2sTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        _hierarchy2sTimer.Tick += async (_, _) =>
        {
            _hierarchy2sTimer!.Stop();
            await EnsureHierarchyAsync();
        };
        _hierarchy2sTimer.Start();

        // 1500ms once (always), then every sync_interval_min minutes — unless it's 0, which means
        // "periodic auto-sync disabled on this machine" (see ConfigService.SyncIntervalMin); the
        // one-time startup sync above still runs regardless, only the repeat is skipped.
        _sync1500msTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _sync1500msTimer.Tick += async (_, _) =>
        {
            _sync1500msTimer!.Stop();
            await RunSyncAsync();
            var minutes = _services.Cfg.SyncIntervalMin();
            if (minutes <= 0) return;
            _syncRepeatTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(minutes) };
            _syncRepeatTimer.Tick += async (_, _) => await RunSyncAsync();
            _syncRepeatTimer.Start();
        };
        _sync1500msTimer.Start();

        // A self-update from a previous run may have failed silently after this process had already
        // closed (network share denied the file move, AV briefly locked the staged .exe, etc.) — see
        // AppUpdateService.InstallAndRestart. Surface it now instead of leaving it invisible.
        var lastUpdateError = AppUpdateService.TakeLastUpdateError();
        if (lastUpdateError is not null)
        {
            AddNotification($"Автообновление не удалось: {lastUpdateError}", NotificationCategory.AppUpdateStatus);
            // И в durable-журнал: уведомление показывается один раз и стирается, а «Проверка
            // компьютера» читает именно update-check.log. Без этой строки провал переноса .exe
            // (недоступная на запись папка программы, AV заблокировал staged-файл) не всплывал в
            // отчёте ничем — ровно тот случай, когда «у всех ставится само, а у меня нет».
            AppUpdateService.LogSourceFailure($"Прошлое автообновление не установилось: {lastUpdateError}");
        }

        // 2500ms once: check for app updates (folder if configured, else GitHub — see AppUpdateService).
        // Then, while the app stays open, re-check every PeriodicUpdateCheckInterval — a release that
        // ships after the app was already running used to only surface the next time someone
        // restarted it. One timer, reused for every tick (not a new thread/timer per check).
        _updateCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
        _updateCheckTimer.Tick += async (_, _) =>
        {
            _updateCheckTimer!.Stop();
            await CheckForAppUpdatesAsync();

            _periodicUpdateCheckTimer = new DispatcherTimer { Interval = PeriodicUpdateCheckInterval };
            _periodicUpdateCheckTimer.Tick += async (_, _) => await CheckForAppUpdatesAsync();
            _periodicUpdateCheckTimer.Start();
        };
        _updateCheckTimer.Start();

        // 2200ms once: показ окна «Что нового» после автообновления — сравнивает версию, которую эта
        // машина уже "видела" (ConfigService.LastWhatsNewShownVersion), с текущей CurrentVersionText.
        // Специально ДО проверки обновлений выше (2500ms) — это два независимых действия (одно про
        // версию, на которой приложение только что запустилось, другое про версию, которая ещё
        // только появится), незачем ставить одно в зависимость от таймингов другого. Не требует
        // сети/диска обновлений — GetReleaseNotesAsync внутри сама переживает недоступность GitHub.
        _whatsNewCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2200) };
        _whatsNewCheckTimer.Tick += async (_, _) =>
        {
            _whatsNewCheckTimer!.Stop();
            await CheckWhatsNewAsync();
        };
        _whatsNewCheckTimer.Start();

        // 3000ms once: check whether any locally cached firmware has a newer version on the server.
        _fwUpdateCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3000) };
        _fwUpdateCheckTimer.Tick += async (_, _) =>
        {
            _fwUpdateCheckTimer!.Stop();
            await CheckForFirmwareUpdatesAsync();
        };
        _fwUpdateCheckTimer.Start();

        // 4000ms один раз, дальше каждые QrSweepInterval: привести таблицу
        // QR-кодов в соответствие с базой — завести коды новым версиям, перестроить те, у кого
        // сменилась ссылка, убрать коды откаченных и архивных (см. FirmwareQrSweep).
        //
        // После тика приёма конфига и синхронизации не выстраивается нарочно: проход сам по себе
        // дешёвый и сам разберётся, что изменилось (на совпавшем отпечатке в базу не пишется ничего),
        // а строить его на чужих событиях значило бы вернуться к тому самому «ловить события руками»,
        // от которого таблица и уходит (см. FirmwareQrCodes).
        //
        // Сети и диска проход не трогает вовсе, поэтому идёт прямо здесь, без Task.Run: это
        // короткие запросы к SQLite и по хэшу на версию, а база в этом приложении живёт на потоке
        // интерфейса (так же работают соседние тики).
        _qrSweepTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(4000) };
        // Один обработчик на все тики: первый приходит через 4 секунды после запуска, дальше
        // интервал подменяется на рабочий прямо в обработчике (DispatcherTimer перезаводит
        // отсчёт сам). Соседние таймеры здесь устроены иначе — «остановиться и завести второй
        // таймер на повтор», — но там у разового и у повторного тика РАЗНАЯ работа; здесь она
        // одна и та же, и второй подписчик означал бы только лишний вызов на каждом тике.
        _qrSweepTimer.Tick += (_, _) =>
        {
            RunQrSweep();
            if (_qrSweepTimer!.Interval != QrSweepInterval) _qrSweepTimer.Interval = QrSweepInterval;
        };
        _qrSweepTimer.Start();

        // 9000ms один раз, дальше раз в час — УБОРКА ЛОКАЛЬНЫХ КОПИЙ
        // прошивок по настроенной частоте (см. LocalCacheCleanup и ConfigService.LocalCleanupMode).
        //
        // Час — это не частота уборки, а частота ПРОВЕРКИ «не пора ли»: сама она ходит раз в
        // неделю/месяц, но программу держат открытой сутками, и проверять только при запуске значило
        // бы не убираться вовсе у тех, кто её не закрывает. Холостая проверка — сравнение двух дат.
        _localCleanupTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(9000) };
        _localCleanupTimer.Tick += async (_, _) =>
        {
            if (_localCleanupTimer!.Interval != LocalCleanupCheckInterval)
                _localCleanupTimer.Interval = LocalCleanupCheckInterval;
            await RunLocalCacheCleanupAsync();
        };
        _localCleanupTimer.Start();

        // 3500ms once, then every sync_interval_min minutes: pull+apply a newer shared config
        // automatically — settings are 100% local-only by design (see ConfigSyncService.
        // SkipSettingsKeys), so applying without a confirmation click is safe.
        _configCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3500) };
        _configCheckTimer.Tick += async (_, _) =>
        {
            _configCheckTimer!.Stop();
            await CheckForConfigUpdateAsync();
            var minutes = _services.Cfg.SyncIntervalMin();
            if (minutes <= 0) return;
            _configPullRepeatTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(minutes) };
            _configPullRepeatTimer.Tick += async (_, _) => await CheckForConfigUpdateAsync();
            _configPullRepeatTimer.Start();
        };
        _configCheckTimer.Start();

        // Задача 3: лёгкий fallback-опрос маркера ревизии — работает НЕЗАВИСИМО от sync_interval_min
        // (может быть 0, т.е. периодика приёма выключена пользователем) на собственном фиксированном
        // малом интервале, потому что сама проверка дешёвая, пока ревизия не выросла (см.
        // ConfigSyncService.ReadShared — читает только маленький незашифрованный маркер, не весь
        // конфиг). Переиспользует тот же CheckForConfigUpdateAsync, что и остальные тики приёма —
        // _configSyncRunning guard внутри него не даёт им наложиться друг на друга.
        _revisionPollTimer = new DispatcherTimer { Interval = RevisionPollInterval };
        _revisionPollTimer.Tick += async (_, _) => await CheckForConfigUpdateAsync();
        _revisionPollTimer.Start();

        // СЕАНС РАБОТЫ: отметиться живым и посмотреть, не завершил ли его администратор (см.
        // Core/Services/AppSessions.cs и вкладку «Сеансы» в Настройках).
        //
        // Свой таймер, а не довесок к тику синхронизации выше, по одной причине: периодический
        // приём конфига выключается настройкой (sync_interval_min = 0), и на такой машине сеанс
        // перестал бы отмечаться вовсе — то есть в списке у администратора вечно висел бы «не
        // отвечает» ровно у тех, кого он и собирался отключить. Интервал при этом того же порядка
        // (минуты): отметки доставляются отдельным лёгким файлом, не затрагивая общий конфиг.
        //
        // Запись идёт в SQLite на потоке интерфейса, как и соседние тики: это один UPDATE по
        // первичному ключу, уходить ради него в фон не за чем.
        _sessionTimer = new DispatcherTimer { Interval = Core.Services.AppSessions.HeartbeatInterval };
        _sessionTimer.Tick += (_, _) => SessionTick();
        _sessionTimer.Start();

        // Только sessions.json, независимо от полного обмена и heartbeat. Метаданные и чтение
        // выполняются работником с ограниченным ожиданием, без доступа к общей SQLite из фона.
        _sessionTerminationTimer = new DispatcherTimer { Interval = AppSessions.TerminationPollInterval };
        _sessionTerminationTimer.Tick += async (_, _) => await PollSessionTerminationAsync();
        _sessionTerminationTimer.Start();

        // FileSystemWatcher на Конфиг\revision.json — best-effort триггер «по изменению» (Задача 3),
        // ДОПОЛНЕНИЕ к опросу выше, а не замена: по SMB он ненадёжен (событие может не долететь,
        // задвоиться или прийти с задержкой) — если событие не пришло, следующий тик
        // _revisionPollTimer/_configPullRepeatTimer всё равно всё увидит.
        SetupConfigWatcher();

        RefreshPendingChangesBanner();
    }

    /// <summary>Уже сказали человеку, что его сеанс завершён, но выход отложен долгой операцией.
    /// Один раз: проверка приходит каждые 10 секунд, а заливка идёт минуты — повторять одно и то
    /// же значило бы отвлекать наладчика от контроллера именно тогда, когда нельзя.</summary>
    private bool _sessionEndDeferredAnnounced;

    /// <summary>ОТМЕТИТЬСЯ ЖИВЫМ И ПРОВЕРИТЬ, НЕ ЗАВЕРШЁН ЛИ СЕАНС. Зовётся по таймеру (см.
    /// StartTimers).
    ///
    /// Обычный выход ждёт долгую операцию по общим правилам AppSessions; принудительный
    /// обходит отсрочку. Частый канал проверяет завершение независимо от этого обмена.</summary>
    private void SessionTick()
    {
        try
        {
            _services.Db.HeartbeatSession(_services.SessionId, _services.CurrentUserName);
            _ = Task.Run(() =>
            {
                try
                {
                    var root = _services.Cfg.RootPath();
                    ConfigSyncService.PushOwnSessions(_services, root);
                    ConfigSyncService.PullForeignSessions(_services, root);
                }
                catch { }
            });

            CheckSessionTermination();
        }
        catch (Exception ex)
        {
            AppLog.Error(AppLog.AreaSync, $"тик сеанса не прошёл: {ex.Message}");
        }
    }

    private async Task PollSessionTerminationAsync()
    {
        if (_sessionTerminationPolling || _sessionShutdownStarted) return;
        _sessionTerminationPolling = true;
        try
        {
            var root = _services.Cfg.RootPath();
            if (!string.IsNullOrEmpty(root))
            {
                var rows = await _sessionTerminationPoller.PollAsync(ConfigSyncService.SessionsPathFor(root));
                // Нужна только команда своему запуску; список всех сеансов и heartbeat оставляем
                // трёхминутному обмену. Слияние в SQLite делаем после await на потоке интерфейса.
                var own = rows?.Where(s => s.SessionId == _services.SessionId).ToList();
                if (own is { Count: > 0 }) _services.Db.MergeSessions(own);
            }
        }
        catch { /* Частый опрос не превращает недоступную шару в поток ошибок журнала. */ }
        finally { _sessionTerminationPolling = false; }
        // Модальное уведомление обычного выхода качает Dispatcher. Освобождаем флаг заранее,
        // чтобы следующий опрос мог получить усиленную команду, даже пока это окно открыто.
        CheckSessionTermination();
    }

    private void CheckSessionTermination()
    {
        if (_sessionShutdownStarted) return;
        try
        {
            var mine = _services.Db.FindSession(_services.SessionId);
            if (mine is null || string.IsNullOrEmpty(mine.EndedAt) || !string.IsNullOrEmpty(mine.ClosedAt))
                return;

            if (Core.Services.AppSessions.ShutdownDelayReason(mine, _services.Operations.Active) is { } wait)
            {
                if (_sessionEndDeferredAnnounced) return;
                _sessionEndDeferredAnnounced = true;
                ShowStatus(Core.Services.AppSessions.TerminationDeferredNotice(mine, wait),
                    ms: 15000, category: NotificationCategory.UserActions);
                return;
            }

            if (mine.EndImmediately)
            {
                _sessionShutdownStarted = true;
                // Окно не спрашивает подтверждения и не удерживает сеанс до нажатия «ОК».
                // Сначала вооружаем жёсткий выход: даже ошибка записи closed_at не отменит его.
                ForcedSessionExit.Start(mine);
                _services.Db.CloseSession(_services.SessionId);
                var sessions = _services.Db.GetSessions();
                var root = _services.Cfg.RootPath();
                var keepDays = _services.Cfg.SessionKeepDays();
                var originId = _services.Db.UsageOriginId();
                _ = Task.Run(() =>
                {
                    try { ConfigSyncService.PushSessions(root, sessions, keepDays, originId); }
                    catch { }
                });
                return;
            }

            // Обычное уведомление модальное, но НЕ закрывает частый канал: пока человек читает
            // его, супер-администратор всё ещё может прислать принудительное завершение.
            if (_sessionTerminationNoticeOpen) return;
            _sessionTerminationNoticeOpen = true;
            try
            {
                AppMessageBox.Show(Core.Services.AppSessions.TerminationNotice(mine),
                    "Сеанс завершён", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally { _sessionTerminationNoticeOpen = false; }
            if (_sessionShutdownStarted) return;
            _services.Db.CloseSession(_services.SessionId);
            _sessionShutdownStarted = true;
            _ = Task.Run(() =>
            {
                try { ConfigSyncService.PushOwnSessions(_services, _services.Cfg.RootPath()); }
                catch { }
            });

            AppLog.Info(AppLog.AreaSync,
                $"сеанс завершён администратором ({mine.EndedBy}) — выходим");
            // Честный выход, а не сворачивание в трей: сеанс завершили, и программа, оставшаяся
            // висеть значком, продолжала бы писать в общие данные ровно так же.
            MainWindow.ForceRealExit = true;
            System.Windows.Application.Current?.Shutdown();
        }
        catch (Exception ex)
        {
            // Сеансы — надстройка над работой, а не условие её: не записалось/не прочиталось —
            // программа работает дальше, следующий тик попробует снова.
            AppLog.Error(AppLog.AreaSync, $"тик сеанса не прошёл: {ex.Message}");
        }
    }

    /// <summary>Пересоздаёт наблюдатель за Конфиг\revision.json на текущем root_path. Best-effort:
    /// сетевая шара может не поддерживать уведомления вовсе, отсутствовать в момент вызова или
    /// отвалиться посреди работы приложения — во всех случаях наблюдатель просто не работает, и
    /// синхронизация продолжает жить на fallback-опросе (_revisionPollTimer/_configPullRepeatTimer).
    /// Вызывается из StartTimers и повторно при смене пути диска (см. OnRootPathChangedAsync).</summary>
    private void SetupConfigWatcher()
    {
        _configWatcher?.Dispose();
        _configWatcher = null;

        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root)) return;

        try
        {
            var configDir = System.IO.Path.Combine(root, "Конфиг");
            if (!System.IO.Directory.Exists(configDir)) return;

            var watcher = new System.IO.FileSystemWatcher(configDir, "revision.json")
            {
                NotifyFilter = System.IO.NotifyFilters.LastWrite | System.IO.NotifyFilters.Size | System.IO.NotifyFilters.CreationTime,
            };
            watcher.Changed += OnConfigWatcherEvent;
            watcher.Created += OnConfigWatcherEvent;
            watcher.Renamed += OnConfigWatcherEvent;
            watcher.EnableRaisingEvents = true;
            _configWatcher = watcher;
        }
        catch
        {
            // Сеть/права/драйвер шары не поддерживают уведомления о файле — тихо остаёмся на
            // fallback-опросе, ничего критичного не сломалось.
            _configWatcher = null;
        }
    }

    /// <summary>Событие FileSystemWatcher приходит на СВОЁМ потоке (не UI) — через Dispatcher, иначе
    /// CheckForConfigUpdateAsync (трогает ObservableProperty-поля) упадёт с ошибкой доступа к
    /// объекту с другого потока. Отдельного debounce-таймера не нужно: _configSyncRunning guard
    /// внутри CheckForConfigUpdateAsync уже гасит наложение тиков, а несколько событий подряд
    /// (Changed+Created на некоторых реализациях шар прилетают парой на одну и ту же запись) просто
    /// сольются в один (максимум два подряд) фактических тика.</summary>
    private void OnConfigWatcherEvent(object sender, System.IO.FileSystemEventArgs e)
    {
        try { Application.Current?.Dispatcher.BeginInvoke(async () => await CheckForConfigUpdateAsync()); }
        catch { /* приложение закрывается / диспетчер недоступен — событию просто некуда деться */ }
    }

    // ── App updates ───────────────────────────────────────────────────────────

    private async Task CheckForAppUpdatesAsync()
    {
        UpdateCheckResult result;
        try
        {
            // EffectiveAppUpdatePath, а не AppUpdatePath: путь может быть задан не на этой машине, а
            // администратором в общей (синхронизируемой) настройке — см. UpdateFolderResolver.
            result = await AppUpdateService.CheckForUpdatesAsync(_services.Cfg.EffectiveAppUpdatePath());
        }
        catch (Exception ex)
        {
            // В журнал — ВСЕГДА, а не только на переходе в «не работает» ниже: жалоба «обновления не
            // приходят» разбирается по журналу, и там должна быть видна каждая неудачная попытка,
            // включая случай «недоступны оба источника сразу» (UpdateSourcesUnavailableException).
            AppUpdateService.LogSourceFailure($"Проверка обновлений не удалась: {AppUpdateService.DescribeError(ex)}");

            // Здесь стоял голый `catch { return; }` с обоснованием «пользователь всегда может
            // проверить вручную в Настройках» — на практике это означало, что сломавшаяся проверка
            // (GitHub недоступен из заводской сети, прокси режет TLS, сетевая папка обновлений
            // отвалилась) не оставляла ВООБЩЕ никакого следа: ни плашки, ни записи в истории. Никто
            // не ходит проверять вручную то, о поломке чего ему не сообщили, — приложение просто
            // тихо оставалось на старой версии сколько угодно долго. Правило то же, что у
            // PushConfigNow и автообновления прошивок: сообщаем один раз на переходе в «не
            // работает», а не на каждом тике раз в 30 минут.
            if (!_appUpdateCheckLastFailed)
            {
                _appUpdateCheckLastFailed = true;
                AddNotification($"Проверка обновлений приложения не удалась: {AppUpdateService.DescribeError(ex)}",
                    NotificationCategory.AppUpdateStatus);
            }
            return;
        }
        _appUpdateCheckLastFailed = false;

        // Настроенная папка обновлений отвалилась, а обновления поехали с GitHub. Само по себе это
        // ещё работает — но именно так выглядит начало проблемы, ради которой папку и заводили:
        // если/когда GitHub закроют по IP, обновления после этого исчезнут молча. Говорим сразу.
        if (result.FolderProblem is not null)
        {
            AppUpdateService.LogSourceFailure($"Папка обновлений недоступна ({result.FolderProblem}) — использован запасной источник: {result.SourceLabel}.");
            if (!_appUpdateFolderLastFailed)
            {
                _appUpdateFolderLastFailed = true;
                AddNotification($"Папка обновлений недоступна — {result.FolderProblem}. Обновления пока берутся из запасного источника: {result.SourceLabel}.",
                    NotificationCategory.AppUpdateStatus);
            }
        }
        else
        {
            _appUpdateFolderLastFailed = false;
        }

        if (result.Releases.Count == 0) return;
        var latest = result.Releases[0];
        if (latest.Version <= AppUpdateService.CurrentVersion) return;

        _pendingUpdate = latest;
        var notifyEnabled = _services.Cfg.IsNotificationCategoryEnabled(NotificationCategory.AppUpdateAvailable);
        if (AppUpdateService.ShouldInstallAutomatically(latest, _services.Cfg.AppAutoUpdate()))
        {
            // Критическое ставится, даже когда автообновление выключено и даже когда выключены
            // уведомления: человек обязан увидеть, почему программа сейчас перезапустится. Остальные
            // — как раньше, молча и по настройке.
            if (latest.Critical)
            {
                UpdateBannerText = $"Критическое обновление {latest.Version} — подготовка к установке. "
                                 + "Программа перезапустится после завершения критических операций.";
                UpdateBannerVisible = true;
                // Установка ещё может отложиться или сорваться: история не должна сообщать об
                // успехе заранее, особенно когда наладчик продолжает заливку на старой версии.
                AddNotification($"Найдено критическое обновление {latest.Version}; оно будет установлено автоматически "
                              + "после завершения критических операций "
                              + $"(источник: {result.SourceLabel}).", NotificationCategory.AppUpdateAvailable);
            }
            else if (notifyEnabled)
            {
                UpdateBannerText = $"Устанавливается версия {latest.Version} (источник: {result.SourceLabel})…";
                UpdateBannerVisible = true;
            }
            await InstallUpdate();
        }
        else
        {
            // Событие передаётся всегда: почтовая подписка не зависит от показа в программе.
            var text = $"Доступна новая версия {latest.Version} (текущая {AppUpdateService.CurrentVersion}). Источник: {result.SourceLabel}.";
            // Дедупликация по версии: проверка повторяется каждые 30 минут, и без этого одна и та же
            // версия сыпала бы в историю по записи за полчаса, пока её не поставят.
            if (_lastNotifiedUpdateVersion != latest.Version)
            {
                _lastNotifiedUpdateVersion = latest.Version;
                AddNotification(text, NotificationCategory.AppUpdateAvailable, reopen: () =>
                    UpdateBannerVisible = _services.Cfg.IsNotificationCategoryEnabled(NotificationCategory.AppUpdateAvailable));
            }

            UpdateBannerVisible = notifyEnabled;
            if (notifyEnabled)
            {
                UpdateBannerText = text;
                UpdateBannerVisible = true;
                // Единственная плашка, которая НЕ прячется сама: у всех остальных текст — уведомление
                // о том, что уже случилось, а здесь на плашке живёт кнопка «Установить», и автоскрытие
                // уносило вместе с текстом единственный способ начать установку. Сюда попадают только
                // те, кто осознанно выключил автообновление у себя в Настройках (по умолчанию оно
                // теперь включено — см. ConfigService.Defaults["app_auto_update"]), и для них эта
                // плашка по-прежнему единственная дорога к новой версии.
            }
        }
    }

    /// <summary>Поставить обновление, которое отложили из-за работы с контроллером или диском.
    ///
    /// Молча и без вопросов — ровно так же, как оно поставилось бы сразу, не окажись человек в этот
    /// момент за заливкой. Вопрос «ставить ли теперь?» был бы странным: решение уже принято
    /// настройкой автообновления, а отсрочка — не новое решение, а техника безопасности.</summary>
    private async Task TryInstallDeferredUpdate()
    {
        if (!_updateDeferred || _pendingUpdate is null) return;
        if (_services.Operations.RestartBlockReason() is not null) return;

        await InstallUpdate();
    }

    // Ошибка установки всегда передаётся в центр как AppUpdateStatus, даже если баннер скрыт.
    /// <summary>Обновление найдено, но ставить его сейчас нельзя — идёт операция, обрыв которой
    /// что-то испортит. Ждём её конца и ставим само (см. TryInstallDeferredUpdate).</summary>
    private bool _updateDeferred;
    private bool _installingUpdate;

    private void DeferUpdate(string busy)
    {
        _updateDeferred = true;
        UpdateBannerText = $"Обновление {_pendingUpdate!.Version} отложено — {busy}. "
                         + "Программа обновится сама, как только операция закончится.";
        UpdateBannerVisible = _pendingUpdate.Critical ||
            _services.Cfg.IsNotificationCategoryEnabled(NotificationCategory.AppUpdateStatus);
        UpdateActionEnabled = true;
    }

    [RelayCommand]
    private async Task InstallUpdate()
    {
        if (_pendingUpdate is null || _installingUpdate) return;

        // ⚠️ НЕ ПЕРЕЗАПУСКАЕМ ПРОГРАММУ ПОСРЕДИ ЗАЛИВКИ В ПЛК.
        //
        // Установка обновления закрывает процесс, а вместе с ним обрывается Segnetics Loader
        // Automation, который в этот момент пишет прошивку в контроллер. Жалоба наладчика дословно:
        // «автоматический перезапуск Finder для обновления происходит при заливке прошивки в
        // контроллер, что может привести к окирпичиванию контроллера».
        //
        // Спрашивать подтверждение здесь НЕЛЬЗЯ, и это важнее, чем кажется: человек в этот момент
        // смотрит на контроллер, а не на экран, и окно с кнопкой «Перезапустить» он закроет не
        // глядя. Поэтому обновление просто откладывается до конца операции и ставится само.
        if (_services.Operations.RestartBlockReason() is { } busy)
        {
            DeferUpdate(busy);
            return;
        }

        _updateDeferred = false;
        UpdateActionEnabled = false;
        UpdateBannerText = $"Установка версии {_pendingUpdate.Version}…";
        UpdateBannerVisible = _pendingUpdate.Critical ||
            _services.Cfg.IsNotificationCategoryEnabled(NotificationCategory.AppUpdateStatus);
        try
        {
            _installingUpdate = true;
            await AppUpdateService.InstallAndRestartAsync(_pendingUpdate, _services.Operations);
        }
        catch (AppRestartDeferredException ex)
        {
            // Проверка до скачивания недостаточна: за время ожидания сети могли начать заливку.
            DeferUpdate(ex.Reason);
        }
        catch (Exception ex)
        {
            UpdateBannerText = $"Не удалось установить обновление: {AppUpdateService.DescribeError(ex)}";
            UpdateBannerVisible = _services.Cfg.IsNotificationCategoryEnabled(NotificationCategory.AppUpdateStatus);
            UpdateActionEnabled = true;
            AddNotification(UpdateBannerText, NotificationCategory.AppUpdateStatus, reopen: () =>
                UpdateBannerVisible = _services.Cfg.IsNotificationCategoryEnabled(NotificationCategory.AppUpdateStatus));
            // В durable-журнал тоже: провал установки (нет прав на запись в папку программы, файл
            // повреждён, staged-.exe заблокирован) должен всплыть в «Проверке компьютера» и позже,
            // а не только сейчас плашкой, которую человек закроет.
            AppUpdateService.LogSourceFailure($"Установка обновления не удалась: {AppUpdateService.DescribeError(ex)}");
        }
        finally
        {
            _installingUpdate = false;
        }
    }

    [RelayCommand]
    private void DismissUpdateBanner() => UpdateBannerVisible = false;

    // ── "Что нового" после автообновления ────────────────────────────────────

    /// <summary>Показывает окно «Что нового в vX.Y.Z» ровно один раз на этой машине — на первом
    /// запуске КАЖДОЙ версии, отличной от той, что уже была отмечена как показанная (решение —
    /// чистая функция AppUpdateService.ShouldShowWhatsNew, покрыта тестами без WPF/сети). Три случая:
    /// • ключ ещё пуст (самая первая установка / первый запуск после появления самой этой фичи на
    ///   уже существующей установке) — окну показываться не с чем сравнивать ("что нового" относительно
    ///   ничего не имеет смысла), молча запоминаем текущую версию и выходим;
    /// • ключ отличается от текущей версии — приложение только что обновилось: тянем release notes
    ///   этой версии с GitHub и показываем их;
    /// • ключ уже равен текущей версии — уже показывали (или зачли) в этом запуске приложения, либо
    ///   в одном из прошлых, ничего не делаем.
    /// Версия в ключ пишется СРАЗУ по принятии решения показывать — даже если сами notes не удалось
    /// получить (сеть недоступна, GitHub лежит, релиза с таким тегом нет) — иначе при каждом
    /// следующем запуске приложение снова и снова пыталось бы показать то же самое окно.</summary>
    private async Task CheckWhatsNewAsync()
    {
        var current = AppUpdateService.CurrentVersionText;
        var lastShown = _services.Cfg.LastWhatsNewShownVersion();

        if (!AppUpdateService.ShouldShowWhatsNew(lastShown, current))
        {
            if (string.IsNullOrEmpty(lastShown))
                _services.Cfg.SetLastWhatsNewShownVersion(current);
            return;
        }

        string? notes;
        try { notes = await AppUpdateService.GetReleaseNotesAsync(current); }
        catch { notes = null; } // GetReleaseNotesAsync уже не бросает — двойная страховка на случай будущих правок

        _services.Cfg.SetLastWhatsNewShownVersion(current);

        // Сохраняем «что нового» СРАЗУ по факту обновления — и в постоянный журнал изменений (его
        // открывают потом, когда разовое окно давно закрыто), и строкой в историю уведомлений. Делаем
        // это ДО проверки свёрнутого старта: журнал и уведомление человек смотрит сам, поэтому они
        // должны наполниться независимо от того, показалось ли разовое модальное окно. Строка истории
        // не дублирует всё тело релиза, а ведёт назад в то же окно «Что нового» кнопкой «Показать».
        if (!string.IsNullOrWhiteSpace(notes))
        {
            var body = notes!;
            _services.Cfg.AddAppChangelogEntry(current, body, DateTime.Now);
            AddNotification($"Обновление до версии {current}. Нажмите «Показать», чтобы посмотреть, что нового.",
                NotificationCategory.AppUpdateStatus,
                reopen: () => Views.TextViewDialog.Show(Application.Current?.MainWindow, $"Что нового в v{current}", body),
                reopenIsModal: true);
        }

        // Свёрнутый в трей старт (Настройки → Общие → «Запускать свёрнутым») — модальное окно не
        // показываем, чтобы оно не выскакивало поверх того, что для пользователя выглядит как «программа
        // тихо сидит в трее»: запись в журнал/историю уже сделана выше, этого достаточно.
        if (_services.Cfg.AppStartMinimized()) return;

        if (string.IsNullOrWhiteSpace(notes)) return; // сети нет / релиза с таким тегом нет — не критично, просто не показываем

        Views.TextViewDialog.Show(Application.Current?.MainWindow, $"Что нового в v{current}", notes);
    }

    // ── Firmware updates ─────────────────────────────────────────────────────

    private async Task CheckForFirmwareUpdatesAsync()
    {
        List<FirmwareUpdateInfo> updates;
        try
        {
            updates = FirmwareUpdateService.GetAvailableUpdates(_services.Db);
        }
        catch
        {
            // Same reasoning as the app-update check: a background scan shouldn't ever surface
            // an error dialog on startup — the user can still see everything via Search/История.
            return;
        }
        if (updates.Count == 0)
        {
            _pendingFwUpdates.Clear();
            FwUpdateBannerVisible = false;
            return;
        }

        var autoOnes = updates.Where(u => _services.Cfg.IsFwAutoUpdate(u.LocalDir)).ToList();
        var manualOnes = updates.Except(autoOnes).ToList();

        // A firmware marked for auto-update (Настройки → Прошивки → «Обновлять автоматически»)
        // failing here used to vanish completely: it's not in manualOnes (so no banner either), the
        // count below only reports successes, and this whole scan already runs silently on success
        // by design — same shape as the app auto-update Round 35 bug (a background auto-действие
        // failing with zero trace anywhere). Same "only notify on the transition" rule as
        // PushConfigNow: a share that's briefly unreachable doesn't spam a toast on every tick, but a
        // firmware that's been silently stuck out of date for hours/days is no longer invisible.
        var autoUpdated = 0;
        var autoFailed = new List<string>();
        // Пока по диску идёт перестройка раскладки, тянуть с него нечего: приедет половина переезда.
        // Автообновление — работа фоновая, поэтому просто пропускаем тик, ничего не говоря: на
        // следующем тике перестройка кончится и всё догрузится само.
        if (_services.Operations.WholeDiskBusyReason() is not null) autoOnes = new List<FirmwareUpdateInfo>();
        if (autoOnes.Count > 0)
        {
            // Копирование с сетевого диска — в фоновом потоке и с прогрессом снизу: раньше это
            // молча вешало окно на всё время, пока тянулись все автообновляемые прошивки.
            using var busy = Busy.Begin("Обновление прошивок…");
            for (int i = 0; i < autoOnes.Count; i++)
            {
                var u = autoOnes[i];
                busy.Text = $"Обновление прошивки: {u.Name}";
                busy.Report(i, autoOnes.Count);
                try
                {
                    var source = SearchService.ToHierarchyResult(u.Latest, localRoot: _services.Cfg.RootPath());
                    await Task.Run(() => FirmwareSync.CopyToLocal(source));
                    autoUpdated++;
                }
                catch (Exception ex) { autoFailed.Add($"{u.Name}: {ex.Message}"); }
            }
        }
        if (autoUpdated > 0)
            ShowStatus($"Автоматически обновлено прошивок: {autoUpdated}", 6000, NotificationCategory.FirmwareCacheUpdated);
        if (autoFailed.Count > 0)
        {
            if (!_fwAutoUpdateLastFailed)
            {
                _fwAutoUpdateLastFailed = true;
                AddNotification($"Автообновление прошивок не удалось ({autoFailed.Count}): {string.Join("; ", autoFailed.Take(3))}", NotificationCategory.FirmwareCacheUpdated);
            }
        }
        else if (_fwAutoUpdateLastFailed)
        {
            _fwAutoUpdateLastFailed = false;
        }

        _pendingFwUpdates = manualOnes;
        if (manualOnes.Count == 0)
        {
            FwUpdateBannerVisible = false;
            return;
        }
        FwUpdateBannerText = $"Доступно обновление прошивок: {manualOnes.Count}";
        FwUpdateBannerVisible = _services.Cfg.IsNotificationCategoryEnabled(NotificationCategory.FirmwarePublished);
        // Плашка, поднятая из истории уведомлений, обязана уметь гаснуть сама так же, как при первом
        // появлении. Без таймера она висела до ручного «Скрыть» — часть той же жалобы «нажал
        // показать, закрыл окно, а плашка не исчезла».
        AddNotification(FwUpdateBannerText, NotificationCategory.FirmwarePublished, reopen: () =>
        {
            FwUpdateBannerVisible = _services.Cfg.IsNotificationCategoryEnabled(NotificationCategory.FirmwarePublished);
            ScheduleBannerAutoHide(() => FwUpdateBannerVisible = false);
        });
        ScheduleBannerAutoHide(() => FwUpdateBannerVisible = false);
    }

    [RelayCommand]
    private async Task UpdateAllFw()
    {
        // A manual, explicitly-clicked action — same per-item error surfacing as
        // FirmwareUpdatesWindow.ApplyUpdate (the "Показать"/details path for the same banner), which
        // already tells the operator exactly which firmware and why instead of just under-counting.
        // Та же проверка, что и у «Показать» → FirmwareUpdatesWindow: обе кнопки тянут одно и то
        // же с одного и того же диска. Здесь действие ручное, поэтому не молчим, а объясняем.
        if (_services.Operations.WholeDiskBusyReason() is { } diskBusy)
        {
            AppMessageBox.Show(diskBusy, "Обновить прошивки", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var count = 0;
        var stillPending = new List<FirmwareUpdateInfo>();
        var failedMessages = new List<string>();
        var pending = _pendingFwUpdates.ToList();
        using (var busy = Busy.Begin("Обновление прошивок…"))
        {
            for (int i = 0; i < pending.Count; i++)
            {
                var u = pending[i];
                busy.Text = $"Обновление прошивки: {u.Name}";
                busy.Report(i, pending.Count);
                try
                {
                    var source = SearchService.ToHierarchyResult(u.Latest, localRoot: _services.Cfg.RootPath());
                    await Task.Run(() => FirmwareSync.CopyToLocal(source));
                    count++;
                }
                catch (Exception ex)
                {
                    stillPending.Add(u);
                    failedMessages.Add($"{u.Name}: {ex.Message}");
                }
            }
        }
        _pendingFwUpdates = stillPending;
        FwUpdateBannerText = stillPending.Count > 0 ? $"Доступно обновление прошивок: {stillPending.Count}" : FwUpdateBannerText;
        FwUpdateBannerVisible = stillPending.Count > 0 &&
            _services.Cfg.IsNotificationCategoryEnabled(NotificationCategory.FirmwarePublished);
        ShowStatus($"Обновлено прошивок: {count}", 6000, NotificationCategory.FirmwareCacheUpdated);
        if (failedMessages.Count > 0)
            AddNotification($"Не удалось обновить ({failedMessages.Count}): {string.Join("; ", failedMessages.Take(3))}", NotificationCategory.FirmwareCacheUpdated);
        RefreshSearchIfActive();
    }

    [RelayCommand]
    private void ShowFwUpdatesDetails()
    {
        // Немодально: обновление тянет с шары сотни мегабайт на версию, и всё это время программой
        // надо пользоваться. Второе окно не заводим — в открытом уже идёт своя пачка.
        if (_fwUpdatesWindow is { IsLoaded: true } opened)
        {
            if (opened.WindowState == WindowState.Minimized) opened.WindowState = WindowState.Normal;
            opened.Activate();
            return;
        }

        var win = new FirmwareUpdatesWindow(_services, _pendingFwUpdates) { Owner = Application.Current.MainWindow };
        _fwUpdatesWindow = win;
        win.Closed += (_, _) =>
        {
            _fwUpdatesWindow = null;
            OnFwUpdatesWindowClosed(win);
        };
        win.Show();
    }

    /// <summary>Открытое окно обновления прошивок. Появилось вместе с немодальностью: раньше «нажали
    /// второй раз» было невозможно, пока окно держало программу.</summary>
    private Views.FirmwareUpdatesWindow? _fwUpdatesWindow;

    /// <summary>Пересчёт после закрытия окна обновлений. Раньше это шло сразу за ShowDialog(); теперь
    /// окно возвращает управление немедленно, и пересчитывать надо по его закрытию.</summary>
    private void OnFwUpdatesWindowClosed(Views.FirmwareUpdatesWindow win)
    {
        if (win.UpdatedCount > 0)
            RefreshSearchIfActive();

        // Recompute — the window may have updated some rows and/or flipped auto-update flags.
        _pendingFwUpdates = FirmwareUpdateService.GetAvailableUpdates(_services.Db)
            .Where(u => !_services.Cfg.IsFwAutoUpdate(u.LocalDir))
            .ToList();
        // ОКНО ЗАКРЫТО — ПЛАШКУ УБИРАЕМ В ЛЮБОМ СЛУЧАЕ. Раньше она гасла, только если обновить
        // успели ВСЁ: закрыл окно, не обновив (или обновив часть) — плашка оставалась висеть, и
        // убрать её можно было лишь отдельным «Скрыть». Жалоба: «я нажал показать закрыл окно а
        // плашка с уведомлением не исчезла». Непросмотренные обновления не теряются: они остаются в
        // списке, плашка вернётся на следующем тике проверки, а запись уже лежит в истории.
        FwUpdateBannerVisible = false;
        if (_pendingFwUpdates.Count > 0)
            FwUpdateBannerText = $"Доступно обновление прошивок: {_pendingFwUpdates.Count}";
    }

    [RelayCommand]
    private void DismissFwUpdateBanner() => FwUpdateBannerVisible = false;

    // ── Unknown files/folders (Task 3 — see HierarchyService.ScanUnknownFiles) ──────────────────

    /// <summary>Piggybacks on the same periodic tick as the rest of RunSync (startup + every
    /// sync_interval_min) — same reasoning as CleanupInspectionFolder/EnsureHierarchy above.
    /// ScanUnknownFiles is read-only (nothing gets moved/deleted here, unlike EnsureHierarchy's own
    /// top-level auto-move) — the operator decides what happens to each item via
    /// ShowUnknownItemsDetails, one at a time or in bulk.</summary>
    private async Task CheckForUnknownItemsAsync()
    {
        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root)) return;

        List<UnknownEntry> unknown;
        try
        {
            // Имена справочников — из БД здесь, обход диска — в фоне: см. HierarchyService, блок
            // про двухфазные операции (соединение SQLite одно и не потокобезопасно).
            var names = _services.Hierarchy.SnapshotNames();
            using var busy = Busy.Begin("Проверка диска на неизвестные файлы…");
            unknown = await Task.Run(() =>
                System.IO.Directory.Exists(root) ? HierarchyService.ScanUnknownFiles(root, names) : null!);
            if (unknown is null) return;
        }
        catch { return; } // best effort — flaky network mount, next tick retries

        _pendingUnknownItems = unknown;
        if (unknown.Count == 0)
        {
            UnknownItemsBannerVisible = false;
            return;
        }
        UnknownItemsBannerText = $"Обнаружены неизвестные файлы/папки на диске: {unknown.Count}";
        UnknownItemsBannerVisible = _services.Cfg.IsNotificationCategoryEnabled(NotificationCategory.UnknownEquipment);
        // Same text as last time (nothing changed since) — AddNotification's own dedup just bumps
        // the timestamp instead of piling up identical history rows.
        // reopen из истории уведомлений открывает подробности (ShowUnknownItemsDetails) МОДАЛЬНО поверх
        // окна уведомлений (reopenIsModal: true) — оно не закрывается, после закрытия подробностей
        // оператор остаётся в списке уведомлений. ShowUnknownItemsDetails сам ПЕРЕ-СКАНИРУЕТ диск перед
        // показом и молча выходит, если неизвестных уже нет (пользователь мог их разрешить), поэтому
        // «Показать» не воскрешает устаревшую плашку — как и прежде.
        AddNotification(UnknownItemsBannerText, NotificationCategory.UnknownEquipment, reopen: () => _ = ShowUnknownItemsDetails(), reopenIsModal: true);
    }

    [RelayCommand]
    private async Task ShowUnknownItemsDetails()
    {
        // Re-scan right before showing, rather than trust whatever _pendingUnknownItems still holds
        // from the last periodic tick (up to sync_interval_min minutes old, default 5) — on a shared
        // network drive another machine (or this app's own auto-cleanup, see EnsureHierarchy) could
        // have already moved/removed an item by the time the operator gets around to clicking
        // "Показать". A live rescan is what the manual Настройки → Иерархия scan button already did;
        // the notification path deserves the same freshness guarantee.
        await CheckForUnknownItemsAsync();
        if (_pendingUnknownItems.Count == 0) return;

        var dlg = new UnknownFilesDialog(_services, _services.Cfg.RootPath(), _pendingUnknownItems) { Owner = Application.Current.MainWindow };
        dlg.ShowDialog();

        // Re-scan again afterwards rather than trust the dialog's own bookkeeping — a reassign/move/
        // delete can fail partway through (see UnknownFilesDialog's per-item error handling), and the
        // disk is the single source of truth for what's still actually unresolved.
        await CheckForUnknownItemsAsync();
    }

    [RelayCommand]
    private void DismissUnknownItemsBanner() => UnknownItemsBannerVisible = false;

    /// <summary>Реальные данные поиска изменились (применён общий конфиг, обновлены прошивки) — метим
    /// выдачу устаревшей и, если вкладка активна, тут же перезапускаем. Пометка нужна, чтобы обычный
    /// возврат на вкладку выдачу НЕ трогал (см. SearchView.RefreshIfActive), а вот после настоящих
    /// правок она всё же обновилась.</summary>
    private void RefreshSearchIfActive()
    {
        if (_pageCache.TryGetValue("search", out var page) && page is SearchView searchView)
        {
            searchView.MarkResultsDirty();
            searchView.RefreshIfActive();
        }
    }

    // ── Shared config sync (Настройки → Общие → Экспорт/Импорт) ─────────────

    /// <summary>Every role auto-pulls the shared config on this interval — no confirmation click,
    /// per the operator's decision that naladchik/programmer should just stay in sync in the
    /// background. Applied silently: no banner, no notification-history entry (previously fired on
    /// every tick that found a real diff, which — with several people pushing firmware/config changes
    /// throughout the day — read as constant spam). The result is only visible as a passive "last
    /// synced" timestamp on the Сетевые диски page (NetworkSyncView.RefreshIfActive), which the user
    /// can check whenever they care, rather than being interrupted by it.</summary>
    private async Task CheckForConfigUpdateAsync()
    {
        // Отложенное обновление: операция, из-за которой его не поставили, могла уже закончиться.
        // Проверяем тем же фоновым тиком, а не по событию реестра, — нам не нужна точность до
        // секунды, нужна гарантия, что отложенное не зависнет навсегда.
        _ = TryInstallDeferredUpdate();

        // Тикеты тянем тем же фоном (независимо от гейта конфига ниже — у SyncTicketsNow свой
        // guard): раньше о новом тикете узнавали, только зайдя на страницу «Тикеты».
        SyncTicketsNow();
        // Вторая половина: обмен с хранилищем на хостинге. Тем же тиком, но отдельным вызовом —
        // сетевого диска может не быть, а бакет при этом доступен (и наоборот).
        // ⚠️ БЕЗ await намеренно. Запрос к хостингу ждёт ответа до пяти минут (S3Client.DefaultTimeout),
        // и на мёртвом бакете ожидание здесь задержало бы на столько же приём конфига — беду
        // «тикеты не ездят» вылечили бы бедой «справочник не ездит». Метод не бросает ни при каких
        // обстоятельствах (всё внутри в try/catch), поэтому брошенной задаче тут нечего терять.
        _ = SyncTicketsWithStorageAsync();

        if (_configSyncRunning) return; // тик пришёл, пока предыдущий ещё тянет диск — просто пропускаем
        _configSyncRunning = true;
        using var activity = BeginSyncActivity("проверка обновлений на диске");
        try
        {
            SharedConfigSnapshot? snapshot;
            ConfigUpdateInfo? info;
            string? error;
            (info, error, snapshot) = await ConfigSyncService.CheckForUpdateAsync(_services);

            if (error is not null)
            {
                // Root reachable but reading/parsing the shared config itself failed — worth telling
                // the user, unlike an unreachable share (already covered by DiskStatusText) or "no
                // update yet", which stay silent. The app keeps running on the local copy regardless.
                NoteSyncOutcome($"Не удалось проверить обновление конфига: {error}", isError: true);
                ShowStatus($"Не удалось проверить обновление конфига: {error}", 8000, NotificationCategory.ConfigExchange);
                return;
            }
            if (info is null || snapshot is null) { NoteSyncOutcome(null, isError: false); return; }

            var root = _services.Cfg.RootPath();
            using (BeginSyncActivity("приём справочника и прошивок"))
                await ConfigSyncService.ApplyAsync(_services, snapshot, root);

            ReloadSidebarApps();
            RefreshSearchIfActive();
            CheckForHierarchyConflicts();
            ShowIncomingChangesBanner(info);
            // Другая машина могла тем временем отправить экспорт (и тем самым очистить СВОЙ
            // накопитель) — здесь же дешёвый повод перечитать и наш собственный счётчик, а не только
            // после PushCatalogChange/PushConfigNow.
            RefreshPendingChangesBanner();
            NoteSyncOutcome($"Применён конфиг с диска (изменений: {info.Changes?.Count ?? 0})", isError: false);
        }
        catch (Exception e)
        {
            NoteSyncOutcome($"Сбой синхронизации конфига: {e.Message}", isError: true);
        }
        finally
        {
            _configSyncRunning = false;
        }
    }

    /// <summary>Задача 4 (приёмник) / 5 (уровни применения): аддитивные изменения и удаления к этому
    /// моменту УЖЕ применены (см. Apply выше) — не спрашиваем, применять ли их (п.5: "где спрашивать
    /// бессмысленно, не спрашиваем" — удаления обязаны применяться всегда, иначе «мусор воскресает»,
    /// аддитивные безопасны сами по себе), но и не молчим о них: эта плашка перечисляет, ЧТО именно
    /// применилось — источник текста — журнал изменений маркера ревизии (ConfigUpdateInfo.Changes,
    /// человекочитаемые описания, см. SyncRevisionMarker), а не сырой ImportCounts diff. Конфликты
    /// правки одного поля на двух машинах сюда не попадают — они уже обработаны отдельно, через
    /// ConflictResolutionDialog (см. CheckForHierarchyConflicts выше, которая вызывается раньше).
    /// Критическое расхождение версии схемы конфига — отдельное громкое уведомление (тоже
    /// неблокирующее, п.5: "применяется принудительно с уведомлением").</summary>
    private void ShowIncomingChangesBanner(ConfigUpdateInfo info)
    {
        if (info.Changes is { Count: > 0 } changes)
        {
            // Повторы схлопываются: одна и та же правка справочника попадает в журнал столько раз,
            // сколько экспортов её унесло, и перечислять её пять раз подряд бессмысленно.
            var unique = changes
                .GroupBy(c => c.Description, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Count() > 1 ? $"{g.Key} (×{g.Count()})" : g.Key)
                .ToList();
            var preview = string.Join("; ", unique.Take(3));
            var more = unique.Count > 3 ? $" и ещё {unique.Count - 3}" : "";
            IncomingChangesBannerText = $"Поступили изменения с общего диска ({unique.Count}): {preview}{more}";
            // Полный список — по кнопке «Показать»: раньше в плашку влезало пять описаний, а остальные
            // существовали только числом «и ещё 45», посмотреть их было негде вообще.
            _incomingChangesDetails = string.Join(Environment.NewLine, changes.Select(FormatChangeEntry));
            IncomingChangesBannerVisible = _services.Cfg.IsNotificationCategoryEnabled(NotificationCategory.ConfigExchange);
            // reopen из истории открывает полный список изменений МОДАЛЬНО поверх окна уведомлений
            // (ShowIncomingChangesDetails → TextViewDialog), а не показывает плашку на главном окне за
            // модальным окном истории: окно уведомлений при этом НЕ закрывается, после закрытия
            // подробностей оператор остаётся в списке и может открыть следующее уведомление.
            AddNotification(IncomingChangesBannerText, NotificationCategory.ConfigExchange, reopen: ShowIncomingChangesDetails, reopenIsModal: true);
            // НЕ автоскрывать: пользователь жаловался, что плашка исчезала раньше, чем он успевал
            // посмотреть, ЧТО именно поменялось. Теперь висит, пока он сам не нажмёт «Показать»
            // (полный список, ShowIncomingChangesDetails) и/или не закроет её (DismissIncomingChangesBanner).
        }

        if (info.CriticalSchemaMismatch)
            ShowStatus("Критическое расхождение версии схемы общего конфига — применено принудительно. Проверьте, что у всех коллег установлена одна версия приложения.",
                15000, NotificationCategory.ConfigExchange);
    }

    /// <summary>Полный список поступивших изменений — то, что показывает кнопка «Показать» на плашке.
    /// Хранится строкой, а не коллекцией: показывается он одним читаемым текстом (см. TextViewDialog).</summary>
    private string _incomingChangesDetails = "";

    private static string FormatChangeEntry(SyncChangeEntry c)
    {
        var when = c.Ts.Length >= 16 ? c.Ts[..16].Replace('T', ' ') : c.Ts;
        var who = string.IsNullOrWhiteSpace(c.Author) ? "" : $"  ·  {c.Author}";
        return $"{when}{who}\n    {c.Description}";
    }

    [RelayCommand]
    private void ShowIncomingChangesDetails()
    {
        Views.TextViewDialog.Show(System.Windows.Application.Current?.MainWindow,
            "Поступившие изменения",
            string.IsNullOrEmpty(_incomingChangesDetails) ? "Список изменений пуст." : _incomingChangesDetails);
        // ПРОЧИТАНО — ЗНАЧИТ ПОКАЗАНО. Жалоба: «я нажал показать закрыл окно а плашка с уведомлением
        // не исчезла». Плашка существует ровно для того, чтобы человек узнал о поступивших
        // изменениях; он их только что увидел списком, и держать её дальше — требовать второго
        // нажатия («Скрыть») за то же самое. Сам список остаётся в истории уведомлений, так что
        // ничего не теряется.
        IncomingChangesBannerVisible = false;
    }

    [RelayCommand]
    private void DismissIncomingChangesBanner() => IncomingChangesBannerVisible = false;

    // ── Плашка-накопитель изменений, готовых к отправке (Задача 4, отправитель) ─────────────────

    private void RefreshPendingChangesBanner()
    {
        var pending = _services.Db.GetSyncPendingChanges();

        // «Добавил тип шкафа и тут же удалил» (или переименовал/сменил префикс и вернул обратно) —
        // накопитель хранит по строке-описанию на каждую правку, поэтому показывал бы «добавлен» И
        // «удалён», намекая на 2 исходящих изменения, хотя справочник вернулся ровно к тому состоянию,
        // что уже на диске. Сверяем сигнатуру синхронизируемого содержимого с базовой (последняя
        // отправка/приём): совпала — отправлять реально нечего, чистим накопитель. База может
        // отсутствовать (машина ещё ни разу не отправляла/не принимала конфиг) — тогда не трогаем.
        if (pending.Count > 0)
        {
            var baseline = _services.Cfg.Get(Services.ConfigSyncService.ContentSignatureKey);
            if (!string.IsNullOrEmpty(baseline) &&
                Services.ConfigSyncService.ComputeContentSignature(_services) == baseline)
            {
                _services.Db.ClearSyncPendingChanges();
                pending = _services.Db.GetSyncPendingChanges();
            }
        }

        PendingChangesCount = pending.Count;
        PendingChangesBannerVisible = pending.Count > 0;
        PendingChangesSummary = pending.Count == 0 ? "" : $"Изменений готово к отправке: {pending.Count}";

        // Накопитель (в т.ч. правки тегов) — это и есть «неотправленное» для пилюли статуса синхры.
        RefreshSyncStatus();
    }

    /// <summary>Полный список готовых к отправке правок — открывается отдельным окном (TextViewDialog),
    /// как и «Показать» у входящих изменений. Раньше кнопка разворачивала список ВНУТРИ самой плашки
    /// (ещё одной плашкой ниже) — пользователь просил вынести в отдельное окно.</summary>
    [RelayCommand]
    private void ShowPendingChangesDetails()
    {
        var pending = _services.Db.GetSyncPendingChanges();
        var text = pending.Count == 0
            ? "Изменений нет."
            : string.Join(Environment.NewLine, pending.Select(c =>
            {
                var when = c.Ts.Length >= 16 ? c.Ts[..16].Replace('T', ' ') : c.Ts;
                var who = string.IsNullOrWhiteSpace(c.Author) ? "" : $"  ·  {c.Author}";
                return $"{when}{who}\n    {c.Description}";
            }));
        Views.TextViewDialog.Show(System.Windows.Application.Current?.MainWindow, "Готово к отправке", text);
    }

    /// <summary>Неисчезающая по дизайну (п.4) — в отличие от остальных баннеров скрытие здесь не
    /// очищает накопитель, только прячет саму плашку до следующего изменения (следующий
    /// PushCatalogChange или входящий тик снова покажет её, пока в таблице что-то есть).</summary>
    [RelayCommand]
    private void DismissPendingChangesBanner() => PendingChangesBannerVisible = false;

    [RelayCommand]
    private async Task SendPendingChangesNow()
    {
        if (!Core.Services.AppSessions.IsAdmin(CurrentRole))
        {
            // Полный экспорт — привилегия администратора (см. PushCatalogChangeAsync ниже за тем же
            // объяснением), и правки справочника у остальных ролей по-прежнему ждут его экспорта.
            // А вот прошивки узкий канал отправляет с любой машины — и кнопка обязана это делать, а
            // не отвечать «не положено»: человек, залив прошивку без сети, нажмёт её именно затем,
            // чтобы догнать отправку.
            var sentFirmware = await Task.Run(() => ConfigSyncService.SendPendingFirmwareChanges(
                _services, $"{_services.CurrentUserName} ({RoleLabel})"));
            RefreshPendingChangesBanner();
            var left = _services.Db.SyncPendingChangeCount();
            ShowStatus(
                sentFirmware == 0
                    ? "Отправка справочника на диск доступна только администратору — изменения останутся в очереди"
                    : left == 0
                        ? $"Прошивки отправлены коллегам (правок: {sentFirmware})"
                        : $"Прошивки отправлены коллегам (правок: {sentFirmware}). Осталось в очереди: {left} — правки справочника отправляет администратор",
                8000, NotificationCategory.ConfigExchange);
            return;
        }

        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root) || !System.IO.Directory.Exists(root))
        {
            ShowStatus("Сетевой диск недоступен — изменения останутся в очереди", 8000, NotificationCategory.ConfigExchange);
            return;
        }

        try
        {
            using var activity = BeginSyncActivity("отправка изменений на диск");
            // Забрать чужое перед тем как отдать своё — тот же порядок, что PushCatalogChangeAsync
            // (Export перезаписывает ВЕСЬ общий снимок, отправка без предварительного приёма рискует
            // затереть чужие изменения).
            await CheckForConfigUpdateAsync();
            var descriptions = _services.Db.GetSyncPendingChanges().Select(c => c.Description).ToList();
            await ConfigSyncService.ExportAsync(_services, root, $"{_services.CurrentUserName} ({RoleLabel})", descriptions);
            RefreshPendingChangesBanner();
            ShowStatus("Изменения отправлены на диск", category: NotificationCategory.ConfigExchange);
        }
        catch (Exception ex)
        {
            AppLog.Error(AppLog.AreaSync, "отправка изменений на диск не удалась", ex);
            ShowStatus($"Не удалось отправить изменения: {ex.Message}", 12000, NotificationCategory.ConfigExchange);
        }
    }

    /// <summary>Surfaces held-back hierarchy conflicts (see Database.ClassifyHierarchyChange) the same
    /// way the unknown-items/firmware-update banners work: a passive banner with a "Показать" button,
    /// not a forced modal popup that interrupts whatever the operator is doing mid-tick. Called after
    /// every silent auto-pull (CheckForConfigUpdate) — NetworkSyncView's manual "Синхронизировать
    /// сейчас" instead opens the resolution dialog directly, since that's already a deliberate,
    /// blocking action.</summary>
    private void CheckForHierarchyConflicts()
    {
        var count = _services.Db.PendingHierarchyConflictCount();
        if (count == 0)
        {
            HierarchyConflictBannerVisible = false;
            return;
        }
        HierarchyConflictBannerText = $"Конфликты синхронизации, требуют решения: {count}";
        HierarchyConflictBannerVisible = _services.Cfg.IsNotificationCategoryEnabled(NotificationCategory.SyncConflicts);
        // reopen из истории открывает диалог разрешения конфликтов МОДАЛЬНО поверх окна уведомлений
        // (ShowHierarchyConflictsDetails → ConflictResolutionDialog), а не показывает плашку за модальным
        // окном истории: окно уведомлений НЕ закрывается, после закрытия диалога оператор остаётся в списке.
        AddNotification(HierarchyConflictBannerText, NotificationCategory.SyncConflicts, reopen: ShowHierarchyConflictsDetails, reopenIsModal: true);
    }

    [RelayCommand]
    private void ShowHierarchyConflictsDetails()
    {
        var pending = _services.Db.GetPendingHierarchyConflicts();
        if (pending.Count == 0)
        {
            HierarchyConflictBannerVisible = false;
            return;
        }

        var dlg = new ConflictResolutionDialog(_services, pending) { Owner = Application.Current.MainWindow };
        dlg.ShowDialog();

        if (dlg.ResolvedCount > 0)
        {
            ShowStatus($"Разрешено конфликтов синхронизации: {dlg.ResolvedCount}", 6000, NotificationCategory.SyncConflicts);
            ReloadSidebarApps();
            RefreshSearchIfActive();
        }
        CheckForHierarchyConflicts();
    }

    [RelayCommand]
    private void DismissHierarchyConflictsBanner() => HierarchyConflictBannerVisible = false;

    private async Task RunSyncAsync()
    {
        if (_syncRunning) return;
        _syncRunning = true;
        try
        {
            await RefreshDiskStatusAsync();
            RefreshModerationBadge();

            try
            {
                var expired = _services.Db.ExpireStaleReservations();
                if (expired > 0) ShowStatus($"Просрочено резервов номеров: {expired} (номера пропущены навсегда)", 8000, NotificationCategory.FirmwareReservations);
            }
            catch { /* best effort — next tick will retry */ }

            await ScanDiskForNewFirmwareAsync();
            await CleanupInspectionFolderAsync();
            await CheckForUnknownItemsAsync();
            await PublishDiskSnapshotAsync();
            await RunAutoDiskSnapshotAsync();
            await SendAppLogAsync();
            await RunDailyBackupAsync();
        }
        finally
        {
            _syncRunning = false;
        }
    }

    private bool _backupRunning;

    /// <summary>Как часто снимается резервная копия. Сутки — прямое требование; чаще не нужно
    /// (копия это страховка, а не журнал изменений), реже — уже обидно терять.</summary>
    internal static TimeSpan BackupInterval { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Сколько ждать после НЕУДАЧНОЙ попытки, прежде чем пробовать снова. Час: шара,
    /// отвалившаяся на минуту, успеет вернуться за смену, а молотить VACUUM каждые несколько минут
    /// при недоступном адресате программа не будет.</summary>
    internal static TimeSpan BackupRetryInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Отметка ПОПЫТКИ (в отличие от отметки удачи ConfigService.BackupLastAtKey). Местная,
    /// как и все watermark'и синхронизации, — уехав в общий конфиг, затыкала бы копирование на
    /// чужих машинах.</summary>
    private const string BackupLastTryKey = "backup_last_try_at";

    /// <summary>ЕЖЕСУТОЧНАЯ РЕЗЕРВНАЯ КОПИЯ (см. Core/Services/BackupService — там же и зачем она
    /// вообще понадобилась, и что внутри).
    ///
    /// Сидит в том же тике, что слепок диска и остальная фоновая работа, а не на своём таймере: у
    /// приложения уже есть одно место, где происходит периодическое, и второе расписание рядом — это
    /// второй способ что-нибудь не запустить.
    ///
    /// СУТКИ СЧИТАЮТСЯ ОТ ПОСЛЕДНЕЙ УДАЧИ, а не по часам: машину включают и выключают, «каждый день
    /// в 3:00» на рабочем ПК означает «никогда». Отметка ставится только на удачу — иначе первая же
    /// неудача отодвинула бы повтор на сутки, хотя диск мог отвалиться на минуту.
    ///
    /// МОЛЧА — ни окон, ни строки состояния даже при неудаче: копия это работа программы, а не
    /// работа оператора, и прерывать его сообщением «не смогла» нельзя (правило проекта — службы
    /// работают без всплывающих окон). След остаётся в журнале (BackupService.LogPath) и в списке
    /// копий на странице «Сетевые диски».</summary>
    private async Task RunDailyBackupAsync()
    {
        if (_backupRunning) return;
        if (!_services.Cfg.BackupEnabled()) return;

        var targets = _services.Cfg.Backup();
        if (!targets.Any) return;

        var last = DateTime.TryParse(_services.Cfg.Get(ConfigService.BackupLastAtKey), out var at) ? at : DateTime.MinValue;
        if (DateTime.UtcNow - last < BackupInterval) return;

        // ПОВТОР ПОСЛЕ НЕУДАЧИ — НЕ ЧАЩЕ ЧЕМ РАЗ В ЧАС, и это не мелочь.
        //
        // Отметка удачи выше ставится только на удачу (иначе отвалившаяся на минуту шара отложила бы
        // копию на сутки). Но тик синхронизации приходит каждые несколько минут, а снятие копии —
        // это VACUUM INTO по всей базе плюс упаковка. При недоступном бакете или закрытой на запись
        // папке программа молотила бы впустую весь рабочий день, и «копия не мешает работать»
        // превратилось бы в прямую ложь. Отдельная отметка ПОПЫТКИ разводит эти два срока.
        var tried = DateTime.TryParse(_services.Cfg.Get(BackupLastTryKey), out var tryAt) ? tryAt : DateTime.MinValue;
        if (DateTime.UtcNow - tried < BackupRetryInterval) return;

        _backupRunning = true;
        try
        {
            _services.Cfg.Set(BackupLastTryKey, DateTime.UtcNow.ToString("O"));

            // Целиком в фоновый поток: VACUUM INTO на большой базе и упаковка занимают секунды, а
            // поток интерфейса на это время замирать не имеет права.
            var sharedConfig = ConfigSharedFilePath();
            var outcome = await Task.Run(() => new BackupService()
                .RunAsync(_services.Db, Environment.MachineName, sharedConfig, targets));

            if (outcome.Ok && !outcome.Skipped)
                _services.Cfg.Set(ConfigService.BackupLastAtKey, DateTime.UtcNow.ToString("O"));

            // В общий журнал — коротко и всегда. Подробности остаются в backup.log рядом с самими
            // копиями; сюда попадает только исход, потому что вопрос «а копии вообще снимаются?»
            // задают не читая ни одного журнала, и ответ на него должен быть в том единственном,
            // который уезжает сам.
            if (!outcome.Ok) AppLog.Warn(AppLog.AreaBackup, "копия не снята: " + outcome.Error);
            else if (!outcome.Skipped) AppLog.Info(AppLog.AreaBackup, "копия снята");
        }
        catch (Exception ex)
        {
            // Сюда попасть почти нечем (RunAsync ловит всё сам), но «почти» в коде резервного
            // копирования — это именно то слово, из-за которого копий потом не оказывается.
            BackupService.Log("тик копирования сорвался: " + ex.Message);
        }
        finally { _backupRunning = false; }
    }

    /// <summary>Общий конфиг на сетевом диске — тот самый ОДИН файл, который перезаписывается при
    /// каждой отправке и истории версий не имеет. Нет корня диска (или он сейчас недоступен) — null,
    /// и копия уедет без него: база важнее.</summary>
    private string? ConfigSharedFilePath()
    {
        var root = _services.Cfg.RootPath();
        return string.IsNullOrWhiteSpace(root) ? null : ConfigSyncService.ConfigPathFor(root);
    }

    /// <summary>Как часто слепок дерева ПО уезжает в хранилище сам по себе. Сутки — потому что
    /// слепок нужен не для скорости, а для разбора: «что лежало на диске, когда это сломалось».
    /// Изменения на диске не ждут суток — их слепок догоняет сразу (см. ScanDiskForNewFirmwareAsync).</summary>
    internal static TimeSpan DiskSnapshotInterval { get; set; } = TimeSpan.FromHours(24);

    private const string DiskSnapshotLastKey = "disk_snapshot_last_at";
    private bool _diskSnapshotRunning;

    /// <summary>СЛЕПОК ДЕРЕВА ПО В ХРАНИЛИЩЕ (см. DiskSnapshotService).
    ///
    /// Зачем. Сетевой диск конторы виден только из конторы; тот, кто чинит программу, о структуре
    /// диска может только спрашивать. Слепок — список путей, размеров и дат плюс то, что об этом
    /// думает база, — позволяет разбирать расхождения «база против диска», не имея к диску доступа.
    /// Содержимого файлов в нём нет и быть не должно: прошивки — собственность конторы.
    ///
    /// Ничем не управляет и ничего не меняет: это снимок, а не канал команд.
    ///
    /// <param name="diskChanged">Диск только что изменился (нашлись новые версии) — снимаем сразу,
    /// не дожидаясь суточного срока: смысл слепка в том, чтобы отражать сегодняшний диск.</param></summary>
    private async Task PublishDiskSnapshotAsync(bool diskChanged = false)
    {
        if (_diskSnapshotRunning) return;

        var snapshots = new DiskSnapshotService(_services.Cfg.S3());
        // Ключей нет — ШТАТНОЕ состояние, как и у всей остальной выкладки на хостинг: молчим.
        if (!snapshots.CanPublish) return;

        if (!diskChanged)
        {
            var last = DateTime.TryParse(_services.Cfg.Get(DiskSnapshotLastKey), out var at) ? at : DateTime.MinValue;
            if (DateTime.UtcNow - last < DiskSnapshotInterval) return;
        }

        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root)) return;

        _diskSnapshotRunning = true;
        try
        {
            // Обход дерева — в фоновый поток: на сетевом диске это тысячи файлов, и держать на них
            // поток интерфейса нельзя. Запись отметки обратно на нём же, как и везде.
            var outcome = await Task.Run(() => snapshots.RunAsync(_services.Db, root, Environment.MachineName));

            // Отметку ставим только на удачу: иначе первая же неудача отодвинула бы следующую
            // попытку на сутки.
            if (outcome.Ok)
                _services.Cfg.Set(DiskSnapshotLastKey, DateTime.UtcNow.ToString("O"));
        }
        catch (Exception ex)
        {
            // best effort — повторится следующим тиком, как и остальная фоновая работа; но СЛЕД
            // остаётся: «слепков в бакете нет» без объяснения разбиралось бы заново каждый раз.
            AppLog.Warn(AppLog.AreaSnapshot, "выкладка слепка в бакет сорвалась: " + ex.Message);
        }
        finally { _diskSnapshotRunning = false; }
    }

    private bool _autoSnapshotRunning;
    private bool _appLogSendRunning;

    /// <summary>Сколько ждать после запуска программы, прежде чем затевать обход диска самим.
    /// Вход человека и первая выдача важнее любой диагностики: пока оператор ищет шкаф, лезть в
    /// тысячи сетевых папок нельзя — сеть одна на всё, и тормозить будет именно поиск.</summary>
    internal static TimeSpan AutoSnapshotStartupGrace { get; set; } = TimeSpan.FromMinutes(3);

    private static readonly DateTime AppStartedAtUtc = DateTime.UtcNow;

    /// <summary>АВТОМАТИЧЕСКИЙ СЛЕПОК ДИСКА В ТИХИЙ КАНАЛ (см. DiskSnapshotSchedule и
    /// Core/Services/DiskSnapshotService.SendToDropIfChangedAsync).
    ///
    /// Отдельно от <see cref="PublishDiskSnapshotAsync"/> рядом: та выкладывает слепок в бакет на
    /// хостинге и работает только там, где есть ключи, а бакет публичен на чтение. Этот путь —
    /// частный и работает везде, и именно по нему слепок доезжает до того, кто чинит программу.
    ///
    /// ПОЧЕМУ НЕ ЖДЁМ ЕГО ВНУТРИ ТИКА. Обход сетевого дерева идёт минутами. Дождись его тик
    /// синхронизации — и резервная копия, стоящая следующей строкой, не снималась бы, пока идёт
    /// опись. Поэтому работа уходит в фон целиком, а от второго запуска защищает флаг: ровно так
    /// же, как у всего остального в этом тике.</summary>
    private Task RunAutoDiskSnapshotAsync()
    {
        if (_autoSnapshotRunning) return Task.CompletedTask;
        if (DateTime.UtcNow - AppStartedAtUtc < AutoSnapshotStartupGrace) return Task.CompletedTask;

        var root = _services.Cfg.RootPath();
        var decision = DiskSnapshotSchedule.Decide(
            _services.Cfg.AutoDiagnosticsEnabled(),
            !string.IsNullOrWhiteSpace(root) && System.IO.Directory.Exists(root),
            DateTime.UtcNow,
            ParseUtc(_services.Cfg.Get(DiskSnapshotSchedule.LastDoneKey)),
            ParseUtc(_services.Cfg.Get(DiskSnapshotSchedule.LastTryKey)));

        if (decision == DiskSnapshotDecision.NoDisk)
        {
            // НЕ ошибка и не повод молчать: «слепков с этой машины нет» и «на этой машине нет
            // диска» — разные диагнозы, и различить их потом можно только по этой строке.
            _services.Cfg.Set(DiskSnapshotSchedule.LastTryKey, DateTime.UtcNow.ToString("O"));
            AppLog.Info(AppLog.AreaSnapshot, "рабочий диск недоступен — слепок пропущен");
            return Task.CompletedTask;
        }
        if (decision != DiskSnapshotDecision.Take) return Task.CompletedTask;

        _autoSnapshotRunning = true;
        _services.Cfg.Set(DiskSnapshotSchedule.LastTryKey, DateTime.UtcNow.ToString("O"));

        var db = _services.Db;
        var url = _services.Cfg.DiagnosticsDropUrl();
        var code = _services.Cfg.DiagnosticsDropCode();
        var lastHash = _services.Cfg.Get(DiskSnapshotSchedule.LastHashKey);

        // Задача живёт дольше тика и завершается сама; возвращаем выполненную, чтобы тик пошёл
        // дальше. Результат дописывается в настройки на потоке интерфейса — соединение с базой
        // одно на программу.
        _ = Task.Run(async () =>
        {
            try
            {
                var outcome = await DiskSnapshotService.SendToDropIfChangedAsync(
                    db, root, Environment.MachineName, AppUpdateService.CurrentVersionText,
                    url, code, lastHash);

                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        if (!outcome.Ok) return;
                        _services.Cfg.Set(DiskSnapshotSchedule.LastDoneKey, DateTime.UtcNow.ToString("O"));
                        if (outcome.Sent)
                            _services.Cfg.Set(DiskSnapshotSchedule.LastHashKey, outcome.Hash);
                    }
                    catch (Exception ex) { AppLog.Error(AppLog.AreaSnapshot, "не записалась отметка слепка", ex); }
                });
            }
            catch (Exception ex)
            {
                AppLog.Error(AppLog.AreaSnapshot, "автоматический слепок сорвался", ex);
            }
            finally { _autoSnapshotRunning = false; }
        });

        return Task.CompletedTask;
    }

    /// <summary>ОТПРАВКА НАКОПЛЕННОГО ЖУРНАЛА (см. Core/Services/AppLogDrop). Раз в сутки, пачкой
    /// и только если есть что отправлять. Тем же тихим каналом, тем же выключателем, что и слепок:
    /// это одна и та же вещь — «следы работы программы уезжают туда, где их читают».</summary>
    private async Task SendAppLogAsync()
    {
        if (_appLogSendRunning) return;
        if (!_services.Cfg.AutoDiagnosticsEnabled()) return;

        var last = ParseUtc(_services.Cfg.Get(ConfigService.AppLogSentAtKey));
        if (!AppLogDrop.Due(last, DateTime.UtcNow)) return;

        _appLogSendRunning = true;
        try
        {
            var url = _services.Cfg.DiagnosticsDropUrl();
            var code = _services.Cfg.DiagnosticsDropCode();
            var result = await Task.Run(() => AppLogDrop.FlushAsync(Environment.MachineName, url, code));

            // Отметка — на любой исход, КРОМЕ ошибки сети: отправлять было нечего — тоже повод
            // подождать сутки, иначе каждый тик дёргал бы ротацию журнала впустую.
            if (result.Ok) _services.Cfg.Set(ConfigService.AppLogSentAtKey, DateTime.UtcNow.ToString("O"));
        }
        catch (Exception ex)
        {
            AppLog.Error(AppLog.AreaLog, "отправка журнала сорвалась", ex);
        }
        finally { _appLogSendRunning = false; }
    }

    /// <summary>Отметка времени из настроек. Не разобралась — «никогда»: пропущенная работа
    /// дешевле, чем работа, которая не запускается из-за испорченной строки.</summary>
    private static DateTime ParseUtc(string? value) =>
        DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out var at) ? at : DateTime.MinValue;

    /// <summary>Досмотр сетевого диска на предмет версий, которых нет в локальной базе.
    ///
    /// Почему это здесь появилось: прошивки, загруженные коллегой, физически лежат на общем диске, но
    /// в базу этой машины попадали ровно одним путём — через общий конфиг, который ОТПРАВЛЯЕТ только
    /// администратор и по умолчанию не отправляет вовсе (config_push_interval_min = 0). Сам обход
    /// диска (HierarchyService.SyncFwFromDisk) вызывался только внутри применения нового конфига —
    /// то есть если конфиг никто не выкладывал, он не запускался НИКОГДА. Отсюда и жалоба: «позагружал
    /// прошивки на компе коллеги, у себя не вижу» — файлы на диске были, показать их было некому.
    /// Теперь диск досматривается сам, тем же периодическим тиком, что и остальная синхронизация, и
    /// от чужих настроек отправки не зависит.
    ///
    /// Фазы те же, что везде: план по БД → обход диска в фоновом потоке → запись результата по БД
    /// (см. блок про двухфазные операции в HierarchyService).</summary>
    private async Task ScanDiskForNewFirmwareAsync()
    {
        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root)) return;

        try
        {
            // Заодно тем же тиком чистим осиротевшие ярлыки версий: файлы прошивки удалили прямо на
            // диске (мимо программы), а ярлык доп.подтипа на них так и висел (жалоба «корневой файл
            // исчез, а ярлык не исчезает»). Обход диска best-effort и не мешает поиску новых версий —
            // выполняется до него и в фоне; недоступный корень PruneOrphanedFirmwareShortcuts просто
            // пропускает, чтобы offline-шара не выглядела как «всё пропало».
            var pruned = await Task.Run(() => _services.Hierarchy.PruneOrphanedFirmwareShortcuts(root));
            if (pruned.Removed > 0) RefreshSearchIfActive();

            // РЕШЕНИЯ МОДЕРАЦИИ, ЗАПИСАННЫЕ НА ДИСКЕ ДРУГИМИ МАШИНАМИ.
            //
            // Это лекарство от расхождения очередей («у коллеги 21 на модерации, а у меня 4»): обмен
            // конфигом между двумя машинами может молча не работать месяцами, а диск между ними
            // работает всегда — файлы прошивок они видят одни и те же. Подробности — ModerationOnDisk.
            // Монотонно и в одну сторону, поэтому безопасно гонять на каждом тике синхронизации.
            // СНАЧАЛА ОТДАЁМ СВОЁ, потом принимаем чужое. Без первого шага канал работал бы только
            // для будущих решений: 1.75.0.0 писала отметку лишь в момент нажатия «вывести из
            // модерации», а версии, выпущенные раньше, остались на диске без неё — и у коллеги
            // продолжили висеть в очереди («обращаю внимание модерации не подчинилась»).
            var published = await Task.Run(() => ModerationOnDisk.Publish(
                _services.Db, $"{_services.CurrentUserName} ({RoleLabel})", root));
            if (published > 0)
                ShowStatus($"Решения модерации выложены на диск: {published}", 6000,
                    NotificationCategory.FirmwareModeration);

            var absorbed = await Task.Run(() => ModerationOnDisk.Absorb(_services.Db, root));
            if (absorbed.Released + absorbed.Archived > 0)
            {
                var what = string.Join(", ", absorbed.Items.Take(3));
                var rest = absorbed.Items.Count > 3 ? $" и ещё {absorbed.Items.Count - 3}" : "";
                ShowStatus($"С диска приехали решения модерации: {absorbed.Items.Count} ({what}{rest})",
                    10000, NotificationCategory.FirmwareModeration);
                RefreshModerationBadge();
                RefreshSearchIfActive();
            }

            var plan = _services.Hierarchy.PlanFwSync(root);
            FwDiskScan scan;
            using (Busy.Begin("Поиск новых прошивок на диске…"))
                scan = await Task.Run(() => HierarchyService.ScanFwDisk(plan));

            if (scan.Candidates.Count == 0) return;

            var result = _services.Hierarchy.ImportFwCandidates(scan);
            if (result.Added <= 0) return;

            // Диск изменился — слепок снимаем сразу, не дожидаясь суточного срока.
            await PublishDiskSnapshotAsync(diskChanged: true);

            var preview = string.Join(", ", result.AddedItems.Take(3));
            var more = result.AddedItems.Count > 3 ? $" и ещё {result.AddedItems.Count - 3}" : "";
            ShowStatus($"Найдено новых прошивок на диске: {result.Added} ({preview}{more})",
                10000, NotificationCategory.FirmwarePublished);
            RefreshSearchIfActive();
        }
        catch (Exception ex)
        {
            // best effort — повторится на следующем тике, как и остальные шаги RunSync. В журнал
            // при этом попадает: досмотр диска — это та самая ветка, из-за которой «позагружал
            // прошивки на компе коллеги, у себя не вижу», и молчать о её срыве нельзя.
            AppLog.Warn(AppLog.AreaDisk, "досмотр диска сорвался: " + ex.Message);
        }
    }

    /// <summary>Auto-deletes files older than ConfigService.InspectionAutoCleanupMinutes() from the
    /// Осмотр folder — 0 (default) means disabled, see ConfigService for why. Piggybacks on the same
    /// timer as the rest of RunSync (startup + every sync_interval_min) instead of a dedicated timer,
    /// same reasoning as EnsureHierarchy/ExpireStaleReservations above: one more periodic background
    /// check, not a whole new schedule.</summary>
    private async Task CleanupInspectionFolderAsync()
    {
        var minutes = _services.Cfg.InspectionAutoCleanupMinutes();
        if (minutes <= 0) return;

        var folder = _services.Cfg.Get("inspection_folder");
        if (string.IsNullOrEmpty(folder)) return;

        try
        {
            var now = DateTime.Now;
            // Журнал «когда файл впервые увидели в этой папке» — без него возраст считался по дате
            // изменения файла, и снимок, скопированный в папку со стороны (у него дата своя, старая),
            // сносило первым же тиком (см. InspectionSeenLedger). Журнал машинно-локальный, лежит
            // рядом с базой, а не в самой папке осмотра — там ему делать нечего.
            var ledgerPath = System.IO.Path.Combine(ConfigService.AppData, "inspection_seen.json");
            var result = await Task.Run(() =>
                System.IO.Directory.Exists(folder)
                    ? InspectionCleanupService.Cleanup(folder, minutes, now, InspectionSeenLedger.Load(ledgerPath))
                    : null);
            if (result is null || result.DeletedCount == 0) return;

            var preview = string.Join(", ", result.DeletedNames.Take(3));
            var more = result.DeletedNames.Count > 3 ? $" и ещё {result.DeletedNames.Count - 3}" : "";
            ShowStatus($"Автоочистка папки осмотра: удалено файлов старше {InspectionCleanupService.FormatAge(minutes)} — {result.DeletedCount} ({preview}{more})",
                8000, NotificationCategory.InspectionFilesRemoved);
        }
        catch { /* best effort — next tick will retry */ }
    }

    private async Task EnsureHierarchyAsync()
    {
        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root)) return;

        // План — по БД (быстро, здесь), создание папок на сетевом диске — в фоне. Сотни CreateDirectory
        // по медленной шаре и были одной из тех «программа не отвечает при запуске» пауз.
        var plan = _services.Hierarchy.PlanStructure(root);
        EnsureStructureResult result;
        // Это главная точка, где папки «Инструкция» вообще появляются на диске (проверка структуры
        // идёт при каждом запуске), поэтому и заглушка «Инструкция в разработке» кладётся здесь:
        // пустая папка неотличима от «инструкцию потеряли». Настоящий документ не затирается — см.
        // InstructionStub.
        var stubs = _services.StubWriter();
        using (Busy.Begin("Проверка структуры диска…"))
            result = await Task.Run(() => HierarchyService.ApplyStructurePlan(plan, stubs));

        if (result.CreatedCount > 0)
            ShowStatus($"Структура диска создана: {result.CreatedCount} папок", 6000, NotificationCategory.DiskMaintenance);
        // EnsureStructure also auto-moves top-level unrecognised names into «Неизвестное» — this used
        // to happen completely silently (MovedCount was computed but never surfaced anywhere), which
        // meant a folder could vanish from where the operator expected it with zero explanation. The
        // moved items themselves are then picked up by the very next CheckForUnknownItems tick (they
        // live in «Неизвестное», which ScanUnknownFiles treats as a known/skip name — but this status
        // line is the only place their *disappearance* from the original spot gets explained at all).
        if (result.MovedCount > 0)
            ShowStatus($"Перенесено в «Неизвестное» при проверке структуры диска: {result.MovedCount}", 8000, NotificationCategory.UnknownEquipment);
    }

    // ── IAppHost ──────────────────────────────────────────────────────────────

    /// <summary>Recomputes only the footer disk indicator. Extracted from RunSync so callers that
    /// change the root path or write to the disk can refresh it on demand instead of leaving it
    /// stale until the next periodic RunSync tick — which, with sync_interval_min=0, never comes.</summary>
    public void RefreshDiskStatus() => _ = RefreshDiskStatusAsync();

    /// <summary>Индикатор диска в нижней строке. Отвечает ровно на один вопрос: «диск виден или
    /// нет».
    ///
    /// ЧИСЛО ФАЙЛОВ УБРАНО. Во-первых, оно никому ничего не говорило — «10 858 файлов» это не
    /// состояние, а шум (жалоба: «сколько файлов на диске лишнее отображение в нижней строке, лучше
    /// убрать»). Во-вторых, оно стоило рекурсивного обхода ВСЕЙ шары (EnumerateFiles по всем
    /// подпапкам) — самой заметной из пауз «программа зависла», по нескольку секунд на каждую
    /// проверку. Теперь это одна проверка существования папки, то есть почти ничего.</summary>
    public async Task RefreshDiskStatusAsync()
    {
        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root))
        {
            DiskStatusText = "Диск: ✗ недоступен";
            return;
        }

        DiskStatusText = await Task.Run(() =>
        {
            // Проверка существования на отвалившейся шаре может ждать таймаута SMB — поэтому всё
            // ещё в фоновом потоке, хотя обхода здесь больше нет.
            try { return System.IO.Directory.Exists(root) ? "Диск: ✓" : "Диск: ✗ недоступен"; }
            catch { return "Диск: ✗ недоступен"; }
        });
    }

    public void OnRootPathChanged() => _ = OnRootPathChangedAsync();

    private async Task OnRootPathChangedAsync()
    {
        // Same order StartTimers uses (structure first, then status) — EnsureHierarchy may create the
        // tree, which changes the file count RefreshDiskStatus reports.
        await EnsureHierarchyAsync();
        await RefreshDiskStatusAsync();
        // Наблюдатель за revision.json (Задача 3) смотрит на конкретную папку конкретного root —
        // путь сменился, пересоздаём его на новом месте (или гасим, если новый путь пуст).
        SetupConfigWatcher();
    }

    public void ReloadSidebarApps()
    {
        QuickApps.Clear();
        if (!Services.FirmwareSandboxGuard.Active)
            foreach (var app in _services.Cfg.QuickApps())
                QuickApps.Add(new QuickAppItem(app.Name, app.Path));

        var mode = _services.Cfg.QuickAppsDisplayMode();
        var onTop = mode is "top" or "top_labeled";
        var hasApps = QuickApps.Count > 0;
        QuickAppsSidebarVisible = hasApps && !onTop;
        QuickAppsTopVisible = hasApps && onTop;
        QuickAppsTopShowLabels = mode == "top_labeled";
    }

    void IAppHost.Navigate(string pageId, string? section)
    {
        Navigate(pageId);
        if (section is null) return;
        if (_pageCache.TryGetValue(pageId, out var page) && page is HostingView hosting)
            hosting.ShowSection(section);
    }

    void IAppHost.InvalidateSearchResults()
    {
        if (_pageCache.TryGetValue("search", out var page) && page is SearchView searchView)
            searchView.MarkResultsDirty();
    }

    public IBusyScope BeginBusy(string text) => Busy.Begin(text);

    /// <summary>Only the administrator gets an auto-push timer — everyone else just pulls (see
    /// StartTimers/_configPullRepeatTimer above). Safe to call any time (role switch, or right
    /// after NetworkSyncView saves config_push_interval_min) since it always stops any previous
    /// timer before deciding whether to start a new one. No separate on/off checkbox — the interval
    /// alone carries that (0 = disabled), same pattern as sync_interval_min/inspection auto-cleanup.</summary>
    public void RefreshConfigSync()
    {
        _configPushTimer?.Stop();
        _configPushTimer = null;
        if (Services.FirmwareSandboxGuard.Active) return;
        if (!Core.Services.AppSessions.IsAdmin(CurrentRole)) return;

        var minutes = _services.Cfg.ConfigPushIntervalMin();
        if (minutes <= 0) return; // 0 = auto-push disabled — see footnote in NetworkSyncView

        _configPushTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(minutes) };
        _configPushTimer.Tick += async (_, _) => await PushConfigNowAsync();
        _configPushTimer.Start();
    }

    /// <summary>Изменение ОБЩЕГО справочника (тип/подтип шкафа, контроллер, производитель ПЧ/УПП,
    /// тег, расширение) кладётся в накопитель и ждёт кнопки «Отправить всё» на плашке — само по себе
    /// на сетевой диск оно не уезжает.
    ///
    /// Раньше администратору отправка делалась прямо здесь, сразу после правки. Это решало исходную
    /// проблему («добавил производителя — у коллег его нет»: приём чужого конфига включён у всех по
    /// умолчанию, а отправка — только у администратора и по умолчанию выключена,
    /// config_push_interval_min = 0), но заодно лишало его контроля: добавил несколько
    /// производителей — каждый улетел отдельным экспортом, а плашка со списком того, что отправлено,
    /// пропадала практически сразу, потому что накопитель тут же очищался. Отправить пачкой,
    /// посмотреть перед отправкой, что именно уйдёт, или передумать было нечем.
    ///
    /// Теперь исходная проблема закрыта плашкой-накопителем (RefreshPendingChangesBanner): она видна
    /// всегда, пока в очереди что-то есть, переживает перезапуск приложения (очередь в БД) и прямо
    /// называет число неотправленных изменений — не заметить её и «не знать про отправку» уже нельзя.
    /// Сама отправка — SendPendingChangesNow, там же и порядок «сначала забрать, потом отдать».
    ///
    /// Автоотправка по таймеру (PushConfigNowAsync), если администратор её включил, по-прежнему
    /// уносит накопленное сама — эта настройка не менялась.
    ///
    /// ⚠️ <b>Правка ПРОШИВКИ — исключение, и оно тут главное.</b> Справочник без администратора
    /// действительно не отправить: полный снимок перезаписывает файл целиком. А вот сама прошивка
    /// уезжает узким каналом (ConfigSyncService.PushFirmwareChange) сразу и с любой машины — и это
    /// та самая беда, ради которой канал расширяли: «залил прошивку, отмодерировал — у коллеги её
    /// наотрез нет», потому что ждать приходилось администраторского «Отправить всё», которого по
    /// умолчанию не бывает вовсе. Узнаём такую правку по subjectKey: у прошивки это её id числом
    /// (у файла параметров — «param:12», у правки справочника пусто).</summary>
    public void PushCatalogChange(string what, string subjectKey = "",
        NotificationCategory category = NotificationCategory.HierarchyChanged) =>
        _ = PushCatalogChangeAsync(what, subjectKey, category);

    private async Task PushCatalogChangeAsync(string what, string subjectKey, NotificationCategory category)
    {
        // Накопитель (Database.SyncPendingChange) — и счётчик на плашке, и источник описаний для
        // журнала маркера ревизии при отправке (ExportAsync(changeDescriptions:)). subjectKey даёт
        // карточке выдачи точечную подсветку «правки этой прошивки ещё не на диске».
        //
        // Запись в накопитель делается ДО попытки отправки, а не вместо неё: не доехало — правка
        // осталась в очереди и видна на плашке, ровно как было до появления канала.
        _services.Db.AddSyncPendingChange("catalog", what, _services.CurrentUserName, subjectKey);
        RefreshPendingChangesBanner();

        if (int.TryParse(subjectKey, out var fwVersionId) &&
            await Task.Run(() => ConfigSyncService.PushFirmwareChange(
                _services, new[] { fwVersionId }, $"{_services.CurrentUserName} ({RoleLabel})", new[] { what })))
        {
            // Уехало — снимаем из очереди правки именно по этой прошивке, остальное (справочник,
            // который узкий канал не переносит) в очереди остаётся.
            _services.Db.ClearSyncPendingChangesForSubjects(new[] { subjectKey });
            RefreshPendingChangesBanner();
            ShowStatus($"{what}. Отправлено коллегам", category: category);
            return;
        }

        // Полный экспорт разрешён только администратору (см. SendPendingChangesNow) — остальным
        // ролям обещать отправку нельзя, у них правка так и останется локальной.
        ShowStatus(Core.Services.AppSessions.IsAdmin(CurrentRole)
            ? $"{what}. Чтобы изменение увидели коллеги — «Отправить всё» на плашке сверху"
            : what, category: category);
    }

    /// <summary>Runs silently on SUCCESS — no status-bar toast — same reasoning as
    /// CheckForConfigUpdate: this fires every config_push_interval_min minutes, and a repeated toast
    /// for routine background activity reads as spam. ConfigSyncService.Export already persists
    /// config_last_pushed_at, which NetworkSyncView.RefreshIfActive surfaces passively whenever the
    /// user opens that page. A FAILURE is different: previously swallowed completely silently forever
    /// (a share that goes unreachable/read-only for hours meant the administrator's "every 1 minute"
    /// setting just quietly did nothing, with zero trace anywhere — colleagues only noticed their
    /// changes weren't reaching other machines, no evidence pointed at the push side at all). Only
    /// notifies on the state TRANSITION (first failure after a success, and recovery after failures)
    /// so a share that's down for an extended stretch doesn't spam one toast per tick.</summary>
    private async Task PushConfigNowAsync()
    {
        var root = _services.Cfg.RootPath();
        using var activity = BeginSyncActivity("отправка конфига на диск");
        try
        {
            var exportedBy = $"{_services.CurrentUserName} ({RoleLabel})";
            var descriptions = _services.Db.GetSyncPendingChanges().Select(c => c.Description).ToList();
            await ConfigSyncService.ExportAsync(_services, root, exportedBy, descriptions);
            RefreshPendingChangesBanner();
            NoteSyncOutcome(descriptions.Count > 0 ? $"Отправлено на диск (правок: {descriptions.Count})" : null, isError: false);
            if (_configPushLastFailed)
            {
                _configPushLastFailed = false;
                ShowStatus("Автоотправка конфига на диск восстановлена", 8000, NotificationCategory.ConfigExchange);
            }
        }
        catch (Exception ex)
        {
            NoteSyncOutcome($"Автоотправка конфига не удалась: {ex.Message}", isError: true);
            if (!_configPushLastFailed)
            {
                _configPushLastFailed = true;
                AddNotification($"Автоотправка конфига на диск не удалась: {ex.Message}", NotificationCategory.ConfigExchange);
            }
        }
    }
}
