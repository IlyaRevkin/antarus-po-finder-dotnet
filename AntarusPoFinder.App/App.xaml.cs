using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Core.Services.RemoteAssist;

namespace AntarusPoFinder.App;

public partial class App : Application
{
    private async Task RunRustDeskGuardAsync()
    {
        var result = await Services.RustDeskAccessGuard.RunAsync();
        Shutdown(result);
    }

    private static readonly string CrashLogPath = Path.Combine(ConfigService.AppData, "crash.log");

    /// <summary>Set right after AppServices is constructed below — null until then, so a crash
    /// during the very earliest startup (before there's a Database/ConfigService to attach a ticket
    /// to) just falls back to crash.log only, same as before this feature existed.</summary>
    private AppServices? _services;

    // ── Single instance ──────────────────────────────────────────────────────
    // Root cause of "обновление ставится, а после перезапуска всё равно старая версия": nothing
    // ever stopped the app being launched more than once — a double-click of the desktop shortcut
    // that looked like it did nothing (because the previous launch was already sitting minimized in
    // the tray) just spawned another full process. AppUpdateService.InstallAndRestart only waits for the
    // ONE process that triggered the update to exit before moving the staged .exe into place — if a
    // second copy was still alive, it still had the same self-contained single-file exe open/mapped,
    // so Move-Item failed (silently, until the earlier "самообновление молча падало" fix) and the
    // update never actually landed. A named Mutex makes sure only one instance is ever running: a
    // second launch just asks the first one to come to the foreground (see ShowRequestEventName) and
    // exits immediately instead of starting a second process.
    // Test-only seam, same pattern as ConfigService.AppData/ANTARUS_TEST_APPDATA: a live two-machine
    // GUI test needs two REAL AntarusPoFinder.App.exe processes running at once on the same dev
    // machine (one per simulated PC), which this machine-wide named Mutex/Event otherwise makes
    // structurally impossible regardless of ANTARUS_TEST_APPDATA — the second process would always
    // detect itself as "already running" and immediately hand off to the first + exit. Unset (the
    // production default) leaves the exact original fixed names untouched.
    private static readonly string InstanceIdSuffix =
        Environment.GetEnvironmentVariable("ANTARUS_TEST_INSTANCE_ID") is { Length: > 0 } id ? $"_{id}" : "";
    // СТАБИЛЬНАЯ ПРОГРАММА И БЕТА — РАЗНЫЕ ПРИЛОЖЕНИЯ, значит и замок у каждого свой. Общее имя
    // мьютекса делало ровно обратное тому, ради чего бету вынесли отдельно: при запущенной рабочей
    // программе ярлык беты МОЛЧА поднимал на передний план рабочее окно и закрывался. Человек видел
    // знакомое окно, считал, что смотрит бету, и отчитывался о ней по работе старой версии. Имя
    // берётся из AppIdentity, а не из имени файла или настройки, по той же причине, что и всё
    // остальное отличие беты (см. AppIdentity): настройку можно привезти с чужой машины.
    private static readonly string InstanceKind = AppIdentity.IsBeta ? "_Beta" : "";
    private static readonly string InstanceMutexName = "AntarusPoFinder_SingleInstance_5B2E1A" + InstanceKind + InstanceIdSuffix;
    private static readonly string ShowRequestEventName = "AntarusPoFinder_ShowRequest_5B2E1A" + InstanceKind + InstanceIdSuffix;
    /// <summary>Значение отсюда НИКОГДА не читают — поле существует ровно затем, чтобы держать
    /// мьютекс живым на всё время работы приложения. Локальная переменная в OnStartup дала бы сборщику
    /// право собрать мьютекс сразу после выхода из метода, финализатор освободил бы его, и вторая
    /// копия перестала бы опознавать себя как вторую. Анализатор предлагает поле удалить — нельзя.</summary>
    private static Mutex? _singleInstanceMutex;

