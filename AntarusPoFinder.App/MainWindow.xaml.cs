using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Navigation;
using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App;

public partial class MainWindow : Window
{
    private readonly AppServices _services;
    private readonly MainWindowViewModel _vm;
    private System.Windows.Forms.NotifyIcon? _trayIcon;

    /// <summary>Счётчик быстрых кликов по номеру версии в сайдбаре — тихая пасхалка (см.
    /// EasterEggClickCounter/EasterEggPhoto и SidebarVersionText_MouseLeftButtonDown).</summary>
    private readonly EasterEggClickCounter _versionClicks = new();

    /// <summary>Escape hatch for code that must guarantee the process actually exits — the self-update
    /// restart flow (AppUpdateService.InstallAndRestartAsync) calls Application.Current.Shutdown()
    /// and then waits for THIS process to die before moving the staged exe into place; if the
    /// "закрытие сворачивает в трей" setting is on, Window_Closing would otherwise cancel that
    /// shutdown (WPF aborts Application.Shutdown() entirely when any window cancels its Closing) and
    /// the update would hang forever waiting for a process that never exits. Set right before calling
    /// Shutdown(), never reset — the process is going down either way once that happens.</summary>
    public static bool ForceRealExit { get; set; }

    private static readonly Dictionary<string, (string Title, string Body)> NavStepText = new()
    {
        ["inspection"] = ("Осмотр", "Здесь сохраняются фото и сканы при осмотре оборудования — можно загрузить с телефона по QR-коду."),
        ["newversions"] = ("Модерация прошивок", "Загруженные версии ждут здесь разметки тегами/описанием и подтверждения релиза (прошивка всё равно отображается при поиске)."),
        ["upload"] = ("Загрузка ПО", "Здесь загружаются новые версии прошивок в общий архив."),
        ["params"] = ("Параметры ПЧ/УПП", "Файлы параметров преобразователей частоты и приводов."),
        ["network"] = ("Сетевые диски","Путь к диску и папка осмотра — настраивается на каждом компьютере отдельно. Справочник оборудования подтягивается и отправляется на общий диск сам, без ручного интервала."),
        ["tickets"] = ("Тикеты", "Баг-репорты и предложения — наладчик и программист видят только свои, администратор видит и закрывает все."),
    };