    /// <summary>Подсказки при наведении по умолчанию появляются через ~1 с и висят 5 с — за секунду
    /// оператор успевает увести мышь и решить, что подсказки тут просто нет. Переопределяем разом на
    /// всё приложение: показывать почти сразу и держать достаточно долго, чтобы длинную подсказку
    /// успели дочитать. Через OverrideMetadata на FrameworkElement, а не неявными стилями в
    /// Styles.xaml, — это присоединённые свойства владельца подсказки, и накрыть ими вообще все
    /// контролы (включая Border/RadioButton, у которых своего неявного стиля нет) можно только так.
    /// Элемент, которому явно задали своё ToolTipService.InitialShowDelay, останется при своём.</summary>
    private static void ApplyToolTipTiming()
    {
        // OverrideMetadata допустим только до первого обращения к свойству — сюда мы приходим раньше
        // любого окна, но цена ошибки несоразмерна: скорость всплывания подсказок не тот повод, из-за
        // которого приложение имеет право не запуститься.
        try
        {
            ToolTipService.InitialShowDelayProperty.OverrideMetadata(typeof(FrameworkElement),
                new FrameworkPropertyMetadata(300));
            ToolTipService.ShowDurationProperty.OverrideMetadata(typeof(FrameworkElement),
                new FrameworkPropertyMetadata(30000));
            // Пауза, в течение которой соседние подсказки показываются мгновенно: провёл мышью по ряду
            // кнопок — вторая и третья подсказки появляются сразу, без повторного ожидания.
            ToolTipService.BetweenShowDelayProperty.OverrideMetadata(typeof(FrameworkElement),
                new FrameworkPropertyMetadata(1500));
        }
        catch { /* остаёмся на стандартных задержках WPF */ }
    }

    /// <summary>ВТОРАЯ ПРИЧИНА «МЫЛЬНЫХ ОКОН» — вёрстка мимо пиксельной сетки.
    ///
    /// WPF считает размеры в логических единицах (1/96 дюйма) и по умолчанию НЕ округляет
    /// результат до целых точек экрана. На масштабе 100 % это незаметно: логическая единица и
    /// есть точка. На 125 % — а именно столько стоит у Ильи — почти любая высота строки,
    /// отступ или рамка попадает на дробную точку, и буквы с линиями рисуются размазанными
    /// между двумя соседними пикселями.
    ///
    /// Замер на этой машине (масштаб 125 %, вёрстка из вложенных панелей и рамок, как в наших
    /// диалогах): из 16 надписей на дробной точке оказались ВСЕ 16 — например (37.5, 49.113)
    /// вместо целых. С включённым округлением — ни одной. Отсюда и «некоторые окна»: попадёт
    /// окно на дробную сетку или нет, зависит от того, какие высоты сложились в его столбце, а
    /// у диалогов с SizeToContent высота как раз и набегает из содержимого.
    ///
    /// Включается ОДНИМ присваиванием на окно, а не правкой разметки в полусотне файлов:
    /// UseLayoutRounding наследуется вниз по дереву, и значение, заданное окну, достаётся всему
    /// его содержимому — включая всплывающие плашки и подсказки, которые живут в отдельных окнах,
    /// но наследуют значение через логическое дерево (проверено).
    ///
    /// Почему через классовый обработчик, а не OverrideMetadata, как у подсказок выше:
    ///   • OverrideMetadata(typeof(FrameworkElement)) ЗАПРЕЩЁН — свойство объявлено этим же типом,
    ///     вызов падает с ArgumentException «регистрация уже выполнена»;
    ///   • OverrideMetadata(typeof(Window)) проходит, но меняет только ЗНАЧЕНИЕ ПО УМОЛЧАНИЮ, а
    ///     значения по умолчанию по дереву не наследуются: у самого окна True, у содержимого
    ///     по-прежнему False (тоже проверено). Наследование начинается только с явно заданного
    ///     значения — его и задаём.
    ///
    /// Округление касается только координат и размеров, уже посчитанных вёрсткой; оно не меняет
    /// ни шрифты, ни содержимое. Элемент, которому явно задали своё UseLayoutRounding, остаётся
    /// при своём.</summary>
    /// <remarks>internal, а не private, ради DpiAndPixelSnappingTests — диалоги в тестах не
    /// строятся (см. конец ViewsRenderTests), поэтому проверяется сам крючок: окно, которому его
    /// поставили, раздаёт округление всему содержимому.</remarks>
    internal static void ApplyPixelSnapping()
    {
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                // Loaded приходит после расчёта вёрстки, но ДО вывода окна на экран: повторный
                // проход вёрстки, который вызовет это присваивание, человек не увидит.
                if (sender is Window window) window.UseLayoutRounding = true;
            }));
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length == 1 && e.Args[0] == SandboxTicketBridge.Switch)
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            ApplyToolTipTiming();
            ApplyPixelSnapping();
            _ = SandboxTicketBridge.RunAsync();
            return;
        }
        if (e.Args.Length == 5 && e.Args[0] == "--prepare-firmware-sandbox")
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = PrepareFirmwareSandboxAsync(e.Args[1], e.Args[2], e.Args[3], e.Args[4]);
            return;
        }
        if (e.Args.Length == 1 && e.Args[0] == "--rustdesk-access-guard")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunRustDeskGuardAsync();
            return;
        }
        base.OnStartup(e);

        ApplyToolTipTiming();
        ApplyPixelSnapping();

        // Пасхалка — отдельный процесс того же exe (см. EasterEggProcess): так её видно в
        // диспетчере задач под своим именем и можно снять, не трогая Finder. Проверка стоит ДО
        // мьютекса единственного экземпляра намеренно: иначе второй процесс тут же закрылся бы,
        // разбудив первый, и никакой пасхалки не открылось бы вовсе.
        if (Services.EasterEggProcess.TryRunAsEasterEgg(
                e.Args,
                root => Views.PhotoViewerWindow.ShowAsEasterEgg(
                    Core.Services.EasterEggPhoto.List(root))))
        {
            return;
        }

        // Слепок диска по расписанию (см. DiskSnapshotCli). Проверка стоит ДО мьютекса единственного
        // экземпляра намеренно и по той же причине, что у пасхалки выше: иначе ночной прогон либо
        // закрылся бы, не сделав ничего, либо разбудил бы окно работающей программы — а фоновая
        // работа обязана быть не слышна. Окон этот путь не открывает вовсе.
        if (Services.DiskSnapshotCli.IsRequested(e.Args))
        {
            Shutdown(Services.DiskSnapshotCli.Run());
            return;
        }

        _singleInstanceMutex = new Mutex(initiallyOwned: true, name: InstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            try
            {
                using var showRequest = EventWaitHandle.OpenExisting(ShowRequestEventName);
                showRequest.Set();
            }
            catch { /* first instance hasn't created the event yet (very first startup race) — nothing to signal, not worth retrying for a launcher click */ }
            Shutdown();
            return;
        }

        // НЕОБРАБОТАННЫЕ ИСКЛЮЧЕНИЯ — на всех трёх уровнях сразу, и каждый ловит СВОЁ.
        //
        // Dispatcher — всё, что упало в обработчике события интерфейса. AppDomain — падение
        // любого другого потока; оно процесс уже не спасёт, но записать его обязано. TaskScheduler
        // — задача, результата которой никто не дождался: такое исключение не всплывает НИКУДА и
        // до появления журнала уходило в никуда вообще, а это как раз весь фоновый обмен —
        // синхронизация конфига, выкладка, слепок.
        //
        // Все три пишут в единый журнал (AppLog), который уезжает сам. До этого след оставался
        // только в crash.log на машине человека, то есть ровно там, где его никто не ищет.
        DispatcherUnhandledException += (_, args) =>
        {
            LogAndShow(args.Exception, "необработанное исключение в потоке интерфейса");
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogAndShow(args.ExceptionObject as Exception ?? new Exception(args.ExceptionObject?.ToString() ?? "Unknown error"),
                "необработанное исключение в домене приложения");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            // БЕЗ ОКНА: сюда попадает фоновая мелочь, которой человек не заказывал (оборванный
            // запрос к бакету, отвалившаяся шара), и показывать ему «Произошла ошибка» на каждую
            // такую — значит приучить закрывать окно не читая. Правило проекта: службы работают
            // молча. След остаётся в журнале, и его достаточно.
            AppLog.Error(AppLog.AreaApp, "исключение в фоновой задаче, которую никто не ждал", args.Exception);
            args.SetObserved();
        };

        AppLog.Session(AppUpdateService.CurrentVersionText, Environment.MachineName, Environment.UserName);
        Exit += (_, args) => AppLog.Info(AppLog.AreaApp, $"выход, код {args.ApplicationExitCode}");

        // Applies dark/light title-bar chrome to EVERY window in the app (MainWindow + all
        // dialogs) as soon as it loads, without needing per-window code — Window.SourceInitialized
        // isn't a RoutedEvent so it can't be class-handled; Loaded is close enough (HWND already
        // exists by then) and avoids touching all ~10 dialog code-behind files individually.
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window w) DarkTitleBar.Apply(w, ThemeManager.Current == "dark");
            }));

        // Колесо мыши над закрытым выпадающим списком больше не меняет его значение — см.
        // ComboBoxWheelGuard. Ставится здесь же и по той же причине, что и заголовок окна выше:
        // одним обработчиком на весь класс, а не по строчке в каждом из десятков окон.
        ComboBoxWheelGuard.Install();

        Services.UiSnapshotService.Note("старт: создаю AppServices");
        if (Services.FirmwareSandboxGuard.Active)
        {
            try
            {
                Services.FirmwareSandboxGuard.Validate(Environment.GetEnvironmentVariable("ANTARUS_TEST_APPDATA"),
                    Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SOURCE"));
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Локальная тестовая копия Finder", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(1);
                return;
            }
        }
        var services = new AppServices();
        if (Services.FirmwareSandboxGuard.Active)
        {
            var source = Path.GetFullPath(Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SOURCE")!);
            services.Cfg.SetRootPath(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(source))!);
            services.Cfg.SetSecondDiskPath("");
            services.Cfg.SetS3Publish(false);
            services.Cfg.SetBackupToS3(false);
            services.Cfg.SetBackupEnabled(false);
            services.Cfg.SetEmailEnabled(false);
            services.Cfg.SetAutoDiagnosticsEnabled(false);
            services.Cfg.Set("app_auto_update", "false");
        }
        _services = services;
        Services.UiSnapshotService.Note("AppServices готовы");

        // Настройки → Общие → «Требовать вход по AD при запуске» (per-machine, off by default —
        // see ConfigService.AdRequireLogin). AdLastLogin is whichever login last authenticated on
        // THIS machine (set by this gate or the optional in-app switch-role dialog); if their cached
        // session (AdSessionService) already covers "now", skip straight to MainWindow with whatever
        // role is already persisted (cfg.CurrentRole()) — same as if this setting were off. Closing
        // the dialog without a successful login (Cancel/X/Alt+F4) exits the app entirely rather than
        // opening MainWindow half-authenticated.
        var lastLogin = services.Cfg.AdLastLogin();
        var sessionValid = AdSessionService.IsValid(services.Db, lastLogin, DateTime.Now);
        // В режиме самоснимка окно входа пропускаем: прогон идёт без человека, вводить логин
        // некому, и приложение просто висело бы на диалоге — так и случилось при первых запусках.
        // К безопасности это отношения не имеет: режим включается переменной окружения на
        // изолированном профиле, а не настройкой, которая могла бы приехать с чужой машины.
        if (!Services.UiSnapshotService.Enabled
            && AdSessionService.ShouldPromptAtStartup(services.Cfg.AdRequireLogin(), sessionValid))
        {
            // Default ShutdownMode (OnLastWindowClose) would otherwise auto-shutdown the moment this
            // dialog — the only open window so far — closes, whether it succeeded or not, racing the
            // MainWindow this method still needs to create right below on success. Restored to the
            // normal OnLastWindowClose just before MainWindow.Show() so closing IT still exits the
            // app exactly as before this gate existed.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var loginDialog = new AdStartupLoginDialog(services);
            if (loginDialog.ShowDialog() != true)
            {
                Shutdown();
                return;
            }
            // AdStartupLoginDialog уже проставило CurrentAdLogin на успешном входе.
        }
        else if (!string.IsNullOrWhiteSpace(lastLogin))
        {
            // «Кто залогинен» = последний вошедший по AD на ЭТОЙ машине (тот же логин, что уходит в
            // автора тикетов, см. AppServices.CurrentUserName). Раньше он восстанавливался ТОЛЬКО когда
            // включён обязательный вход по AD и его сессия ещё жива. Из-за этого при выключенном гейте
            // (а это дефолт) после ЛЮБОГО перезапуска — в первую очередь после авто-обновления, которое
            // само перезапускает приложение, — «кто залогинен» слева сверху и автор тикетов молча
            // откатывались на общий Windows-аккаунт смены, хотя человек входил по AD. Это и есть жалоба
            // «после обновления слетает логин». Теперь логин восстанавливается независимо от гейта;
            // очищает его только кнопка «Выход» (Database.DeleteAdLoginSession + SetAdLastLogin("")).
            services.CurrentAdLogin = lastLogin;
        }

        ShutdownMode = ShutdownMode.OnLastWindowClose;
        Services.UiSnapshotService.Note("создаю главное окно");
        MainWindow window;
        try
        {
            window = new MainWindow(services);
        }
        catch (Exception ex)
        {
            // В режиме прогона исключение построения окна обязано попасть в журнал целиком: без
            // него на экране только «Ошибка» в окне, которое некому прочитать.
            Services.UiSnapshotService.Note("ОШИБКА построения окна: " + ex);
            throw;
        }
        Services.UiSnapshotService.Note("главное окно создано");
        MainWindow = window;
        Exit += (_, _) => services.MobileServer.Stop();
        services.MobileServer.Restore(services);

        // Set BEFORE Show() so the window never flashes visible-then-minimizes — see
        // ConfigService.AppStartMinimized (per-machine, applies regardless of whether this launch
        // came from a double-click or the Windows autostart Run-key entry, see AutostartService).
        // If "закрытие окна -> трей" is also on, MainWindow's own StateChanged handler (already
        // subscribed inside the constructor above, i.e. before Show() runs) hides it straight to
        // the tray the moment Show() realizes this Minimized state — no separate code path needed.
        //
        // EXCEPT on the very first run (onboarding not shown yet, see ConfigService.OnboardingShown
        // / MainWindow.MainWindow_ContentRendered): a brand-new install has this setting on by
        // default (Раунд 38), so a genuinely new user launching for the first time would otherwise
        // see nothing but a tray icon and never discover the onboarding tour or the window at all.
        // Every later launch respects the setting normally — this only overrides the one and only
        // first launch, before onboarding_shown ever gets set to true.
        if (services.Cfg.AppStartMinimized() && services.Cfg.OnboardingShown())
            window.WindowState = WindowState.Minimized;

        window.Show();

        StartShowRequestListener(window);
    }

    private async Task PrepareFirmwareSandboxAsync(string snapshot, string profile, string po, string resultPath)
    {
        try
        {
            var result = await Task.Run(() => Services.FirmwareSandboxDatabaseBuilder.Create(snapshot, profile, po,
                progress: (done, total) =>
                {
                    try { File.WriteAllText(resultPath + ".progress", $"{done}/{total}"); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }));
            Services.FirmwareSandboxGuard.Validate(profile, po);
            var text = System.Text.Json.JsonSerializer.Serialize(new { ok = true, result.DatabasePath,
                result.Verified, unverified = result.Unverified.Count, report = Path.Combine(profile, "sandbox-unverified.txt") });
            await File.WriteAllTextAsync(resultPath, text);
            Shutdown(0);
        }
        catch (Exception ex)
        {
            try { await File.WriteAllTextAsync(resultPath, System.Text.Json.JsonSerializer.Serialize(new { ok = false, error = ex.Message })); }
            catch { }
            Shutdown(1);
        }
    }

    /// <summary>Background thread that waits on the named event a second (blocked) launch signals
    /// in OnStartup above, and brings this — the only — instance to the foreground in response.
    /// AutoReset so it keeps listening across repeated shortcut clicks for the lifetime of the app.</summary>
    private static void StartShowRequestListener(MainWindow window)
    {
        var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, ShowRequestEventName);
        var thread = new Thread(() =>
        {
            while (true)
            {
                showRequest.WaitOne();
                window.Dispatcher.Invoke(window.RestoreFromTray);
            }
        })
        { IsBackground = true };
        thread.Start();
    }

    private void LogAndShow(Exception ex) => LogAndShow(ex, "необработанное исключение");

    /// <param name="where">Откуда прилетело: поток интерфейса, фоновая задача или домен целиком.
    /// Это не мелочь — «упало в Dispatcher» и «упала задача, которую никто не ждал» чинятся
    /// по-разному, а по стеку одного это видно не всегда.</param>
    private void LogAndShow(Exception ex, string where)
    {
        // Единый журнал (AppLog) — главный след: по нему падение уезжает в тихий канал само и
        // находится без жалобы. crash.log остаётся как был — он открывается глазами на самой
        // машине и существует дольше, чем этот журнал.
        AppLog.Error(AppLog.AreaApp, where, ex);

        try
        {
            Directory.CreateDirectory(ConfigService.AppData);
            File.AppendAllText(CrashLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]\n{ex}\n\n");
        }
        catch { /* logging is best-effort */ }

        // crash.log stays the primary/always-on record (above) — this is an additional, more
        // visible channel: an open ticket the administrator sees on the Тикеты page without having
        // to go dig through a log file on a machine they may not even have remote access to.
        // Deliberately isolated in its own try/catch (see ReportCrashAsTicket) — a crash handler
        // must never itself throw, and the app/database can be in a genuinely broken state right
        // when this runs (that's *why* we're here), so a failure to file the ticket is silently
        // swallowed rather than surfaced.
        ReportCrashAsTicket(ex);

        MessageBox.Show(
            $"Произошла ошибка:\n\n{ex.Message}\n\nПодробности записаны в:\n{CrashLogPath}",
            "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    /// <summary>Best-effort: files an auto-generated ticket (CreatedByRole="system", distinguishing
    /// it from one a person typed in via TicketsView) for an unhandled exception, so crashes surface
    /// on the administrator's Тикеты page instead of only in a per-machine crash.log they'd have to
    /// know to go look at. CreatedBy is still the real Windows login (not a generic "system" user) —
    /// useful for the administrator to know who hit it, and lets that same person see it too under
    /// "свои тикеты" if they open Тикеты themselves.</summary>
    private void ReportCrashAsTicket(Exception ex)
    {
        if (_services is null) return; // crashed before AppServices existed — nothing to attach this to
        try
        {
            var now = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff");
            var ticket = new Ticket
            {
                Id = Guid.NewGuid().ToString(),
                Type = TicketType.Bug,
                Text = $"{TicketAutoReports.TextPrefix}\n{ex.GetType().FullName}: {ex.Message}\n\n{ex}",
                Status = TicketStatus.Open,
                CreatedBy = _services.CurrentUserName,
                CreatedByRole = TicketAutoReports.SystemRole,
                CreatedAt = now,
                UpdatedAt = now,
                RustDeskId = RustDeskService.ReadLocalId() ?? "",
                MachineName = Environment.MachineName,
            };
            _services.Db.InsertTicketIfMissing(ticket);

            var (filename, payload) = TicketSyncService.BuildCreateEvent(ticket);
            _services.Db.EnqueueTicketOutbox(filename, payload);

            var root = _services.Cfg.RootPath();
            if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
                TicketSyncService.FlushOutbox(_services, root);
        }
        catch { /* best effort — crash.log above is still the primary record either way */ }
    }
}