    public MainWindow(AppServices services)
    {
        InitializeComponent();
        if (Services.FirmwareSandboxGuard.Active)
            Title = "Antarus ПО Finder — локальная тестовая копия new/ПО";
        _services = services;
        _vm = new MainWindowViewModel(services);
        DataContext = _vm;

        // Постоянно видимая версия приложения в сайдбаре — тот же источник (и то же 3-компонентное
        // форматирование), что и строка "Текущая версия: …" в Настройках → Общие → Обновление
        // приложения (см. AppUpdateService.CurrentVersionText), так что оба места не могут разойтись.
        SidebarVersionText.Text = Services.FirmwareSandboxGuard.Active
            ? $"v{AppUpdateService.CurrentVersionText} · локальная копия NEW"
            : $"v{AppUpdateService.CurrentVersionText}";

        // Отметиться в общем списке подключений: кто эта машина, под кем работают, какая версия и
        // какой канал. Отсюда же берётся подпись снимка конфига — по ней остальные решают, доверять
        // ли нашим правкам (см. Database.SyncParticipants, VersionGate).
        //
        // Делается на старте, а не только при обмене: машина, которая месяц не синхронизировалась,
        // должна быть видна в списке именно как отставшая, а не отсутствовать вовсе.
        try
        {
            services.Db.SetSetting(Core.Data.Database.OwnAppVersionKey, AppUpdateService.CurrentVersionText);
            services.Db.RecordOwnParticipation(
                Environment.MachineName,
                services.CurrentUserName,
                AppUpdateService.CurrentVersionText,
                Core.Domain.AppIdentity.IsBeta ? "бета" : "рабочая");

            // И СЕАНС РАБОТЫ — отдельной строкой (см. Core/Domain/AppSession.cs). Строка выше
            // говорит, какая версия у этой УСТАНОВКИ; эта — что прямо сейчас запущен вот такой
            // экземпляр, и его можно завершить. Под одной установкой за день работают двое, и
            // отключать надо того, кто мешает сейчас.
            services.Db.StartSession(new Core.Domain.AppSession
            {
                SessionId = services.SessionId,
                OriginId = services.Db.UsageOriginId(),
                MachineName = Environment.MachineName,
                UserLogin = services.CurrentUserName,
                AppVersion = AppUpdateService.CurrentVersionText,
                Channel = Core.Domain.AppIdentity.IsBeta ? "бета" : "рабочая",
            });

            // Уборка давно закрытых сеансов — здесь же, на старте: один запрос по дате, а делать
            // её по таймеру значило бы заводить таймер ради того, что успевает устареть за сутки.
            services.Db.PruneOldSessions(DateTime.Now, TimeSpan.FromDays(services.Cfg.SessionKeepDays()));
            _ = Task.Run(() =>
            {
                try { ConfigSyncService.PushOwnSessions(services, services.Cfg.RootPath()); }
                catch { }
            });
        }
        catch
        {
            // Список подключений — удобство, а не условие работы: не записалось, значит не
            // записалось, программа открывается дальше.
        }

        // Версия ниже той, которой общий конфиг ещё доверяет: сказать об этом сразу и прямо.
        Loaded += (_, _) => WarnIfOutdated();

        // Настройки значком в нижней строке («настройки можно значком рядом с уведомлениями
        // сделать чтобы не занимало лишнее место»). Показываем значок — убираем кнопку, иначе одно
        // и то же оказалось бы в двух местах сразу; к тому же секции «Дополнительно», где эта
        // кнопка жила, больше нет вовсе (MainWindowViewModel.MoreSectionVisible).
        SettingsIconButton.Visibility = Visibility.Visible;
        SettingsNavButton.Visibility = Visibility.Collapsed;

        // Режим самоснимка цепляется к Loaded, а НЕ к ContentRendered. Разница принципиальная: без
        // активного рабочего стола (отключённая сессия, RDP в фоне) окно до отрисовки не доходит
        // вовсе, ContentRendered не наступает, и прогон молча не начинался — первые два запуска
        // провисели без единого кадра и без строчки в журнале. Loaded срабатывает после построения
        // дерева, то есть ровно тогда, когда рисовать уже есть что.
        if (Services.UiSnapshotService.Enabled)
            Loaded += (_, _) => Services.UiSnapshotService.RunAndExit(this, _vm, services);

        // Переход между страницами. Движение короткое и однократное — см. AnimatePageChange:
        // экран рабочий, и анимация здесь не украшение, а подсказка «содержимое сменилось».
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ViewModels.MainWindowViewModel.CurrentPageContent))
                AnimatePageChange();
        };

        ContentRendered += MainWindow_ContentRendered;
        InitTrayIcon();
        Closing += MainWindow_Closing;
        StateChanged += MainWindow_StateChanged;
    }

    /// <summary>Появление новой страницы: короткий сдвиг снизу вверх с проявлением.
    ///
    /// Зачем вообще. Просьба Ильи — «будто бы мы на ПК перенесли этот дизайн мобильный»: половину
    /// этого ощущения дают именно переходы, без них смена экрана читается как мигание.
    ///
    /// 160 мс и 12 пикселей — сознательно мало. Это рабочий инструмент: наладчик переключает экраны
    /// десятки раз за смену, и анимация, которую приходится ЖДАТЬ, раздражает ровно с третьего
    /// раза. Движение должно быть заметно краем глаза и закончиться раньше, чем его осознают.</summary>
    /// <summary>Окно «обновитесь», когда версия ниже минимальной.
    ///
    /// Показывается один раз за запуск и не блокирует работу: человек посреди смены у шкафа не
    /// должен оказаться запертым. Запрещается другое — обмен конфигом: его правки всё равно не
    /// примут на той стороне (см. карантин в Database.ConfigExchange), и честнее сказать об этом
    /// здесь, чем дать ему полдня считать, что он делится работой.</summary>
    private void WarnIfOutdated()
    {
        // ⚠️ ОСТАЁТСЯ БЕТА-ПОВЕДЕНИЕМ И ПОСЛЕ ВЫПУСКА 2.2. Это половина карантина по минимальной
        // версии; вторая половина — отказ принимать чужой снимок (Database.ConfigExchange). Обе
        // держатся вместе: окно «вы устарели» без отказа принимать — пустая угроза, а отказ без
        // окна — молчаливая поломка обмена. Выпускать карантин можно только целиком и только
        // убедившись на живых машинах, что min_app_version выставлен осмысленно: ошибка в нём
        // выкидывает из обмена всю контору разом.
        //
        // Подпись своей версии рабочая сборка ставит и так, поэтому в списке подключений она
        // видна наравне с остальными.
        if (!Core.Domain.AppIdentity.IsBeta) return;

        try
        {
            var minimum = _services.Cfg.MinAppVersion();
            if (Core.Services.VersionGate.IsTrusted(AppUpdateService.CurrentVersionText, minimum)) return;

            AppMessageBox.Show(
                "Эта версия устарела и больше не участвует в обмене." + Environment.NewLine + Environment.NewLine +
                Core.Services.VersionGate.Explain(AppUpdateService.CurrentVersionText, minimum) +
                Environment.NewLine + Environment.NewLine +
                "Ваши правки сейчас НЕ доезжают до коллег, а их правки не применяются у вас: так убирают " +
                "ошибки, которые расходились именно между старой и новой версией." + Environment.NewLine + Environment.NewLine +
                "Обновитесь: Настройки → Общие → Обновление приложения.",
                "Требуется обновление", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch
        {
            // Предупреждение не должно мешать запуску ни при каких обстоятельствах.
        }
    }

    private void AnimatePageChange()
    {
        var duration = new Duration(TimeSpan.FromMilliseconds(160));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        PageHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration));
        PageShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(12, 0, duration) { EasingFunction = ease });

        // Карточки подхватываются ПОСЛЕ раскладки: до неё страница ещё не построена, искать в ней
        // нечего. Loaded — первый приоритет, на котором дерево уже есть.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(StaggerCards));
    }

    /// <summary>Карточки страницы появляются не разом, а каскадом — по очереди, с шагом в 35 мс.
    ///
    /// Ровно это и отличает мобильный интерфейс от настольного: экран не «возникает», а
    /// собирается, и глаз успевает заметить, из чего он состоит. Просьба Ильи — «будто бы мы на ПК
    /// перенесли этот дизайн мобильный».
    ///
    /// Ограничения сознательные. Первые ПЯТЬ карточек: дальше каскад превращается в ожидание, а
    /// нижние карточки на экран всё равно не попадают без прокрутки. Смещение 10 пикселей и 180 мс
    /// на карточку — движение заметно краем глаза и заканчивается раньше, чем его осознают.
    ///
    /// ⚠️ Трогаются только карточки БЕЗ собственного преобразования, и своё снимается по окончании.
    /// Чужой RenderTransform здесь — это чья-то живая анимация (плашки, полосы загрузки), и
    /// затереть её значило бы сломать её молча.</summary>
    private void StaggerCards()
    {
        if (PageHost.Content is not DependencyObject root) return;

        var step = 0;
        foreach (var card in FindCards(root))
        {
            if (step >= 5) break;
            if (card.RenderTransform is not null && card.RenderTransform != Transform.Identity) continue;

            // ⚠️ БАЗОВОЕ ЗНАЧЕНИЕ — НОЛЬ, а сдвиг задаётся только анимацией (From=10) с
            // FillBehavior.Stop. Так карточка возвращается на место САМА, даже если анимацию
            // оборвали переходом на другую страницу. Прежний вариант (TranslateTransform(0,10) и
            // возврат в обработчике Completed) при обрыве оставлял карточку сдвинутой на дробный
            // пиксель — а текст на дробной позиции рисуется размыто. Похоже, именно это Илья и
            // увидел: «в настройках во вкладке общее блок оформление будто бы размыт».
            var shift = new TranslateTransform(0, 0);
            card.RenderTransform = shift;
            var animation = new DoubleAnimation(10, 0, new Duration(TimeSpan.FromMilliseconds(180)))
            {
                BeginTime = TimeSpan.FromMilliseconds(35 * step),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            };
            var finished = card;
            animation.Completed += (_, _) => finished.RenderTransform = Transform.Identity;
            shift.BeginAnimation(TranslateTransform.YProperty, animation);
            step++;
        }
    }

    /// <summary>Карточки страницы — сверху вниз, по уровням. Вглубь найденной карточки не идём:
    /// вложенная карточка — часть своей, а не следующая в каскаде, и отдельное движение внутри уже
    /// движущейся карточки читается как рябь.</summary>
    private static IEnumerable<System.Windows.Controls.Border> FindCards(DependencyObject root)
    {
        // Обход в ШИРИНУ и с потолком в 1500 узлов. Карточки лежат у самого верха страницы, а вот
        // низ дерева бывает каким угодно: выдача поиска — это сотни строк со своей разметкой внутри.
        // В глубину и без потолка поиск пяти карточек иногда означал бы обход всей выдачи, и платил
        // бы за это каждый переход между экранами.
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        var visited = 0;

        while (queue.Count > 0 && visited < 1500)
        {
            var node = queue.Dequeue();
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
            {
                visited++;
                var child = VisualTreeHelper.GetChild(node, i);
                // Внутрь найденной карточки не идём: вложенная карточка — часть своей.
                if (child is System.Windows.Controls.Border border && IsCard(border)) yield return border;
                else queue.Enqueue(child);
            }
        }
    }

    /// <summary>Карточка — это Border со стилем CardBorder. По стилю, а не по виду: «похоже на
    /// карточку» нельзя ни проверить, ни удержать, а стиль — то же самое определение, по которому
    /// карточку рисует тема.</summary>
    private static bool IsCard(System.Windows.Controls.Border border) =>
        border.Style is not null
        && border.TryFindResource("CardBorder") is Style card
        && ReferenceEquals(border.Style, card);

    // ── Системный трей ───────────────────────────────────────────────────────
    // See ConfigService.CloseAction: "close" (default) leaves the X button/taskbar-minimize behaving
    // exactly as before this feature existed; "tray" hides the window instead of exiting/minimizing
    // to the taskbar. The NotifyIcon itself is created once up front but stays invisible until the
    // window is actually hidden to it — nothing to click on otherwise.

    private void InitTrayIcon()
    {
        try
        {
            var exePath = System.Environment.ProcessPath ?? System.Reflection.Assembly.GetExecutingAssembly().Location;
            var icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);

            var menu = new System.Windows.Forms.ContextMenuStrip();
            menu.Items.Add("Открыть", null, (_, _) => RestoreFromTray());
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add("Выход", null, (_, _) =>
            {
                ForceRealExit = true;
                Close();
            });

            _trayIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = icon,
                Text = "Antarus ПО Finder",
                ContextMenuStrip = menu,
                Visible = false,
            };
            _trayIcon.MouseClick += (_, e) =>
            {
                // Click (left) and DoubleClick both restore — matches Проводник-style tray icons
                // where either a single or double click is enough, no need to hit it twice.
                if (e.Button == System.Windows.Forms.MouseButtons.Left) RestoreFromTray();
            };
        }
        catch { /* best effort — if the exe's icon can't be extracted, tray support silently degrades to "always close" */ }
    }

    /// <summary>Called both from the tray menu/icon click and from App's single-instance listener
    /// (a second launch of the shortcut while this instance is already running signals this one to
    /// come to the foreground instead of a new process starting — see App.OnStartup).</summary>
    internal void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>⚠️ Закрытие программы посреди долгой операции.
    ///
    /// Пока окно заливки было модальным, закрыть программу во время неё было физически невозможно.
    /// Теперь главное окно свободно, и крестик на нём убил бы процесс вместе с заливкой — в худшем
    /// случае посреди форматирования ядра ПЛК, то есть оставил бы контроллер без прошивки. Поэтому
    /// спрашиваем и перечисляем, что именно идёт.
    ///
    /// Сворачивание в трей этого не касается: программа при нём не закрывается, операция живёт
    /// дальше — поэтому проверка стоит ПОСЛЕ ветки трея.</summary>
    private bool ConfirmExitDuringLongOperations()
    {
        var active = _services.Operations.Active;
        if (active.Count == 0) return true;

        var what = string.Join(Environment.NewLine, active.Select(o => "  • " + o.Title));
        var answer = AppMessageBox.Show(
            "Сейчас идёт незаконченная работа:" + Environment.NewLine + what + Environment.NewLine +
            Environment.NewLine +
            "Если закрыть программу, она оборвётся на середине. Заливка в ПЛК при этом может " +
            "оставить контроллер без рабочей прошивки." + Environment.NewLine + Environment.NewLine +
            "Всё равно закрыть?",
            "Antarus ПО Finder", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        return answer == MessageBoxResult.Yes;
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!ForceRealExit && _trayIcon is not null && _services.Cfg.CloseAction() == "tray")
        {
            e.Cancel = true;
            Hide();
            _trayIcon.Visible = true;
            return;
        }

        if (!ConfirmExitDuringLongOperations())
        {
            e.Cancel = true;
            return;
        }

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        // Сеанс закончился. Отметка ставится здесь, а не только когда сеанс завершил администратор:
        // обычный выход — это тоже конец сеанса, и без этой строки он висел бы «работает» ещё
        // полчаса, до протухания отметки (AppSessions.StaleAfter). Протухание — страховка на случай
        // «выключили по питанию», а не обычный путь.
        try
        {
            _services.Db.CloseSession(_services.SessionId);
            _ = Task.Run(() =>
            {
                try { ConfigSyncService.PushOwnSessions(_services, _services.Cfg.RootPath()); }
                catch { }
            });
        }
        catch { /* программа всё равно закрывается — падать на этом нечего */ }
    }

    /// <summary>Optional but natural extension of "сворачивать в трей": the taskbar's own minimize
    /// button behaves the same way once that setting is on, not just the X button.</summary>
    private void MainWindow_StateChanged(object? sender, System.EventArgs e)
    {
        if (WindowState != WindowState.Minimized || _trayIcon is null) return;
        if (_services.Cfg.CloseAction() != "tray") return;
        Hide();
        _trayIcon.Visible = true;
    }

    private void MainWindow_ContentRendered(object? sender, System.EventArgs e)
    {
        ContentRendered -= MainWindow_ContentRendered;

        // В режиме самоснимка обучение не показываем: оно перекрыло бы собой все снимки до единого.
        if (Services.UiSnapshotService.Enabled) return;

        if (!_services.Cfg.OnboardingShown())
            ShowOnboarding(markAsShown: true);
        SetupOnboardingButton();
    }

    /// <summary>Кнопка «Обучение» в меню — только для того, кто здесь впервые.
    ///
    /// Раньше она висела в списке всегда. Человеку, который работает в программе каждый день, она
    /// не нужна ни разу, а место в меню занимает наравне с тем, чем пользуются постоянно. Поэтому:
    /// у новичка она видна и уходит сама через несколько минут (успел заметить — успел нажать), у
    /// остальных её нет вовсе. Пройти обучение заново можно из Настройки → Общие, и это честнее:
    /// редкое действие живёт там, где его будут искать осознанно.
    ///
    /// Отсчёт от ПОЯВЛЕНИЯ окна, а не от запуска: до первой отрисовки кнопки на экране ещё нет.</summary>
    private void SetupOnboardingButton()
    {
        // Признак «уже показывали» ставится тем же обучением при первом запуске, поэтому к этому
        // месту он у новичка уже true. Отличаем по тому, показывали ли обучение ПРЯМО СЕЙЧАС.
        if (!_onboardingJustShown)
        {
            OnboardingNavButton.Visibility = Visibility.Collapsed;
            HelpSectionHeader.Visibility = Visibility.Collapsed;
            return;
        }

        OnboardingNavButton.Visibility = Visibility.Visible;
        HelpSectionHeader.Visibility = Visibility.Visible;
        var hide = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        hide.Tick += (_, _) =>
        {
            hide.Stop();
            OnboardingNavButton.Visibility = Visibility.Collapsed;
            HelpSectionHeader.Visibility = Visibility.Collapsed;
        };
        hide.Start();
    }

    /// <summary>Обучение показали в этом запуске — значит человек здесь впервые.</summary>
    private bool _onboardingJustShown;

    private void ShowOnboarding_Click(object sender, RoutedEventArgs e) => ShowOnboarding(markAsShown: false);

    /// <summary>Запустить тур из настроек. Отдельный метод, а не публичный ShowOnboarding: снаружи
    /// нужно ровно «пройти заново», без выбора, отмечать ли показ.</summary>
    public void RunOnboardingAgain() => ShowOnboarding(markAsShown: false);

    /// <summary>Наклейки открываются окном поверх текущей страницы: наладчик печатает наклейку, не
    /// теряя из виду то, чем занимался (в отличие от навигации, которая сбрасывает страницу поиска).</summary>
    private void Stickers_Click(object sender, RoutedEventArgs e) =>
        StickersWindow.ShowFor(this, _services, _vm);

    /// <summary>«Сформировать паспорт» — единственная точка входа в работу с шаблоном паспорта
    /// (окном, по той же причине, что и наклейки выше). Есть ещё дубль в Настройки → Печать для
    /// администратора, который там же и загружает шаблоны, но в основном меню кнопка одна.</summary>
    private void PassportPrint_Click(object sender, RoutedEventArgs e) =>
        PassportPrintWindow.ShowFor(this, _services, _vm);

    /// <summary>Steps that dive into a page (Поиск/Загрузка ПО/Настройки) call _vm.Navigate + this
    /// window's own UpdateLayout inside their resolver — Navigate() only swaps ContentControl.
    /// Content, the actual measure/arrange for the new page's controls happens on the next layout
    /// pass, so TranslatePoint/RenderSize would read stale (0,0) values without forcing it here.</summary>
    private FrameworkElement? NavigateAndResolve(string pageId, System.Func<FrameworkElement?> resolve)
    {
        ((IAppHost)_vm).Navigate(pageId);
        UpdateLayout();
        return resolve();
    }

    private void ShowOnboarding(bool markAsShown)
    {
        if (markAsShown) _onboardingJustShown = true;
        var originalPageId = _vm.CurrentPageId;

        var steps = new List<OnboardingStep>
        {
            new(() => _vm.SidebarExperimentEnabled ? ExperimentSidebar : SidebarBorder, "Antarus ПО Finder",
                "Короткая обучалка по разделам программы. «Далее» — следующий шаг, «Пропустить всё» — закрыть сразу."),
        };

        // Настройки/Сетевые диски/Тикеты/смена темы all live inside the collapsible "ДОПОЛНИТЕЛЬНО"
        // strip now, collapsed by default (Visibility="Collapsed" — no layout position at all, so a
        // step targeting a control inside it would have nothing valid to highlight). Force it open
        // for the whole tour, restore whatever state it was actually in once the tour finishes.
        //
        // Setting MoreSectionToggle.IsChecked alone isn't enough: MoreSectionContent's Visibility is
        // driven by a Binding to that IsChecked value, and when going false→true→(restored to
        // false)→true again across repeated tour runs, the binding's own update sometimes lands
        // AFTER this method's UpdateLayout() call — that race is exactly what left "Сетевые диски"
        // highlighted as a 0-height sliver (the container existed, at its still-Collapsed layout
        // slot). SetCurrentValue forces MoreSectionContent visible immediately without tearing out
        // the Binding — restoring IsChecked below still works correctly afterward either way: if the
        // section was open before, this is already the right end state; if it was closed, setting
        // IsChecked back to false raises a real property-changed notification, and the Binding
        // reasserts Collapsed on top of this override once that fires.
        var wasMoreExpanded = MoreSectionToggle.IsChecked == true;
        MoreSectionToggle.IsChecked = true;
        MoreSectionContent.SetCurrentValue(VisibilityProperty, Visibility.Visible);

        // Ровно то же самое для секции «ДЛЯ НАЛАДЧИКА» (Параметры ПЧ/УПП, Паспорта, Модерация) — она
        // тоже сворачиваемая, и её пункты в свёрнутом виде подсвечивать не на чем.
        var wasSetupExpanded = SetupSectionToggle.IsChecked == true;
        SetupSectionToggle.IsChecked = true;
        SetupSectionContent.SetCurrentValue(VisibilityProperty, Visibility.Visible);
        UpdateLayout();

        var setupIntroShown = false;

        foreach (var navItem in _vm.NavItems.Where(n => n.IsVisible))
        {
            var pageId = navItem.PageId;

            if (pageId == "search")
            {
                // No separate "Поиск" nav-container intro step here — it only duplicated the nav
                // label and the step below, while highlighting the wrong element (sidebar button,
                // not the actual search box). Straight into the real search box.
                steps.Add(new OnboardingStep(
                    () => NavigateAndResolve("search", () => (_vm.CurrentPageContent as SearchView)?.OnboardingTarget("input")),
                    "Поиск",
                    "Просто «Найти» или Enter для поиска."));
                steps.Add(new OnboardingStep(
                    () => (_vm.CurrentPageContent as SearchView)?.OnboardingTarget("mode"),
                    "Режим поиска",
                    "Переключатель между прошивками, файлами параметров и электросхемами — отображает результат только выбранного раздела."));
                continue;
            }

            // Перед первым пунктом секции «ДЛЯ НАЛАДЧИКА» — рассказ про саму секцию: иначе тур
            // подсвечивал бы кнопки внутри блока, о существовании которого ещё не сказал.
            if (navItem.Section == NavSection.Setup && !setupIntroShown)
            {
                setupIntroShown = true;
                steps.Add(new OnboardingStep(() => _vm.SidebarExperimentEnabled ? ExperimentSetupSection : SetupSectionToggle, "Для наладчика",
                    _vm.SidebarExperimentEnabled
                        ? "Осмотр, параметры ПЧ/УПП, наклейки, паспорта и модерация прошивок собраны в одной секции. В узком меню полное название доступно в подсказке и при фокусе с клавиатуры."
                        : "Параметры ПЧ/УПП, наклейки, паспорта шкафов и модерация прошивок — нужны реже поиска, поэтому вынесены в отдельную сворачиваемую секцию. Она запоминает, свёрнутой или развёрнутой её оставили."));
            }

            if (!NavStepText.TryGetValue(pageId, out var text)) continue;
            // "Сетевые диски"/"Тикеты" (IsCompact) render in CompactNavItemsControl, everything else
            // in NavItemsControl — but NavItems is bound (unfiltered) to BOTH controls, so a compact
            // item still gets a real (just Visibility="Collapsed") container generated in
            // NavItemsControl too. Checking NavItemsControl first (as this used to) found THAT
            // collapsed container before ever reaching CompactNavItemsControl — non-null, so the
            // "?? "fallback below never ran, and the tour highlighted a zero-size collapsed element
            // wherever it happened to flow (right under the last visible item above it) instead of
            // the real button. Route by IsCompact instead of chaining "??" across both.
            var container = (navItem.Section switch
            {
                NavSection.More => CompactNavItemsControl.ItemContainerGenerator.ContainerFromItem(navItem),
                NavSection.Setup => SetupNavItemsControl.ItemContainerGenerator.ContainerFromItem(navItem),
                _ => NavItemsControl.ItemContainerGenerator.ContainerFromItem(navItem),
            }) as FrameworkElement;
            if (_vm.SidebarExperimentEnabled)
                steps.Add(new OnboardingStep(() => ResolveSidebarRoute(pageId), text.Title, text.Body));
            else
            {
                if (container is null) continue;
                steps.Add(new OnboardingStep(() => container, text.Title, text.Body));
            }

            if (pageId == "upload")
            {
                steps.Add(new OnboardingStep(
                    () => NavigateAndResolve("upload", () => (_vm.CurrentPageContent as UploadView)?.OnboardingTarget("dropzone")),
                    "Файл прошивки",
                    "Перетащите файл или папку сюда, либо нажмите для выбора — для .psl/.dpj/.kpr/.kpj контроллер подставляется автоматически."));
                steps.Add(new OnboardingStep(
                    () => (_vm.CurrentPageContent as UploadView)?.OnboardingTarget("opc"),
                    "ОПЦ заявка / SN",
                    "Для нестандартных шкафов — два независимых чекбокса: № заявки и SN шкафа. Можно включить один, другой или оба сразу."));
                steps.Add(new OnboardingStep(
                    () => (_vm.CurrentPageContent as UploadView)?.OnboardingTarget("reserve"),
                    "Резервация номера версии",
                    "Если номер нужно вписать в прошивку ДО сборки — зарезервируйте его заранее. У резервации есть срок действия (настраивается в Настройки → Резервация номеров)."));
            }
        }

        if (_vm.SidebarExperimentEnabled)
            steps.Add(new OnboardingStep(() => SidebarWidthToggle, "Ширина меню",
                "Эта кнопка сворачивает меню до значков и раскрывает обратно. Названия доступны в подсказках и с клавиатуры. Выбор запоминается на этом компьютере."));
        else
            steps.Add(new OnboardingStep(() => MoreSectionToggle, "Дополнительно",
                "Настройки, Сетевые диски, Тикеты, смена темы и обучение нужны реже, чем остальные разделы — убраны сюда и свёрнуты по умолчанию. Разворачивается кликом по этой строке."));
        steps.Add(new OnboardingStep(() => _vm.SidebarExperimentEnabled ? SettingsIconButton : SettingsNavButton, "Настройки",
            "Доступны любой роли, но по-разному: наладчику и программисту видна только вкладка «Быстрый доступ», администратору — иерархия шкафов, теги, резервация номеров и модерация полностью."));
        if (_vm.SettingsVisible)
        {
            steps.Add(new OnboardingStep(
                () => NavigateAndResolve("settings", () => (_vm.CurrentPageContent as SettingsView)?.OnboardingTarget("tabbar")),
                "Вкладки настроек",
                "Общие, Иерархия, Прошивки, Модерация, Резервация номеров, Теги, Быстрый доступ, Пользователи — у каждой вкладки свой набор действий (администратору — все, остальным ролям — только «Быстрый доступ»)."));
        }
        steps.Add(new OnboardingStep(() => NotificationsNavButton, "Уведомления",
            "Всё, что показывалось в статус-баре или баннером сверху, остаётся здесь — даже после того как баннер сам скрылся через несколько секунд."));
        // Тема и цвет переехали в Настройки → Общие → «Оформление», поэтому шаг обучения указывает
        // туда же: показывать стрелку на элемент, которого в сайдбаре больше нет, нельзя — обучение
        // упало бы на пустом месте.
        steps.Add(new OnboardingStep(() => _vm.SidebarExperimentEnabled ? ExperimentRoleSwitchButton : RoleSwitchNavButton, "Роль",
            "Наладчик, программист или администратор — от роли зависит, что видно в меню. Значок ⟳ рядом с названием роли открывает смену роли."));

        var overlay = new OnboardingOverlay(steps);
        overlay.Finished += (_, _) =>
        {
            OnboardingHost.Content = null;
            MoreSectionToggle.IsChecked = wasMoreExpanded;
            SetupSectionToggle.IsChecked = wasSetupExpanded;
            if (markAsShown) _services.Cfg.SetOnboardingShown(true);
            // The tour hops between pages to show real controls — land back where the user actually
            // was, not wherever the last step happened to leave the ContentControl.
            ((IAppHost)_vm).Navigate(originalPageId);
        };
        OnboardingHost.Content = overlay;
    }

    protected override void OnClosed(System.EventArgs e)
    {
        _services.Db.Dispose();
        base.OnClosed(e);
    }

    private void RoleSwitchButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new RoleSwitchDialog(_services, _vm.CurrentRole) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.SelectedRole is not null)
        {
            _vm.SwitchRole(dlg.SelectedRole);
        }
    }

    /// <summary>Кнопка «Выход» слева сверху. Забывает сохранённый на этом компьютере вход (чтобы
    /// стартовый гейт снова спросил AD) и тут же показывает окно входа — чтобы под этим же
    /// компьютером мог войти другой человек, не перезапуская программу. Отмена/крестик в окне
    /// входа = выйти из приложения, ровно как при отказе от входа на старте (App.OnStartup).</summary>
    private void LogOutButton_Click(object sender, RoutedEventArgs e)
    {
        var who = _services.CurrentUserName;
        var confirm = AppMessageBox.Show(
            $"Выйти из учётной записи «{who}»?\n\nПотребуется снова войти по логину и паролю AD.",
            "Выход", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        // Забыть «Запомнить вход» именно для текущего логина + сбросить «последний вошедший», иначе
        // валидная сессия молча пропустила бы гейт при повторном показе окна и «выход» был бы
        // бутафорским (см. AdSessionService.IsValid / App.OnStartup).
        var login = _services.CurrentAdLogin;
        if (!string.IsNullOrEmpty(login))
            _services.Db.DeleteAdLoginSession(login);
        _services.Cfg.SetAdLastLogin("");
        _services.CurrentAdLogin = null;

        var loginDialog = new AdStartupLoginDialog(_services) { Owner = this };
        if (loginDialog.ShowDialog() == true && loginDialog.SelectedRole is not null)
        {
            // AdStartupLoginDialog уже проставил CurrentAdLogin и роль; SwitchRole → ApplyRole
            // перерисует доступные страницы и обновит «кто залогинен» слева сверху.
            _vm.SwitchRole(loginDialog.SelectedRole);
        }
        else
        {
            // Вошёл — отказался. Как и на старте, полу-авторизованным окно не оставляем — выходим.
            ForceRealExit = true;
            Application.Current.Shutdown();
        }
    }

    // ── Пасхалка на номере версии ────────────────────────────────────────────
    // Двенадцать быстрых кликов подряд по номеру версии открывают общую папку лентой во встроенном
    // окне; те же двенадцать с зажатым Ctrl — добавляют в неё файл (копия ложится на диск). Тихо:
    // никаких подсказок и уведомлений. Вся логика счётчика — в EasterEggClickCounter (проверена
    // тестами без WPF).
    /// <summary>Щелчок по состоянию диска в нижней строке открывает «Сетевые диски» — там и путь к
    /// диску, и обмен. Тем же, чем ведёт значок синхронизации рядом: оба конца этой строки про диск
    /// ведут в одно место.</summary>
    private void DiskStatusText_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ViewModels.MainWindowViewModel vm && vm.ShowSyncDetailsCommand.CanExecute(null))
            vm.ShowSyncDetailsCommand.Execute(null);
    }

    private void SidebarVersionText_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        switch (_versionClicks.Click(System.DateTime.UtcNow, ctrl))
        {
            case EasterEggAction.Set:
                // «Добавить» — только выбрать и положить файл, без показа (см. требование).
                ImportEasterPhoto();
                break;
            case EasterEggAction.Open:
                OpenEasterPhoto();
                break;
        }
    }

    /// <summary>Открыть пасхалку — ВСЮ общую папку лентой, а не одну запомненную запись: что положил
    /// коллега, открывается и у остальных (см. EasterEggPhoto). Папка пуста — предлагаем добавить
    /// файл (тот же выбор, что по Ctrl) и сразу показываем ленту с ним. Всё тихо: диск недоступен или
    /// файлы битые — просто ничего не происходит.</summary>
    private void OpenEasterPhoto()
    {
        var root = _services.Cfg.RootPath();

        // Отдельным процессом: во весь экран, поверх всех, и снимается в диспетчере задач под
        // именем «Пасхалка», не задевая Finder. Не удалось запустить — показываем по-старому,
        // окном внутри программы: шутка не повод оставлять человека ни с чем.
        if (EasterEggPhoto.List(root).Count > 0)
        {
            if (Services.EasterEggProcess.TryLaunch(root)) return;
            if (PhotoViewerWindow.TryShow(this, EasterEggPhoto.List(root))) return;
        }

        if (ImportEasterPhoto() is not null && !Services.EasterEggProcess.TryLaunch(root))
            PhotoViewerWindow.TryShow(this, EasterEggPhoto.List(root));
    }

    /// <summary>Выбор картинки → копия в общую папку на диске. Возвращает машинно-независимый путь
    /// копии, если файл выбран и успешно скопирован. Отмена диалога, недоступный диск или ошибка
    /// копирования — null, тихо, без сообщений. Ничего не запоминается: показывается вся папка, и
    /// «какой именно файл показывать» — не настройка (именно она и расходилась между машинами).</summary>
    private string? ImportEasterPhoto()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выберите картинку, гифку или видео",
            // Список форматов берётся из Core — там же, где решается, чем файл показывать: выбрать в
            // диалоге то, что окно не откроет, невозможно по построению.
            Filter = EasterEggPhoto.DialogFilter(),
        };
        if (dlg.ShowDialog() != true) return null;

        return EasterEggPhoto.Import(_services.Cfg.RootPath(), dlg.FileName);
    }

    private void GitHubLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
