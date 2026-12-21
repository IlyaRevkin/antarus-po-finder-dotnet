using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Infrastructure;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Core.Services.RemoteAssist;

namespace AntarusPoFinder.App.Views;

public partial class SettingsView : UserControl
{
    private readonly AppServices _services;
    private readonly IAppHost _host;
    private List<FwVersionRecord> _fwVersionsData = new();
    /// <summary>Вычисленный статус (id → метка, см. FwHistoryStatus.LabelsByGroup) для ВСЕХ версий из
    /// _fwVersionsData — считается один раз на весь (неотфильтрованный) набор, а не на то, что
    /// осталось после фильтра таблицы. Иначе фильтр по тегу/статусу мог вырезать из вида реальную
    /// «текущую» версию шкафа, и оставшаяся в выдаче заменённая версия ошибочно посчиталась бы
    /// текущей — статус версии не должен зависеть от того, что сейчас показано на экране.</summary>
    private Dictionary<int, string> _fwStatusLabels = new();

    /// <summary>One row per subtype — the unified ТИПЫ/ПОДТИПЫ table. Normally a group has at least
    /// one subtype row (Database.EnsureEveryGroupHasSubtype backfills a «—» placeholder on startup),
    /// but a group CAN temporarily end up with zero: the config import mirrors subtype deletions from
    /// another machine, and the backfill only runs at startup. Such a group used to vanish from this
    /// table entirely while still being offered in Загрузка ПО's «Тип шкафа» combo — a junk type the
    /// operator could see everywhere except where it can be deleted (his exact report). It now shows
    /// as a row with Subtype == null, so it can be selected, renamed and deleted like any other.</summary>
    private class HierarchyRow
    {
        public EquipmentGroup Group { get; init; } = null!;
        public EquipmentSubType? Subtype { get; init; }
        public string GroupName => Group.Name;
        public int GroupPrefix => Group.Prefix;
        public string SubtypeName => Subtype?.Name ?? "(нет подтипов)";
        public string SubtypePrefix => Subtype is null ? "—" : Subtype.Prefix.ToString();
        public string FolderName => Subtype?.FolderName ?? Group.Name;

        /// <summary>«Инструкции на этот шкаф не будет» (см. EquipmentSubType.NoInstruction). В отличие
        /// от соседей — обычное поле, а не вычисление по Subtype: галочку переключают прямо в таблице,
        /// и строка обязана показать новое положение, не перечитывая всю иерархию из базы.</summary>
        public bool NoInstruction { get; set; }
    }

    /// <summary>Flattens controller types + their modifications into one grid: one row per modification,
    /// or a single placeholder row (ModificationId null) for a type that has none yet.</summary>
    private class ControllerModRow
    {
        public int ControllerId { get; init; }
        public string ControllerName { get; init; } = "";
        public int SortOrder { get; init; }
        public int? ModificationId { get; init; }
        public string DisplayName { get; init; } = "";
        public int HwVersion { get; init; }
        public string Description { get; init; } = "";
        public string HwVersionText => ModificationId.HasValue ? HwVersion.ToString() : "—";
    }

    private class FwRow
    {
        public FwVersionRecord Record { get; init; } = null!;
        public string GroupName => Record.GroupName;
        /// <summary>Группа записей одной и той же прошивки — заполняется ТОЛЬКО на вкладке
        /// «Модерация», где строка таблицы это прошивка целиком, а не отдельная запись (см.
        /// Core/Services/ModerationQueue). В таблице «Прошивки» рядом перечислены именно записи, и
        /// там это поле пусто: там как раз нужно видеть каждую.</summary>
        public ModerationQueueItem? Group { get; init; }
        public string SubtypeName => Group is not null ? Group.SubtypesDisplay : Record.SubtypeName;
        /// <summary>Полный состав группы подсказкой — в ней ничего не обрезано, и сразу видно,
        /// сколько записей заденет выпуск.</summary>
        public string SubtypesTooltip => Group is null ? Record.SubtypeName
            : Group.IsMulti
                ? $"Одна прошивка на {Group.SubtypeNames.Count} {ModerationQueueItem.Plural(Group.SubtypeNames.Count)}: {Group.SubtypesFull}."
                  + $"\nЗаписей в базе — {Group.RecordCount}; вывод из модерации коснётся их всех."
                : Group.SubtypesFull;
        public string CtrlName => Record.CtrlName;
        public string VersionRaw => Record.DisplayVersion;
        public string Tags => Record.Tags;
        public string DateOnly => Record.UploadDate.Length >= 10 ? Record.UploadDate[..10] : Record.UploadDate;
        public bool IsRolledBack => FwStatus.IsRolledBack(Record.Status);
        /// <summary>Выключенная строка притушена так же, как откатанная: обе не выдаются. Разделяет
        /// их столбец «Статус» («Откатана» / «Выключена») — цвет лишь говорит «эта в работе не
        /// участвует».</summary>
        public bool IsDisabled => FwStatus.IsDisabled(Record.Status);
        /// <summary>Вычисленный статус («Текущая»/«Заменена»/«Откатана» — см. FwHistoryStatus), как в
        /// Истории версий, а не сырое поле status (которое знает только active/rolled_back и потому
        /// показывало «Активна» у ВСЕХ незаменённых версий разом — жалоба «5 версий одного шкафа, у
        /// всех Активна»). Задаётся снаружи (см. PopulateFirmwareTable), т.к. вычисляется по всей
        /// группе версий шкафа, а не по одной этой записи. Грубый запасной вариант на случай, если
        /// конкретную запись почему-то не посчитали (не должно происходить в обычной работе).</summary>
        public string StatusLabel { get; init; } = "";
    }

    private class ReservationRow
    {
        public FwVersionReservation Record { get; init; } = null!;
        public string GroupName => Record.GroupName;
        public string SubtypeName => Record.SubtypeName;
        public string CtrlName => Record.CtrlName;
        public string DateOnly => Record.ReservedAt.Length >= 10 ? Record.ReservedAt[..10] : Record.ReservedAt;

        /// <summary>Human-readable countdown instead of just the raw expires_at timestamp — computed
        /// live from DateTime.Now each time this is read, so re-evaluating the binding (see
        /// SettingsView's reservation countdown timer, which calls ReservationsGrid.Items.Refresh()
        /// every 30s while this tab is visible) is enough to make the number tick down without a
        /// full DB reload. Same "yyyy-MM-dd HH:mm:ss" shape as Database.NowIso()/IsoPlusHours.</summary>
        public string ExpiresLabel
        {
            get
            {
                if (string.IsNullOrEmpty(Record.ExpiresAt)) return "не истекает";
                if (!DateTime.TryParseExact(Record.ExpiresAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var expiry))
                    return Record.ExpiresAt; // unexpected format — fall back to showing it raw

                var remaining = expiry - DateTime.Now;
                return remaining <= TimeSpan.Zero ? "истёк" : $"истечёт через {HumanizeRemaining(remaining)}";
            }
        }

        private static string HumanizeRemaining(TimeSpan ts)
        {
            if (ts.TotalDays >= 1)
            {
                var days = (int)ts.TotalDays;
                var hours = ts.Hours;
                return hours > 0 ? $"{days} дн {hours} ч" : $"{days} дн";
            }
            if (ts.TotalHours >= 1)
            {
                var hours = (int)ts.TotalHours;
                var minutes = ts.Minutes;
                return minutes > 0 ? $"{hours} ч {minutes} мин" : $"{hours} ч";
            }
            // Under an hour: show minutes, rounding up so "59 sec left" doesn't read as "0 мин".
            var totalMinutes = Math.Max(1, (int)Math.Ceiling(ts.TotalMinutes));
            return $"{totalMinutes} мин";
        }
    }

    private class AppRow
    {
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
    }

    private class AppVersionOption
    {
        public UpdateRelease Release { get; init; } = null!;
        public string Label => Release.Version == AppUpdateService.CurrentVersion
            ? $"{Release.Version} (текущая)"
            : Release.Version.ToString();
    }

    private UpdateRelease? _latestAppRelease;

    /// <summary>See SearchView.OnboardingTarget for why this exists — same reasoning.</summary>
    public FrameworkElement? OnboardingTarget(string key) => key switch
    {
        "tabbar" => TabBar,
        _ => null,
    };

    /// <summary>Ticks the "истечёт через …" reservation labels down without a DB round-trip — see
    /// ReservationRow.ExpiresLabel, which recomputes from DateTime.Now on every read, so a plain
    /// Items.Refresh() is enough. Only runs while the Reservations tab is actually visible.</summary>
    private readonly System.Windows.Threading.DispatcherTimer _reservationCountdownTimer =
        new() { Interval = TimeSpan.FromSeconds(30) };

    public SettingsView(AppServices services, IAppHost host)
    {
        InitializeComponent();
        _services = services;
        _host = host;
        _xamlTabButtons = TabBar.Children.OfType<Button>().Where(b => b != TabBtnMore).ToArray();
        _settingsMenuItems = CreateSettingsMenuItems();
        TabBtnDesign.Visibility = Visibility.Visible;
        _itSettings = new ItSettingsService(services.Cfg);
        InitializeSettingsSearch();
        Loaded += (_, _) =>
        {
            LoadGeneral();
            SetUpLocalCacheBlock();
            LoadHierarchy();
            LoadFirmwareTab();
            LoadQuickApps();
            ApplyRoleVisibility();
            BuildSidebar();
            if (ItTab.Visibility == Visibility.Visible) LoadItTab();
            _reservationCountdownTimer.Start();
        };
        Unloaded += (_, _) =>
        {
            _reservationCountdownTimer.Stop();
            CancelItChecks();
        };
        _reservationCountdownTimer.Tick += (_, _) =>
        {
            if (ReservationsTab.Visibility == Visibility.Visible)
                ReservationsGrid.Items.Refresh();
        };
        Loaded += SettingsMenu_Loaded;
        Unloaded += SettingsMenu_Unloaded;
    }

    // ── Локальные копии прошивок ──────────────────────────────────────────────
    //
    // ⚠️ ТОЛЬКО БЕТА (образец — SearchView.HideParamFilesMode): в рабочей версии карточка скрыта,
    // и уборка кэша работает по-старому.
    //
    // Почему здесь, в «Общих», а не на администраторской «Чистке диска», где блок жил раньше:
    // настройка стала ЛИЧНОЙ (ConfigSyncService.SkipSettingsKeys), а значит, её должен видеть тот,
    // чей это компьютер, — наладчик с ноутбуком, а не только администратор. На «Чистке диска»
    // блока больше нет совсем: две ручки на одну настройку расходятся, и человек верит той, что
    // попалась первой.

    /// <summary>Режимы уборки в том порядке, в каком они стоят в списке.</summary>
    private static readonly (string Value, string Label)[] CleanupModes =
    {
        (LocalCacheCleanup.Mode.Never, "Не чистить"),
        (LocalCacheCleanup.Mode.Weekly, "Раз в неделю"),
        (LocalCacheCleanup.Mode.Monthly, "Раз в месяц"),
    };

    /// <summary>Пока поля заполняются из настроек, их события не должны писать настройки
    /// обратно — иначе полузаполненная форма успевает сохраниться.</summary>
    private bool _fillingCleanupPolicy;

    /// <summary>Зовётся из Loaded, а Loaded у кэшируемой страницы приходит на КАЖДЫЙ заход
    /// (экземпляр живёт в кэше страниц MainWindowViewModel). Поэтому список режимов не дополняется,
    /// а пересобирается: иначе после третьего захода в настройки «Раз в месяц» стояло бы в списке
    /// трижды.</summary>
    private void SetUpLocalCacheBlock()
    {
        LocalCacheCard.Visibility = Visibility.Visible;
        GeneralCacheButton.Visibility = Visibility.Visible;

        _fillingCleanupPolicy = true;
        CleanupModeCombo.Items.Clear();
        foreach (var (_, label) in CleanupModes) CleanupModeCombo.Items.Add(label);
        var mode = _services.Cfg.LocalCleanupMode();
        var index = Array.FindIndex(CleanupModes, m => string.Equals(m.Value, mode, StringComparison.OrdinalIgnoreCase));
        CleanupModeCombo.SelectedIndex = index >= 0 ? index : CleanupModes.Length - 1;
        CleanupKeepDaysInput.Text = _services.Cfg.LocalCleanupKeepDays().ToString();
        CleanupMaxGbInput.Text = _services.Cfg.LocalCleanupMaxGb().ToString();
        _fillingCleanupPolicy = false;

        ShowLocalCacheState();
    }

    /// <summary>Сколько сейчас занято и сколько копий лежит. Цифра, а не обещание: решать
    /// «чистить ли чаще» без неё — гадание.</summary>
    private void ShowLocalCacheState()
    {
        try
        {
            var copies = LocalCacheCleanup.Scan(ConfigService.LocalFw);
            var gb = copies.Sum(c => c.Bytes) / 1024.0 / 1024.0 / 1024.0;
            var last = _services.Cfg.LocalCleanupLastRun();
            LocalCacheStateText.Text = copies.Count == 0
                ? "Локальных копий пока нет."
                : $"Сейчас: {copies.Count} копий, {gb:0.0} ГБ"
                  + (last.Length > 0 ? $". Последняя уборка: {last}" : ". Уборка ещё не проходила.");
        }
        catch (Exception)
        {
            LocalCacheStateText.Text = "";
        }
    }

    /// <summary>Частота уборки — выбор из списка, и записывается он сразу: промежуточных состояний
    /// у выпадающего списка не бывает.</summary>
    private void CleanupMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        // Обработчик срабатывает из разметки — до InitializeComponent полей ещё нет.
        if (!IsInitialized) return;
        if (_fillingCleanupPolicy) return;

        _services.Cfg.SetLocalCleanupMode(CleanupModes[Math.Max(0, CleanupModeCombo.SelectedIndex)].Value);
    }

    /// <summary>Числовые поля («дней» и «ГБ») пишутся ПО УХОДУ ИЗ ПОЛЯ, а не на каждое нажатие
    /// клавиши — и это не причёсывание, а починка.
    ///
    /// Пока запись шла по TextChanged, потолок применялся к НЕДОНАБРАННОМУ числу. Человек с
    /// кэшем на 40 ГБ ставит потолок «40»: первым же нажатием в настройки уходит 4 — и уборка,
    /// которая проверяет «не пора ли» раз в час и ходит сама (MainWindowViewModel.
    /// RunLocalCacheCleanupAsync), имеет полное право сработать именно в эту секунду и выместь
    /// кэш до четырёх гигабайт. Унесённое не вернуть: это локальные копии, за которыми и ехали
    /// без сети. То же и с «днями»: «90» успевает побыть «9».
    ///
    /// По уходу из поля значение ещё и нормализуется обратно в поле, поэтому на экране всегда
    /// ровно то число, по которому уборка и меряет.</summary>
    private void CleanupLimit_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        if (_fillingCleanupPolicy) return;

        if (ParseCleanupLimit(CleanupKeepDaysInput.Text) is { } days) _services.Cfg.SetLocalCleanupKeepDays(days);
        if (ParseCleanupLimit(CleanupMaxGbInput.Text) is { } gb) _services.Cfg.SetLocalCleanupMaxGb(gb);

        _fillingCleanupPolicy = true;
        CleanupKeepDaysInput.Text = _services.Cfg.LocalCleanupKeepDays().ToString();
        CleanupMaxGbInput.Text = _services.Cfg.LocalCleanupMaxGb().ToString();
        _fillingCleanupPolicy = false;

        ShowLocalCacheState();
    }

    /// <summary>Enter в поле — это «я закончил», а не «перевести строку»: человек набирает число и
    /// жмёт ввод, не трогая мышь. Без этого значение сохранялось бы только после щелчка мимо поля,
    /// и «я же нажал Enter» означало бы незаписанный потолок.</summary>
    private void CleanupLimit_KeyDown(object sender, KeyEventArgs e)
    {
        if (!IsInitialized) return;
        if (e.Key != Key.Enter) return;

        e.Handled = true;
        CleanupLimit_LostFocus(sender, e);
    }

    /// <summary>Число из поля «дней» / «ГБ». null — «не трогать настройку».
    ///
    /// ПУСТОЕ ПОЛЕ — ЭТО НОЛЬ, то есть «по объёму не убирать» / «по возрасту не убирать». Иначе
    /// снять заданный когда-то потолок было нечем: человек вычищает поле, видит пусто и уходит, а
    /// в настройках остаются прежние гигабайты, и уборка продолжает ими мерить.
    ///
    /// Нечисло («20 ГБ», минус, число длиннее int) — наоборот, не сохраняется вовсе и возвращается
    /// к прежнему значению: записать по опечатке ноль значило бы молча выключить потолок, а ругань
    /// окном на опечатку в поле, которое правят раз в год, — перебор.</summary>
    internal static int? ParseCleanupLimit(string? text)
    {
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0) return 0;
        return int.TryParse(trimmed, out var value) && value >= 0 ? value : null;
    }

    /// <summary>«Почистить сейчас» — ЕДИНСТВЕННЫЙ случай, когда уборка что-то говорит: её
    /// попросили нажатием, и молчание в ответ читалось бы как «кнопка не работает». Фоновая уборка
    /// по расписанию молчит всегда (см. MainWindowViewModel.RunLocalCacheCleanupAsync).
    ///
    /// Режим «Не чистить» здесь не обходится: кнопка говорит «применить настроенные правила», а
    /// настроенное правило в этом режиме — именно «ничего не удалять».</summary>
    private async void CleanLocalNow_Click(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;

        var policy = new LocalCacheCleanup.Policy(
            _services.Cfg.LocalCleanupMode(),
            _services.Cfg.LocalCleanupKeepDays(),
            _services.Cfg.LocalCleanupMaxGb());

        var root = ConfigService.LocalFw;
        var (removed, freed) = await Task.Run(() =>
        {
            var plan = LocalCacheCleanup.Build(root, policy, DateTime.Now);
            return (LocalCacheCleanup.Apply(plan), plan.Freed);
        });

        _services.Cfg.SetLocalCleanupLastRun(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        ShowLocalCacheState();

        _host.ShowStatus(removed == 0
            ? (policy.Enabled ? "Убирать нечего — все копии под правила не попадают."
                              : "Выбрано «Не чистить» — локальные копии не трогаем.")
            : $"Убрано копий: {removed}, освобождено {freed / 1024.0 / 1024.0 / 1024.0:0.0} ГБ.",
            category: NotificationCategory.SettingsChanged);
    }

    // ── Tab switching ─────────────────────────────────────────────────────────

    /// <summary>Все кнопки вкладок в порядке показа — один список на переключение, сброс подсветки
    /// и выбор запасной вкладки при смене роли (раньше он был выписан трижды и при добавлении
    /// вкладки его забывали в одном из трёх мест).</summary>
    private Button[] AllTabButtons() => _settingsMenuItems
        .Where(item => item.Panel is not null).Select(item => item.Button).ToArray();

    /// <summary>РАЗДЕЛЫ НАСТРОЕК ПО СМЫСЛУ — порядок и группировка бокового списка в бете.
    ///
    /// Группы ровно те же, по которым о настройках и говорят вслух: «работа» — то, во что лазят по
    /// делу; «сервис» — тикеты и хранилище, которые сюда и переехали из бокового меню («тикеты это
    /// сервисное это убрать надо в настройки»); «оборудование» — лоадер, подключение, печать;
    /// «администрирование» — то, что трогает один человек на контору и считанные разы.
    ///
    /// Порядок внутри групп — от частого к редкому, а не алфавитный: алфавит ставит «Чистку диска»
    /// рядом с «Общими», и человек каждый раз перечитывает весь список.</summary>
    private (string Group, Button Button)[] SidebarLayout() => new[]
    {
        ("", TabBtnGeneral),
        ("", TabBtnDesign),
        ("РАБОТА", TabBtnHierarchy),
        ("", TabBtnFirmware),
        ("", TabBtnModeration),
        ("", TabBtnReservations),
        ("", TabBtnTags),
        ("", TabBtnEmail),
        ("", TabBtnQuickApps),
        ("СЕРВИС", TabBtnTickets),
        ("", TabBtnNetwork),
        ("", TabBtnConnection),
        ("", TabBtnHosting),
        ("", TabBtnConnections),
        // «Сеансы» — сервисное и доступно всем: свои сеансы человек смотрит сам, чужие видит и
        // завершает только администратор (AppSessions.Visible / TerminationRefusal). Поэтому не в
        // «АДМИНИСТРИРОВАНИИ»: иначе у наладчика висел бы заголовок ради одной строки.
        ("", TabBtnSessions),
        ("", TabBtnRemoteAccess),
        ("ОБОРУДОВАНИЕ", TabBtnLoader),
        ("", TabBtnPrinting),
        ("АДМИНИСТРИРОВАНИЕ", TabBtnUsers),
        ("", TabBtnIt),
        ("", TabBtnCleanup),
    };

    /// <summary>Полнота карты экспериментального меню относительно фактических кнопок XAML.
    /// Прежняя раскладка хранится отдельно, чтобы выключение флага точно её восстанавливало.</summary>
    internal string[] TabsMissingFromSidebar()
    {
        // Сверяем с фактическими кнопками XAML, а не с другим ручным списком.
        var listed = _settingsMenuItems.Select(x => x.Button).ToHashSet();
        return _xamlTabButtons
            .Where(b => !listed.Contains(b))
            .Select(b => b.Name)
            .ToArray();
    }

    private sealed record SettingsMenuItem(string Group, Button Button, FrameworkElement? Panel,
        string Label, string Icon);

    private readonly Button[] _xamlTabButtons;
    private readonly SettingsMenuItem[] _settingsMenuItems;
    private readonly Dictionary<Button, (object Content, Style Style, object ToolTip, object AutomationName)> _legacyMenuAppearance = new();
    private double _legacyMenuScrollOffset;
    private bool GroupedSettingsMenu => _services.Cfg.UseDesignExperiment(DesignExperiments.SettingsMenu.GroupedNavigation);

    // Единственная карта нового меню: порядок, группы, панели, названия и геометрии.
    private SettingsMenuItem[] CreateSettingsMenuItems() => new[]
    {
        new SettingsMenuItem("Личное", TabBtnGeneral, GeneralTab, "Общие", "Icon.Settings"),
        new SettingsMenuItem("Личное", TabBtnDesign, DesignTab, "Дизайн", "Icon.Palette"),
        new SettingsMenuItem("Личное", TabBtnEmail, EmailTab, "Уведомления и почта", "Icon.Bell"),
        new SettingsMenuItem("Личное", TabBtnQuickApps, QuickAppsTab, "Быстрый доступ", "Icon.Apps"),
        new SettingsMenuItem("Прошивки и справочники", TabBtnHierarchy, HierarchyTab, "Иерархия", "Icon.Hierarchy"),
        new SettingsMenuItem("Прошивки и справочники", TabBtnFirmware, FirmwareTab, "Прошивки", "Icon.File"),
        new SettingsMenuItem("Прошивки и справочники", TabBtnModeration, ModerationTab, "Модерация", "Icon.Check"),
        new SettingsMenuItem("Прошивки и справочники", TabBtnReservations, ReservationsTab, "Резервация номеров", "Icon.Bookmark"),
        new SettingsMenuItem("Прошивки и справочники", TabBtnTags, TagsTab, "Теги", "Icon.Tag"),
        new SettingsMenuItem("Загрузка и печать", TabBtnLoader, LoaderTab, "Лоадер", "Icon.Download"),
        new SettingsMenuItem("Загрузка и печать", TabBtnPrinting, PrintingTab, "Печать", "Icon.Print"),
        new SettingsMenuItem("Данные и доступ", TabBtnNetwork, NetworkTab, "Сетевые диски", "Icon.Drive"),
        new SettingsMenuItem("Данные и доступ", TabBtnConnection, ConnectionTab, "Вход и обмен данными", "Icon.Link"),
        new SettingsMenuItem("Данные и доступ", TabBtnHosting, HostingTab, "Хранилище", "Icon.Cloud"),
        new SettingsMenuItem("Данные и доступ", TabBtnUsers, UsersTab, "Пользователи", "Icon.Users"),
        new SettingsMenuItem("Данные и доступ", TabBtnConnections, ConnectionsTab, "Подключённые компьютеры", "Icon.Computers"),
        new SettingsMenuItem("Данные и доступ", TabBtnSessions, SessionsTab, "Сеансы", "Icon.History"),
        new SettingsMenuItem("Данные и доступ", TabBtnRemoteAccess, RemoteAccessTab, "Удалённый доступ", "Icon.RemoteScreen"),
        new SettingsMenuItem("Сервис и обслуживание", TabBtnTickets, TicketsTab, "Тикеты", "Icon.Ticket"),
        new SettingsMenuItem("Сервис и обслуживание", TabBtnIt, ItTab, "ИТ", "Icon.Link"),
        new SettingsMenuItem("Сервис и обслуживание", TabBtnCleanup, CleanupTab, "Чистка диска", "Icon.Trash"),
    };

    private void SettingsMenu_Loaded(object sender, RoutedEventArgs e)
    {
        _services.Cfg.DesignExperimentChanged -= SettingsMenu_ExperimentChanged;
        _services.Cfg.DesignExperimentChanged += SettingsMenu_ExperimentChanged;
        RefreshSettingsMenu();
    }

    private void SettingsMenu_Unloaded(object sender, RoutedEventArgs e) =>
        _services.Cfg.DesignExperimentChanged -= SettingsMenu_ExperimentChanged;

    private void SettingsMenu_ExperimentChanged(object? sender, DesignExperimentChangedEventArgs e)
    {
        if (e.Experiment != DesignExperiments.SettingsMenu.GroupedNavigation) return;
        if (Dispatcher.CheckAccess()) RefreshSettingsMenu();
        else Dispatcher.InvokeAsync(RefreshSettingsMenu);
    }

    private void RefreshSettingsMenu()
    {
        // Только навигация: не перечитывать/сохранять формы и не запускать проверки сервисов.
        ApplySettingsMenuRoleVisibility();
        BuildSidebar();
        EnsureSettingsTabVisible();
        RefreshSettingsSearchIfOpen();
    }

    private void ApplySettingsMenuRoleVisibility()
    {
        var programmer = GroupedSettingsMenu && _services.Cfg.CurrentRole() == "programmer";
        TabBtnLoader.Visibility = programmer ? Visibility.Collapsed : Visibility.Visible;
        TabBtnPrinting.Visibility = programmer ? Visibility.Collapsed : Visibility.Visible;
        TabBtnNetwork.Visibility = Visibility.Visible;
    }

    private void EnsureSettingsTabVisible()
    {
        var allTabs = AllTabButtons();
        var active = allTabs.FirstOrDefault(b => Equals(b.Tag, "Active"));
        if (active is null || active.Visibility != Visibility.Visible)
            Tab_Click(allTabs.First(b => b.Visibility == Visibility.Visible), new RoutedEventArgs());
    }

    private void BuildSidebar()
    {
        // Оба варианта меню используют одни кнопки и сохраняют ограничения ролей.
        var wasGrouped = _legacyMenuAppearance.Count > 0;
        var grouped = GroupedSettingsMenu;
        if (grouped && !wasGrouped) _legacyMenuScrollOffset = TabBarScroll.VerticalOffset;
        RestoreLegacyMenuAppearance();
        BuildLegacySidebar();
        if (!grouped)
        {
            if (wasGrouped) TabBarScroll.ScrollToVerticalOffset(_legacyMenuScrollOffset);
            return;
        }

        TabBarScroll.Width = 256;
        TabBar.Children.Clear();
        foreach (var group in _settingsMenuItems.GroupBy(item => item.Group))
        {
            if (!group.Any(item => item.Button.Visibility == Visibility.Visible)) continue;
            TabBar.Children.Add(new TextBlock
            {
                Text = group.Key,
                Style = (Style)FindResource("SettingsMenuGroupHeading"),
            });
            foreach (var item in group)
            {
                var button = item.Button;
                _legacyMenuAppearance[button] = (button.Content, button.Style, button.ToolTip,
                    button.ReadLocalValue(System.Windows.Automation.AutomationProperties.NameProperty));
                button.Style = (Style)FindResource("SettingsMenuButton");
                button.Margin = new Thickness(0, 0, 0, 1);
                button.Padding = new Thickness(10, 7, 10, 7);
                button.ToolTip = item.Label;
                System.Windows.Automation.AutomationProperties.SetName(button, item.Label);
                var content = new Grid();
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var icon = new System.Windows.Shapes.Path
                {
                    Data = (Geometry)FindResource(item.Icon),
                    Style = (Style)FindResource("SettingsMenuIcon"),
                };
                var text = new TextBlock { Text = item.Label, Style = (Style)FindResource("SettingsMenuLabel") };
                Grid.SetColumn(text, 1);
                content.Children.Add(icon);
                content.Children.Add(text);
                button.Content = content;
                TabBar.Children.Add(button);
            }
        }
        TabBar.Children.Add(TabBtnMore);
    }

    private void RestoreLegacyMenuAppearance()
    {
        foreach (var (button, original) in _legacyMenuAppearance)
        {
            button.Content = original.Content;
            button.Style = original.Style;
            button.ToolTip = original.ToolTip;
            if (original.AutomationName == DependencyProperty.UnsetValue)
                button.ClearValue(System.Windows.Automation.AutomationProperties.NameProperty);
            else button.SetValue(System.Windows.Automation.AutomationProperties.NameProperty, original.AutomationName);
        }
        _legacyMenuAppearance.Clear();
    }

    /// <summary>БОКОВОЙ СПИСОК РАЗДЕЛОВ вместо ленты пилюль (бета 2.0).
    ///
    /// Жалоба была дважды: «пелюль сверху стало уже слишком много» и потом, уже по сделанному,
    /// «поле настроек все ещё плохо выглядит». Первый заход прятал редкие разделы под «Ещё» —
    /// пилюль стало меньше, но разделы, которые человек ищет глазами, уехали в выпадающее меню, то
    /// есть стало не лучше, а по-другому плохо.
    ///
    /// Здесь разделы стоят столбиком слева, видны все разом и разбиты подзаголовками по смыслу —
    /// так устроены настройки везде, где их больше горсти: Windows 11, macOS, телефон. Кнопки — те
    /// же самые объекты, что и в ленте: переключение, подсветка активного, права роли
    /// (ApplyRoleVisibility) работают ровно как работали, меняется только то, где они нарисованы.
    ///
    /// Зовётся ПОСЛЕ ApplyRoleVisibility: кнопки, закрытые ролью, уже скрыты, и заголовок группы,
    /// в которой не осталось ни одного видимого раздела, не показывается — иначе у наладчика висел
    /// бы пустой «АДМИНИСТРИРОВАНИЕ».</summary>
    private void BuildLegacySidebar()
    {
        // Лента переезжает из своей строки в левую колонку основной строки — и становится
        // вертикальной. Отдельного контрола под это не заводим: два списка одних и тех же разделов
        // разъехались бы при первой же добавленной вкладке.
        Grid.SetRow(TabBarScroll, 2);
        Grid.SetColumn(TabBarScroll, 0);
        Grid.SetColumnSpan(TabBarScroll, 1);
        TabBarScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        TabBarScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        TabBarScroll.Width = 224;
        TabBarScroll.Margin = new Thickness(0, 0, 20, 0);
        TabBar.Orientation = Orientation.Vertical;

        Grid.SetColumn(SettingsBody, 1);
        Grid.SetColumnSpan(SettingsBody, 1);

        TabBtnMore.Visibility = Visibility.Collapsed;

        TabBar.Children.Clear();
        foreach (var (group, button) in SidebarLayout())
        {
            if (group.Length > 0 && GroupHasVisible(group))
                TabBar.Children.Add(new TextBlock
                {
                    Text = group,
                    Style = (Style)FindResource("MutedText"),
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(10, 12, 0, 3),
                });

            // Плотнее, чем в ленте: столбиком разделов полтора десятка, и с прежними отступами
            // последние («Пользователи», «Чистка диска») уходили за нижний край окна 1280×800 —
            // видно на снимке первой сборки бокового списка.
            button.Margin = new Thickness(0, 0, 0, 1);
            button.Padding = new Thickness(12, 6, 12, 6);
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            TabBar.Children.Add(button);
        }
        TabBar.Children.Add(TabBtnMore);
    }

    /// <summary>Есть ли в группе хоть один раздел, доступный текущей роли. Нужен ровно затем, чтобы
    /// не рисовать заголовок над пустотой.</summary>
    private bool GroupHasVisible(string group)
    {
        var layout = SidebarLayout();
        var start = Array.FindIndex(layout, x => x.Group == group);
        if (start < 0) return false;
        for (var i = start; i < layout.Length; i++)
        {
            if (i > start && layout[i].Group.Length > 0) break;
            if (layout[i].Button.Visibility == Visibility.Visible) return true;
        }
        return false;
    }

    /// <summary>Вкладки, которые в бете уезжают под «Ещё»: нужны считанные разы в месяц, а ряд
    /// занимали наравне с ежедневными («пелюль сверху стало уже слишком много»). Это НЕ урезание
    /// прав: что из них вообще доступно роли, по-прежнему решает ApplyRoleVisibility, а «Ещё»
    /// показывает только разрешённое.</summary>
    private (Button Button, string Label)[] RareTabs() => new[]
    {
        (TabBtnReservations, "Резервация номеров"),
        (TabBtnQuickApps, "Быстрый доступ"),
        (TabBtnLoader, "Лоадер"),
        (TabBtnConnection, "Подключение"),
        (TabBtnPrinting, "Печать"),
        (TabBtnUsers, "Пользователи"),
        (TabBtnCleanup, "Чистка диска"),
    };

    /// <summary>Свернуть редкие вкладки под «Ещё». Зовётся ПОСЛЕ ApplyRoleVisibility: прячем только
    /// то, что этой роли и так было видно, иначе «Ещё» предлагало бы страницы, куда человеку
    /// нельзя.</summary>
    private void CollapseRareTabs()
    {
        var any = false;
        foreach (var (button, _) in RareTabs())
        {
            if (button.Visibility != Visibility.Visible) continue;
            button.Visibility = Visibility.Collapsed;
            button.Tag = "Hidden";      // пометка «спрятана, но роли доступна» — читается в меню
            any = true;
        }
        TabBtnMore.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MoreTabs_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = TabBtnMore, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (button, label) in RareTabs())
        {
            // В меню попадает только то, что роли доступно: пометку поставил CollapseRareTabs.
            if (!Equals(button.Tag, "Hidden")) continue;
            var item = new MenuItem { Header = label };
            var captured = button;
            item.Click += (_, _) => Tab_Click(captured, new RoutedEventArgs());
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) return;
        menu.IsOpen = true;
    }

    /// <summary>Колесо мыши над полосой вкладок крутит саму полосу. В минимальном размере окна
    /// вкладки в строку не влезают, а горизонтальный скроллбар мышью с колесом не связан вовсе —
    /// без этого до крайних вкладок было не добраться (жалоба «не все вкладки видны и их не
    /// проскроллить»). Перехват на Preview: до того, как событие уйдёт наверх в MainScrollViewer и
    /// прокрутит страницу вместо полосы.</summary>
    private void TabBar_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (GroupedSettingsMenu && TabBar.Orientation == Orientation.Vertical) return;
        TabBarScroll.ScrollToHorizontalOffset(TabBarScroll.HorizontalOffset - e.Delta);
        e.Handled = true;
    }

    /// <summary>Открыть вкладку настроек по имени — ТОЛЬКО для самоснимка (UiSnapshotService).
    /// Снаружи вкладки переключаются нажатием, а обход снимает страницы без нажатий; без этой
    /// щёлочки «Настройки» всегда снимались бы на первой вкладке, и ни «Прошивки», ни «Модерация»
    /// глазами перед релизом не проверялись бы вовсе.</summary>
    public void ShowTabForSnapshot(string tab)
    {
        var button = tab switch
        {
            "firmware" => TabBtnFirmware,
            "moderation" => TabBtnModeration,
            "hierarchy" => TabBtnHierarchy,
            "loader" => TabBtnLoader,
            "design" => TabBtnDesign,
            "network" => TabBtnNetwork,
            // «Тикеты» в бете живут вкладкой настроек, а не пунктом меню (см. RolesConfig.BetaNavItems),
            // и в обход страниц поэтому не попадают вовсе. Именно на этой вкладке и пряталась вёрстка,
            // на которую пожаловался Илья: страница прокручивалась целиком, унося кнопки за край окна.
            "tickets" => TabBtnTickets,
            _ => TabBtnGeneral,
        };
        Tab_Click(button, new RoutedEventArgs());
    }

    private void GeneralSection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name } && FindName(name) is FrameworkElement target
            && target.IsVisible)
            target.BringIntoView();
    }

    private void GeneralDesign_Click(object sender, RoutedEventArgs e) => Tab_Click(TabBtnDesign, e);

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || !CanOpenSettingsTab(button)) return;
        ClearSettingsSearchHighlight();
        SettingsSearchResultsPanel.Visibility = Visibility.Collapsed;
        if (sender != TabBtnIt) CancelItChecks();

        foreach (var btn in AllTabButtons())
            btn.Tag = null;
        ((Button)sender).Tag = "Active";

        foreach (var item in _settingsMenuItems)
            if (item.Panel is not null) item.Panel.Visibility = Visibility.Collapsed;

        if (sender == TabBtnCleanup) { CleanupTab.Visibility = Visibility.Visible; OpenCleanupTab(); }
        else if (sender == TabBtnLoader) { LoaderTab.Visibility = Visibility.Visible; LoadLoaderTab(); }
        else if (sender == TabBtnConnection) { ConnectionTab.Visibility = Visibility.Visible; LoadConnectionTab(); }
        else if (sender == TabBtnPrinting) { PrintingTab.Visibility = Visibility.Visible; LoadPrintingTab(); }
        else if (sender == TabBtnGeneral) GeneralTab.Visibility = Visibility.Visible;
        else if (sender == TabBtnDesign)
        {
            DesignExperimentsContent.Content ??= new DesignExperimentsView(_services.Cfg);
            DesignTab.Visibility = Visibility.Visible;
        }
        // Исполнения теперь живут ВНУТРИ «Иерархии» (бета 2.0), поэтому и перерисовываются вместе
        // с ней: отдельной вкладки, по заходу на которую это делалось, больше нет.
        else if (sender == TabBtnHierarchy) { HierarchyTab.Visibility = Visibility.Visible; RenderExecutions(); RenderSubtypeExecutions(); }
        else if (sender == TabBtnFirmware) FirmwareTab.Visibility = Visibility.Visible;
        else if (sender == TabBtnModeration) { ModerationTab.Visibility = Visibility.Visible; LoadModerationTab(); }
        else if (sender == TabBtnReservations) { ReservationsTab.Visibility = Visibility.Visible; LoadReservationsTab(); }
        else if (sender == TabBtnTags) { TagsTab.Visibility = Visibility.Visible; LoadTagsTab(); }
        else if (sender == TabBtnTickets) { TicketsTab.Visibility = Visibility.Visible; ShowServicePage(TicketsTab, "tickets"); }
        else if (sender == TabBtnNetwork) { NetworkTab.Visibility = Visibility.Visible; ShowServicePage(NetworkTab, "network"); }
        else if (sender == TabBtnHosting) { HostingTab.Visibility = Visibility.Visible; ShowServicePage(HostingTab, "hosting"); }
        else if (sender == TabBtnEmail) { EmailTab.Visibility = Visibility.Visible; LoadEmailTab(); }
        else if (sender == TabBtnQuickApps) QuickAppsTab.Visibility = Visibility.Visible;
        else if (sender == TabBtnConnections) { ConnectionsTab.Visibility = Visibility.Visible; LoadConnectionsTab(); }
        else if (sender == TabBtnSessions) { SessionsTab.Visibility = Visibility.Visible; LoadSessionsTab(); }
        else if (sender == TabBtnRemoteAccess) { RemoteAccessTab.Visibility = Visibility.Visible; RefreshRemoteAccessState(); }
        else if (sender == TabBtnIt) { ItTab.Visibility = Visibility.Visible; LoadItTab(); }
        else if (sender == TabBtnUsers) { UsersTab.Visibility = Visibility.Visible; LoadUsersTab(); }
        if (GroupedSettingsMenu) ((Button)sender).BringIntoView();
    }

    /// <summary>«Чистка диска» строится при первом открытии вкладки, а не вместе с Настройками:
    /// заходят туда раз в месяц, а страница тянет за собой таблицу находок и обход диска. При КАЖДОМ
    /// открытии список находок сбрасывается — ровно то, что раньше делал возврат на страницу
    /// (см. DiskCleanupView.RefreshIfActive): пока человек был на другой вкладке, коллега мог залить
    /// прошивку в ту же папку, и «применить отмеченное» по устаревшему списку удаляло бы уже не то,
    /// что человек видел глазами.</summary>
    private void OpenCleanupTab()
    {
        if (CleanupTab.Content is not DiskCleanupView view)
        {
            view = new DiskCleanupView(_services, _host);
            CleanupTab.Content = view;
        }
        view.RefreshIfActive();
    }

    /// <summary>Naladchik/programmer now have access to Настройки at all (previously administrator-
    /// only), but with a narrowed set of tabs and, within "Общие", a narrowed set of fields — see the
    /// XAML comment next to AdminRoleAndPasswordsSection (role switch/passwords/full AD config) for
    /// exactly what's admin-only and why. Sessions and remote access require superadmin; other
    /// administrative permissions are shared by both admin roles. Called once from Loaded (this
    /// view is created fresh the first time its role can already see it) AND from
    /// MainWindowViewModel.ApplyRole every time the role changes while this page instance is already
    /// alive in the page cache — switching e.g. administrator -> naladchik mid-session must hide
    /// Иерархия/Прошивки/Пользователи immediately, not just on the next fresh navigation.</summary>
    public void ApplyRoleVisibility()
    {
        // Личные настройки оформления доступны всем ролям в обеих сборках.
        TabBtnDesign.Visibility = Visibility.Visible;
        var role = _services.Cfg.CurrentRole();
        var isAdmin = Core.Services.AppSessions.IsAdmin(role);

        var itAllowed = RolesConfig.CanAccessIt(role);
        TabBtnIt.Visibility = itAllowed ? Visibility.Visible : Visibility.Collapsed;
        if (!itAllowed)
        {
            CancelItChecks();
            ItTab.Visibility = Visibility.Collapsed;
            ItBridgeAddress.Clear();
            ItBridgeUser.Clear();
            ItBridgePassword.Clear();
            ItBridgeStatus.Text = "";
            ItDiagnostics.Text = "";
        }

        AdminRoleAndPasswordsSection.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        GeneralAccessButton.Visibility = AdminRoleAndPasswordsSection.Visibility;
        var superAdminVisibility = Core.Services.AppSessions.IsSuperAdmin(role) ? Visibility.Visible : Visibility.Collapsed;
        SuperAdminPwdLabel.Visibility = superAdminVisibility;
        SuperAdminPwdInput.Visibility = superAdminVisibility;
        if (superAdminVisibility != Visibility.Visible) SuperAdminPwdInput.Clear();
        UpdateSuperAdminPasswordWarning();
        ApplyAuthenticationPolicyAccess();
        // Общая папка обновлений пишется в общий конфиг и уезжает на все машины — задавать её может
        // только администратор. Локальное поле выше остаётся доступно всем: это настройка своей машины.
        SharedUpdatePathSection.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        // Единая зона ПЛК+HMI — бета-функция, программист/администратор осознанно включают её себе;
        // наладчику не показываем, чтобы не столкнулся с экспериментальным поведением, не понимая, что это опция.
        UnifiedZoneSection.Visibility = isAdmin || role == "programmer" ? Visibility.Visible : Visibility.Collapsed;

        TabBtnHierarchy.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        TabBtnFirmware.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        // Список подключений — инструмент администратора: наладчику там нечего решать.
        TabBtnConnections.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        // «Сеансы» — ВСЕМ, в отличие от соседних «Подключений». Это прямая просьба: «обычный
        // пользователь только свои сессии залогиненые видит». Урезается не вкладка, а содержимое
        // (AppSessions.Visible) и кнопка завершения ниже: решать, что показать, по роли внутри
        // надёжнее, чем прятать вход, — спрятанный вход пришлось бы повторять в каждом новом месте,
        // откуда на страницу можно попасть.
        TabBtnSessions.Visibility = Visibility.Visible;
        SessionKeepDaysSection.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        var remoteAccessAllowed = Core.Services.AppSessions.IsSuperAdmin(_services.Cfg.CurrentRole());
        TabBtnRemoteAccess.Visibility = remoteAccessAllowed ? Visibility.Visible : Visibility.Collapsed;
        if (!remoteAccessAllowed)
        {
            RemoteAccessTab.Visibility = Visibility.Collapsed;
            RemoteAccessPasswordBox.Clear();
            RemoteAccessStatusText.Text = "";
            ConnectRemoteBtn.IsEnabled = false;
        }
        EndSessionBtn.Visibility = Core.Services.AppSessions.IsSuperAdmin(role) ? Visibility.Visible : Visibility.Collapsed;
        EndSessionImmediatelyBtn.Visibility = EndSessionBtn.Visibility;
        TabBtnUsers.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        // «Чистка диска» переименовывает, переносит и безвозвратно удаляет файлы на общем диске, то
        // есть чужую работу. Была единственной администраторской СТРАНИЦЕЙ (RolesConfig.RoleAccess) —
        // став вкладкой, осталась администраторской ровно так же.
        TabBtnCleanup.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        TabBtnModeration.Visibility = isAdmin || role == "naladchik" ? Visibility.Visible : Visibility.Collapsed;
        // «Тикеты» и «Хранилище» — ВКЛАДКИ НАСТРОЕК, а не пункты бокового меню: это сервисное, а
        // не работа (Илья 16.10.2026, см. RolesConfig). Роли те же, что и были у самих страниц
        // (RolesConfig.RoleAccess): место поменялось, права нет.
        TabBtnTickets.Visibility = Visibility.Visible;
        TabBtnHosting.Visibility = isAdmin || role == "programmer" ? Visibility.Visible : Visibility.Collapsed;

        // ТЕГИ — кнопкой в «Прошивках», а не отдельной пилюлей сверху («пелюль сверху стало уже
        // слишком много»). Панель при этом одна и та же, просто показывается окном, поэтому
        // собственная вкладка «Теги» не нужна вовсе.
        var tagsAllowed = isAdmin || role == "naladchik";
        TabBtnTags.Visibility = Visibility.Collapsed;
        OpenTagsBtn.Visibility = tagsAllowed ? Visibility.Visible : Visibility.Collapsed;
        // Потерянные инструкции. Право то же, что и у самой вкладки «Прошивки» (она
        // администраторская): привязка пишет на общий диск и в общий бакет.
        OpenOrphanInstructionsBtn.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        // «Исполнения» ведёт тот, кто собирает прошивки: администратор и программист.
        TabBtnReservations.Visibility = isAdmin || role == "programmer" ? Visibility.Visible : Visibility.Collapsed;
        // «Почта» — только администратору: здесь реквизиты почтового ящика конторы и список
        // адресатов, общий на всех. Настройка одного человека здесь меняет почту всем остальным.
        // ВКЛАДКА ДОСТУПНА ВСЕМ. Жалоба: «наладчик который заведен не может настроить себе рассылку
        // и опять весь спам получает». Настройки сервера и общий список адресов внутри остаются
        // администраторскими — они касаются всей конторы; своя рассылка и категории уведомлений
        // нужны каждому.
        TabBtnEmail.Visibility = Visibility.Visible;
        EmailServerCard.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        EmailRulesCard.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        // TabBtnGeneral/TabBtnQuickApps: no role restriction — everyone who can reach Настройки at all sees them.

        // «Лоадер» видят наладчик и программист (они и заливают), администратор — как и всё
        // остальное. «Подключение» — только администратор: способ входа и адрес сервера общие для
        // машины, а не личная настройка того, кто сейчас за ней сидит.
        TabBtnLoader.Visibility = Visibility.Visible;
        TabBtnConnection.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;

        // «Печать» видят все — этикетку и наклейки печатает наладчик. Но внутри вкладки общие
        // настройки (адрес диска инструкций, тексты этикетки, папка наклеек) уезжают по сети на все
        // машины, поэтому редактировать их может только администратор. Принтер, размер наклейки и
        // сами кнопки печати остаются всем: это железо конкретного компьютера, по сети оно не
        // разъезжается (ConfigSyncService.SkipSettingsKeys).
        TabBtnPrinting.Visibility = Visibility.Visible;
        PrintingSharedSection.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        StickersFolderSection.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        // Папка шаблонов паспортов и метка подстановки — та же общая политика предприятия, что и
        // папка наклеек рядом: правит администратор, печатают все.
        PassportTemplatesSection.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;

        ApplySettingsMenuRoleVisibility();
        EnsureSettingsTabVisible();
        ClearSettingsSearchHighlight();

        // Кнопки статуса на вкладке «Прошивки» (Сделать текущей/Откатить/Вернуть в активные) видимы
        // только администратору — их видимость выставляется в UpdateRollbackAccess, но раньше она
        // вызывалась лишь из LoadFirmwareTab (один раз при создании SettingsView). Экземпляр
        // кэшируется (MainWindowViewModel), а при смене роли вызывается только этот метод — без этого
        // вызова наладчик, открывший Настройки и затем ставший администратором, видел вкладку
        // «Прошивки» вообще без этих трёх кнопок, пока не нажмёт «Обновить».
        UpdateRollbackAccess();
        UpdateUserRoleChoices();
        if (SessionsTab.Visibility == Visibility.Visible) LoadSessionsTab();

        // Боковой список пересобирается ПОСЛЕ правки видимости: заголовки групп считаются по тому,
        // что роли видно, а роль меняют и на лету (MainWindowViewModel зовёт этот метод у уже
        // созданного экрана). Без этого у вчерашнего наладчика, ставшего администратором, новые
        // разделы были бы видны, а заголовка над ними — нет.
        BuildSidebar();
        RefreshSettingsSearchIfOpen();
    }

    // ── Nested-scroll bubbling ───────────────────────────────────────────────
    // Only the "free-flowing fields" tabs (Общие/Иерархия/Модерация/Теги) still live inside
    // MainScrollViewer — see the big comment above it in the XAML. Their grids/lists have their own
    // internal ScrollViewer, and WPF's default behavior marks a mouse-wheel event as handled the
    // moment the inner ScrollViewer touches it — even once it's already at the top/bottom — so the
    // wheel never reaches MainScrollViewer and scrolling the page while hovering a table gets stuck.
    // This forwards the wheel to MainScrollViewer once the inner one has nowhere left to scroll.
    // The other 4 tabs (Прошивки/Резервация/Быстрый доступ/Пользователи) aren't wired to this at
    // all anymore — their DataGrid is the only scrollable thing on the tab, so the default WPF
    // behavior (mouse wheel scrolls the grid, full stop) is exactly right there.

    private void ScrollableChild_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not DependencyObject d) return;
        var inner = FindVisualChild<ScrollViewer>(d);
        bool atLimit = inner is null || inner.ScrollableHeight <= 0
            || (e.Delta > 0 && inner.VerticalOffset <= 0)
            || (e.Delta < 0 && inner.VerticalOffset >= inner.ScrollableHeight);
        if (!atLimit) return;

        e.Handled = true;
        MainScrollViewer.ScrollToVerticalOffset(MainScrollViewer.VerticalOffset - e.Delta);
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            var descendant = FindVisualChild<T>(child);
            if (descendant is not null) return descendant;
        }
        return null;
    }

    // ── Резервация номеров ───────────────────────────────────────────────────

    private void LoadReservationsTab()
    {
        ReservationsGrid.ItemsSource = _services.Db.GetAllOpenReservations().Select(r => new ReservationRow { Record = r }).ToList();
        ReservationTtlInput.Text = _services.Cfg.ReservationTtlHours().ToString();
    }

    private void RefreshReservations_Click(object sender, RoutedEventArgs e) => LoadReservationsTab();

    private void ReservationTtl_LostFocus(object sender, RoutedEventArgs e) => SaveReservationTtl();

    private void ReservationTtl_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SaveReservationTtl();
    }

    /// <summary>Автосохранение вместо кнопки «Сохранить» (см. SettingsAutoSave): мусорный ввод не
    /// открывает модальное окно — поле возвращается к сохранённому значению, причина уходит в нижнюю
    /// строку состояния.</summary>
    private void SaveReservationTtl()
    {
        var edit = SettingsAutoSave.ParseNumber(ReservationTtlInput.Text, _services.Cfg.ReservationTtlHours(), min: 0,
            "Срок резерва: нужно целое число часов (0 — без ограничения)");
        if (edit.Invalid)
        {
            ReservationTtlInput.Text = edit.Value.ToString();
            _host.ShowStatus(edit.Message, category: NotificationCategory.FirmwareReservations);
            return;
        }
        if (!edit.Save) return;

        _services.Cfg.SetReservationTtlHours(edit.Value);
        _host.ShowStatus(edit.Value == 0 ? "Резервация номеров больше не истекает по умолчанию" : $"Срок резерва по умолчанию: {edit.Value} ч", category: NotificationCategory.FirmwareReservations);
    }

    private void CancelReservation_Click(object sender, RoutedEventArgs e)
    {
        if (ReservationsGrid.SelectedItem is not ReservationRow row)
        {
            AppMessageBox.Show("Выберите резерв в таблице.", "Резервация номеров", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var reply = AppMessageBox.Show(
            $"Отменить резерв номера {row.Record.VersionRaw}?\n\nНомер не будет использован повторно — следующая загрузка получит следующий свободный номер.",
            "Отменить резерв", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        _services.Db.CancelReservation(row.Record.Id!.Value);
        _host.ShowStatus($"Резерв отменён: {row.Record.VersionRaw}", category: NotificationCategory.FirmwareReservations);
        LoadReservationsTab();
    }

    // ── Теги ──────────────────────────────────────────────────────────────────
    // Баблы вместо таблицы (как TagBubbleEditor, но с другой семантикой: тут это глобальный
    // список тегов — двойной клик переименовывает тег ВЕЗДЕ, "×" удаляет его из системы совсем,
    // а не просто отвязывает от одной записи, как в TagBubbleEditor).

    private string? _renamingTag;
    private bool _addingTag;

    /// <summary>Теги отдельным окном (бета 2.0). Панель НЕ копируется: настоящая уезжает в окно и
    /// возвращается на место при закрытии — см. DetachedPanelWindow. Поэтому переименование двойным
    /// щелчком, фильтр и слова-исключения работают там ровно так же, без единой правки.</summary>
    /// <summary>«Потерянные инструкции…» — отдельное окно, а не вкладка: обход диска запускается в
    /// нём по кнопке, а находок обычно нет вовсе, и держать под пустой список постоянную вкладку
    /// незачем (см. <see cref="OrphanInstructionsDialog"/>).</summary>
    private void OpenOrphanInstructions_Click(object sender, RoutedEventArgs e) =>
        new OrphanInstructionsDialog(_services, _host) { Owner = Window.GetWindow(this) }.ShowDialog();

    private void OpenTags_Click(object sender, RoutedEventArgs e)
    {
        LoadTagsTab();
        if (TagsTab.Parent is not Panel origin) return;
        DetachedPanelWindow.Show(Window.GetWindow(this), "Теги", origin, TagsTab);
    }

    /// <summary>Страница-вкладка настроек: тикеты и хранилище. Создаётся при первом заходе и дальше
    /// живёт, пока открыты настройки.
    ///
    /// Почему они здесь. «Тикеты это сервисное это убрать надо в настройки», «хранилище не должно
    /// быть у программиста» — в боковом меню остаётся только работа, а сервисное собрано в одном
    /// месте. Страницы при этом те же самые, со всеми своими правами и обновлением: ничего не
    /// переписано, изменилось лишь место.</summary>
    private void ShowServicePage(ContentControl host, string pageId)
    {
        if (host.Content is null)
        {
            host.Content = pageId switch
            {
                "tickets" => new TicketsView(_services, _host),
                "network" => new NetworkSyncView(_services, _host),
                // HostingView просит именно модель главного окна, а не интерфейс хоста: ей нужны
                // команды перехода. В настройках хост — он же и есть, просто типизирован шире.
                "hosting" => _host as ViewModels.MainWindowViewModel is { } vm ? new HostingView(_services, vm) : null,
                _ => null,
            };
            return;
        }

        // Страница уже построена — просто просим её перечитать данные, как это делает переход по
        // меню: тикеты приезжают синхронизацией, и показывать вчерашний список нельзя.
        switch (host.Content)
        {
            case TicketsView tickets: tickets.RefreshIfActive(); break;
            case NetworkSyncView network: network.ReloadForNavigation(); break;
            case HostingView hosting: hosting.RefreshIfActive(); break;
        }
    }

    private void LoadTagsTab()
    {
        _renamingTag = null;
        _addingTag = false;
        RenderTagsTab();
    }

    /// <summary>Клиентский фильтр по подстроке (см. TagsFilterInput) — тегов обычно немного, поэтому
    /// отдельного индекса/запроса к БД не требуется, достаточно отфильтровать уже загруженный список
    /// перед отрисовкой баблов. Кнопка добавления тега показывается всегда, даже если фильтр ничего
    /// не нашёл — иначе непонятно, как добавить тег, когда список пуст из-за фильтра.</summary>
    /// <summary>Список слов-исключений (см. Database.SearchWords.cs). Рисуется теми же «пузырьками»,
    /// что и теги рядом: это такой же справочник коротких слов, и вести себя он должен так же.</summary>
    private void RenderOnDemandWords()
    {
        OnDemandWordsPanel.Children.Clear();
        var words = _services.Db.GetOnDemandWords();
        OnDemandWordsEmptyText.Visibility = words.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var word in words)
        {
            var captured = word;
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 6, 6) };
            panel.Children.Add(new TextBlock { Text = captured, VerticalAlignment = VerticalAlignment.Center });

            var remove = new Button
            {
                Content = "×",
                Style = (Style)FindResource("SecondaryButton"),
                Margin = new Thickness(6, 0, 0, 0),
                Padding = new Thickness(6, 0, 6, 0),
                ToolTip = "Убрать слово. Прошивки не трогаются — они снова начнут находиться как раньше.",
            };
            remove.Click += (_, _) =>
            {
                _services.Db.DeleteOnDemandWord(captured);
                RenderOnDemandWords();
            };
            panel.Children.Add(remove);

            var bubble = new Border
            {
                Style = (Style)FindResource("CardBorder"),
                Padding = new Thickness(10, 4, 6, 4),
                Margin = new Thickness(0, 0, 6, 6),
                Child = panel,
            };
            OnDemandWordsPanel.Children.Add(bubble);
        }
    }

    /// <summary>СПРАВОЧНИК ИСПОЛНЕНИЙ — таблицей, внутри «Иерархии».
    ///
    /// Переехал сюда из отдельной вкладки настроек (бета 2.0): это часть справочника оборудования,
    /// ровно как контроллеры и производители. Просьба Ильи: «исполнения вкладку перенеси в иерархия»
    /// и «отображение таблицей уже удобней будет» — у исполнения появились состояние и дата, а
    /// пузырьки их показать не могут.</summary>
    private void RenderExecutions()
    {
        if (ExecutionsGrid is null) return;
        ExecutionsGrid.ItemsSource = _services.Db.GetExecutionRows()
            .Select(r => new ExecutionRowView(r.Name, r.Active, r.CreatedAt))
            .ToList();
    }

    /// <summary>Строка таблицы исполнений. Отдельный тип, а не запись из БД напрямую: таблица
    /// показывает «Да/Нет» и прочерк вместо пустой даты, и превращать одно в другое должен тот, кто
    /// рисует, а не тот, кто хранит.</summary>
    private sealed record ExecutionRowView(string Name, bool Active, string CreatedAt)
    {
        public string ActiveText => Active ? "Да" : "Нет";

        /// <summary>Прочерк, а не сегодняшнее число: исполнения, заведённые до того, как дату начали
        /// записывать, честно показывают, что даты у них нет.</summary>
        public string CreatedText => string.IsNullOrEmpty(CreatedAt) ? "—" : CreatedAt;
    }

    private ExecutionRowView? SelectedExecution => ExecutionsGrid?.SelectedItem as ExecutionRowView;

    private void AddExecution_Click(object sender, RoutedEventArgs e) => CommitExecution();

    private void ExecutionInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        CommitExecution();
    }

    private void CommitExecution()
    {
        var name = AntarusPoFinder.Core.Domain.FwExecution.Normalize(ExecutionInput.Text);
        if (name.Length == 0) return;
        _services.Db.AddExecutionToCatalog(name);
        ExecutionInput.Clear();
        RenderExecutions();
    }

    private void ExecutionsGrid_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        RenameExecution_Click(sender, e);

    /// <summary>Переименование идёт через Database.RenameExecution, а не «удалить и завести заново»:
    /// оно обязано перенести пометку и у самих прошивок. Исполнения сравниваются точно, строка в
    /// строку (см. FwExecution), и без переноса линейка разорвалась бы надвое — версии со старым
    /// написанием перестали бы заменять новые и повисли бы в модерации все разом.</summary>
    private void RenameExecution_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedExecution is not { } row) return;

        var next = TextPromptDialog.Prompt(Window.GetWindow(this), "Переименовать исполнение",
            "Новое название:", row.Name);
        if (string.IsNullOrWhiteSpace(next) || next.Trim() == row.Name) return;

        if (!_services.Db.RenameExecution(row.Name, next))
        {
            AppMessageBox.Show(
                "Такое исполнение уже есть. Склеивать два исполнения переименованием нельзя — "
                + "прошивки разных линеек перемешались бы молча.",
                "Исполнения", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        RenderExecutions();
        _host.ShowStatus($"Исполнение переименовано: {row.Name} → {next.Trim()}",
            category: NotificationCategory.HierarchyChanged);
    }

    /// <summary>Выключить — не то же самое, что удалить: пометка у загруженных прошивок остаётся,
    /// исполнение просто перестаёт предлагаться при новой загрузке. Линейку закрыли, история по ней
    /// читается.</summary>
    private void ToggleExecution_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedExecution is not { } row) return;
        _services.Db.SetExecutionActive(row.Name, !row.Active);
        RenderExecutions();
        _host.ShowStatus(row.Active
            ? $"Исполнение «{row.Name}» выключено — при загрузке больше не предлагается"
            : $"Исполнение «{row.Name}» включено",
            category: NotificationCategory.HierarchyChanged);
    }

    private void DeleteExecution_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedExecution is not { } row) return;
        if (AppMessageBox.Show(
                $"Убрать исполнение «{row.Name}» из справочника?" + Environment.NewLine + Environment.NewLine
                + "У уже загруженных прошивок пометка сохранится — перестанет только предлагаться "
                + "при новой загрузке.",
                "Исполнения", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            != MessageBoxResult.Yes) return;

        _services.Db.DeleteExecutionFromCatalog(row.Name);
        RenderExecutions();
    }

    // ── Исполнения ШКАФА (новая модель: исполнение — папка внутри версии) ────────────────────────

    /// <summary>Строка таблицы исполнений шкафа. Состояния «включено» здесь нет намеренно: у этого
    /// списка только два осмысленных положения — шкаф так выпускают или не выпускают, и второе
    /// называется «убрать». Третье состояние («заведено, но пока не предлагаем») означало бы, что
    /// наладчик своего исполнения не видит, а видеть он его обязан: иначе уйдёт в прошлую версию за
    /// устаревшей прошивкой.</summary>
    private sealed record SubtypeExecutionRowView(string Name, string CreatedAt)
    {
        public string CreatedText => string.IsNullOrEmpty(CreatedAt) ? "—" : CreatedAt;
    }

    private sealed record SubtypeChoice(int Id, string Title)
    {
        public override string ToString() => Title;
    }

    private SubtypeExecutionRowView? SelectedSubtypeExecution =>
        SubtypeExecutionsGrid?.SelectedItem as SubtypeExecutionRowView;

    private int? SelectedExecutionSubtypeId =>
        (SubtypeExecutionSubtype?.SelectedItem as SubtypeChoice)?.Id;

    /// <summary>Список шкафов и их исполнений. Блок целиком — только в бете: новая модель обкатывается
    /// там, а рабочая версия про неё пока не знает.</summary>
    private void RenderSubtypeExecutions()
    {
        if (SubtypeExecutionsBlock is null) return;
        SubtypeExecutionsBlock.Visibility = AntarusPoFinder.Core.Domain.AppIdentity.IsBeta
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (!AntarusPoFinder.Core.Domain.AppIdentity.IsBeta) return;

        var groups = _services.Db.GetAllEquipmentGroups().ToDictionary(g => g.Id!.Value, g => g.Name);
        var choices = _services.Db.GetAllEquipmentSubtypes()
            .Select(s => new SubtypeChoice(s.Id!.Value,
                $"{(groups.TryGetValue(s.GroupId, out var g) ? g : "")} / {s.Name}".Trim()))
            .ToList();

        var keep = SelectedExecutionSubtypeId;
        SubtypeExecutionSubtype.ItemsSource = choices;
        SubtypeExecutionSubtype.SelectedItem = choices.FirstOrDefault(c => c.Id == keep) ?? choices.FirstOrDefault();
        RenderSubtypeExecutionRows();
    }

    private void RenderSubtypeExecutionRows()
    {
        if (SubtypeExecutionsGrid is null) return;
        SubtypeExecutionsGrid.ItemsSource = SelectedExecutionSubtypeId is { } id
            ? _services.Db.GetSubtypeExecutionRows(id)
                .Select(r => new SubtypeExecutionRowView(r.Name, r.CreatedAt))
                .ToList()
            : new List<SubtypeExecutionRowView>();
    }

    private void SubtypeExecutionSubtype_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        RenderSubtypeExecutionRows();
    }

    private void SubtypeExecutionInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        CommitSubtypeExecution();
    }

    private void AddSubtypeExecution_Click(object sender, RoutedEventArgs e) => CommitSubtypeExecution();

    private void CommitSubtypeExecution()
    {
        if (SelectedExecutionSubtypeId is not { } id) return;
        var name = AntarusPoFinder.Core.Domain.FwExecution.Normalize(SubtypeExecutionInput.Text);
        if (name.Length == 0) return;
        _services.Db.AddSubtypeExecution(id, name);
        SubtypeExecutionInput.Clear();
        RenderSubtypeExecutionRows();
    }

    private void SubtypeExecutionsGrid_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        RenameSubtypeExecution_Click(sender, e);

    private void RenameSubtypeExecution_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedExecutionSubtypeId is not { } id) return;
        if (SelectedSubtypeExecution is not { } row) return;
        var next = TextPromptDialog.Prompt(Window.GetWindow(this), "Переименовать исполнение",
            "Новое название исполнения:", row.Name);
        if (next is null) return;
        if (!_services.Db.RenameSubtypeExecution(id, row.Name, next))
        {
            AppMessageBox.Show(
                "Такое исполнение у этого шкафа уже есть — склеивать два исполнения переименованием нельзя.",
                "Исполнения шкафа", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        AppMessageBox.Show(
            "Папки на диске не переименованы: они принадлежат уже выпущенным версиям. У прежних версий "
            + "это исполнение теперь считается несобранным, и карточка честно скажет, что конфигурации нет.",
            "Исполнения шкафа", MessageBoxButton.OK, MessageBoxImage.Information);
        RenderSubtypeExecutionRows();
    }

    private void DeleteSubtypeExecution_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedExecutionSubtypeId is not { } id) return;
        if (SelectedSubtypeExecution is not { } row) return;
        if (AppMessageBox.Show(
                $"Убрать исполнение «{row.Name}» у этого шкафа?" + Environment.NewLine + Environment.NewLine
                + "Оно перестанет предлагаться в карточке и при загрузке. Файлы уже выпущенных версий "
                + "не трогаются — история по ним читается.",
                "Исполнения шкафа", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            != MessageBoxResult.Yes) return;

        _services.Db.DeleteSubtypeExecution(id, row.Name);
        RenderSubtypeExecutionRows();
    }

    /// <summary>⚠️ ВРЕМЕННО. Осмотр прежней модели исполнений — только показывает, ничего не меняет
    /// (см. LegacyExecutionScan). Ходит на диск: у каждой версии спрашивает, перестроена ли она, —
    /// поэтому на сетевой шаре это заметная пауза, и зовётся оно по явному нажатию, а не само.</summary>
    private void ScanLegacyExecutions_Click(object sender, RoutedEventArgs e)
    {
        var result = LegacyExecutionScan.Scan(
            _services.Db.GetAllFwVersionsWithNames(includeArchived: true),
            VersionLayout.IsNewLayout);
        LegacyExecutionScanDialog.Show(Window.GetWindow(this), result);
    }

    private void AddOnDemandWord_Click(object sender, RoutedEventArgs e) => CommitOnDemandWord();

    private void OnDemandWordInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        CommitOnDemandWord();
    }

    private void CommitOnDemandWord()
    {
        var word = AntarusPoFinder.Core.Domain.FwOnDemandTerms.Normalize(OnDemandWordInput.Text);
        if (word.Length == 0) return;
        _services.Db.AddOnDemandWord(word);
        OnDemandWordInput.Clear();
        RenderOnDemandWords();
    }

    private void RenderTagsTab()
    {
        RenderOnDemandWords();
        TagsBubblesPanel.Children.Clear();
        var filter = TagsFilterInput.Text.Trim();
        var tags = filter.Length == 0
            ? _services.Db.GetAllTags()
            : _services.Db.GetAllTags().Where(t => t.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var tag in tags)
            TagsBubblesPanel.Children.Add(tag == _renamingTag ? MakeTagRenameBubble(tag) : MakeTagBubble(tag));
        TagsBubblesPanel.Children.Add(_addingTag ? MakeTagAddInputBubble() : MakeTagAddButtonBubble());
    }

    private void TagsFilter_Changed(object sender, TextChangedEventArgs e) => RenderTagsTab();

    private Border MakeTagBubble(string tag)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var text = new TextBlock { Text = tag, VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand };
        text.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 2) return;
            _renamingTag = tag;
            RenderTagsTab();
        };
        panel.Children.Add(text);

        var removeBtn = new Button { Content = "×", Style = (Style)FindResource("TagRemoveButton"), Margin = new Thickness(6, 0, 0, 0) };
        removeBtn.Click += (_, _) =>
        {
            var reply = AppMessageBox.Show($"Удалить тег «{tag}»? Он будет снят со всех прошивок.", "Удалить тег",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (reply != MessageBoxResult.Yes) return;
            _services.Db.DeleteTag(tag);
            LoadTagsTab();
        };
        panel.Children.Add(removeBtn);

        return new Border { Style = (Style)FindResource("TagBubbleBorder"), Child = panel, Margin = new Thickness(0, 0, 6, 6) };
    }

    private Border MakeTagRenameBubble(string tag)
    {
        var input = new TextBox
        {
            Text = tag, Width = 100, Height = 24, VerticalContentAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0),
        };
        // Enter пересобирает панель, поле теряет фокус — и LostFocus заходил бы на переименование
        // второй раз. Один пузырь = одна фиксация.
        var committed = false;
        void CommitOnce()
        {
            if (committed) return;
            committed = true;
            CommitTagRename(tag, input.Text);
        }
        input.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { CommitOnce(); e.Handled = true; }
            else if (e.Key == Key.Escape) { committed = true; _renamingTag = null; RenderTagsTab(); e.Handled = true; }
        };
        input.LostFocus += (_, _) => CommitOnce();
        input.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return new Border { Style = (Style)FindResource("TagBubbleBorder"), Child = input, Margin = new Thickness(0, 0, 6, 6) };
    }

    private void CommitTagRename(string oldTag, string newTextRaw)
    {
        _renamingTag = null;
        var newText = newTextRaw.Trim();
        // Сравнение точное, а не без учёта регистра: «пи» → «ПИ» — осмысленная правка, и раньше
        // она молча отваливалась здесь, а интерфейс всё равно рапортовал об успехе.
        if (newText.Length == 0 || newText.Equals(oldTag, StringComparison.Ordinal)) { RenderTagsTab(); return; }

        var result = _services.Db.RenameTag(oldTag, newText);
        LoadTagsTab();
        var message = result.Outcome switch
        {
            Database.TagRenameOutcome.Renamed => $"Тег переименован: «{oldTag}» → «{result.Name}»",
            Database.TagRenameOutcome.Merged => $"Тег «{oldTag}» объединён с существующим «{result.Name}»",
            _ => null,
        };
        if (message is not null)
            _host.ShowStatus(message, category: NotificationCategory.FirmwareCatalogChanged);
    }

    private Border MakeTagAddButtonBubble()
    {
        var btn = new Button { Content = "+ тег", Style = (Style)FindResource("TagAddButton") };
        btn.Click += (_, _) => { _addingTag = true; RenderTagsTab(); };
        return new Border { Child = btn, Margin = new Thickness(0, 0, 6, 6) };
    }

    private Border MakeTagAddInputBubble()
    {
        var input = new TextBox
        {
            Width = 100, Height = 24, VerticalContentAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0),
        };
        input.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { CommitTagAdd(input.Text); e.Handled = true; }
            else if (e.Key == Key.Escape) { _addingTag = false; RenderTagsTab(); e.Handled = true; }
        };
        input.LostFocus += (_, _) => CommitTagAdd(input.Text);
        input.Loaded += (_, _) => input.Focus();
        return new Border { Style = (Style)FindResource("TagBubbleBorder"), Child = input, Margin = new Thickness(0, 0, 6, 6) };
    }

    private void CommitTagAdd(string rawText)
    {
        _addingTag = false;
        var name = rawText.Trim();
        if (name.Length == 0) { RenderTagsTab(); return; }
        _services.Db.AddTag(name);
        LoadTagsTab();
    }

    // ── Общие ─────────────────────────────────────────────────────────────────

    /// <summary>true, пока LoadGeneral раскладывает сохранённые значения по контролам. Все поля
    /// вкладки «Общие» теперь автосохраняются по изменению, и без этого флага само наполнение формы
    /// поднимало бы Checked/SelectionChanged и писало в конфиг то, что только что из него прочитало.
    /// Сами обработчики и так не сохраняют неизменившееся значение (SettingsAutoSave), флаг — второй
    /// рубеж и защита от лишней записи в общий конфиг.</summary>
    private bool _loadingGeneral;

    private void LoadGeneral()
    {
        _loadingGeneral = true;
        try { LoadGeneralCore(); LoadThemePicker(); }
        finally { _loadingGeneral = false; }
    }

    private void LoadGeneralCore()
    {
        // Пароли хранятся хешированными (см. ConfigService.SetAdminPassword/SetProgrammerPassword) —
        // хеш нельзя развернуть обратно в исходный пароль, поэтому поля не подставляют «текущий
        // пароль». Именно поэтому SavePassword ниже игнорирует пустое поле («не трогать»), а убрать
        // пароль программиста можно только явной кнопкой (см. ClearProgrammerPassword_Click).
        AdminPwdInput.Password = "";
        SuperAdminPwdInput.Password = "";
        UpdateSuperAdminPasswordWarning();
        ProgPwdInput.Password = "";

        // Поля AD (домен, группы, адрес веб-проверки, «требовать вход», срок) заполняются не здесь, а
        // в LoadConnectionTab — они переехали на вкладку «Подключение».

        KeepArchivesCheck.IsChecked = _services.Cfg.KeepArchives();
        InteractiveInstructionsCheck.IsChecked = _services.Cfg.InteractiveInstructions();

        var tray = _services.Cfg.CloseAction() == "tray";
        CloseActionCloseRadio.IsChecked = !tray;
        CloseActionTrayRadio.IsChecked = tray;

        AutostartCheck.IsChecked = AutostartService.IsEnabled();
        StartMinimizedCheck.IsChecked = _services.Cfg.AppStartMinimized();

        AppUpdatePathInput.Text = _services.Cfg.AppUpdatePath();
        AppUpdatePathSharedInput.Text = _services.Cfg.AppUpdatePathShared();
        AppAutoUpdateCheck.IsChecked = _services.Cfg.AppAutoUpdate();
        AppVersionText.Text = $"Текущая версия: {AppUpdateService.CurrentVersionText}";

        SearchAutoSyncCheck.IsChecked = _services.Cfg.SearchAutoSync();
        LoaderExePathInput.Text = _services.Cfg.LoaderExePath();
        UnifiedPlcHmiZoneCheck.IsChecked = _services.Cfg.UnifiedPlcHmiZoneEnabled();

        LayoutFallbackCheck.IsChecked = _services.Cfg.LayoutFallbackEnabled();
        LayoutFallbackThresholdInput.Text = _services.Cfg.LayoutFallbackThreshold().ToString();
        RefreshLayoutFallbackGrid();
        FwUsageThresholdInput.Text = _services.Cfg.FwUsageThreshold().ToString();
        RefreshUsageMultiplierUi();
        RefreshUsageStats();
        // ⚠️ InitThemeUi обязателен здесь. Он существовал, но не вызывался ниоткуда — и переключатель
        // темы всегда рисовался в положении «светлая», какой бы тема ни была. Со стороны это выглядит
        // так: «у меня тёмная тема, а ползунок в светлой; нажимаю — ползунок встаёт правильно, но
        // больше ничего не меняется». Ничего и не могло: нажатие ставило ту тему, которая и так уже
        // стояла.
        InitThemeUi();
        InitAccentUi();
    }

    // ── Поиск и лоадер ─────────────────────────────────────────────────────

    private void SearchAutoSync_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingGeneral) return;
        var on = SearchAutoSyncCheck.IsChecked == true;
        if (on == _services.Cfg.SearchAutoSync()) return;

        _services.Cfg.SetSearchAutoSync(on);
        _host.ShowStatus(on
            ? "Найденные прошивки будут подтягиваться в локальную копию автоматически"
            : "Автоподтягивание найденных прошивок выключено", category: NotificationCategory.SettingsChanged);
    }

    private void BrowseLoaderExe_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Segnetics Loader",
            Filter = "Программы (*.exe)|*.exe|Все файлы (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;

        LoaderExePathInput.Text = dlg.FileName;
        SaveLoaderExePath();
    }

    private void LoaderExePathInput_LostFocus(object sender, RoutedEventArgs e) => SaveLoaderExePath();

    private void LoaderExePathInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SaveLoaderExePath();
    }

    /// <summary>Сообщение в статус-строку выводится всегда, а не только после «Обзор…»: сохранение
    /// происходит лишь когда путь реально изменился (SettingsAutoSave.PathChanged), так что молчание
    /// при обычном проходе фокусом по форме обеспечивается само собой.</summary>
    private void SaveLoaderExePath()
    {
        var path = LoaderExePathInput.Text.Trim();
        if (!SettingsAutoSave.PathChanged(path, _services.Cfg.LoaderExePath())) return;

        _services.Cfg.SetLoaderExePath(path);
        _host.ShowStatus(path.Length == 0 ? "Будет использован встроенный Segnetics Loader" : "Путь к лоадеру сохранён", category: NotificationCategory.SettingsChanged);
        RefreshLoaderStatus();
    }

    // ── Вкладка «Лоадер» ──────────────────────────────────────────────────────
    // Всё, что раньше было размазано между «Общими» и окном загрузки: где Loader, чем подключаемся
    // к ПЛК и надо ли проверять связь заранее. Настройки машинные (свой шнурок, свой переходник),
    // в общий конфиг не уезжают — см. ConfigSyncService.SkipSettingsKeys.

    /// <summary>Пункт списка «Способ подключения»: показываем по-человечески, храним значением.</summary>
    private sealed record ModeOption(PlcConnectionMode Mode)
    {
        public override string ToString() => LoaderConnectionSettings.ModeCaption(Mode);
    }

    /// <summary>Заполняется один раз при первом открытии вкладки: список адаптеров ходит в систему,
    /// а SelectionChanged у ComboBox срабатывает и при программном заполнении — флаг не даёт
    /// заполнению сохранить «выбор», которого человек не делал (та же защита, что _fillingFilters
    /// в SearchView).</summary>
    private bool _loaderTabFilling;
    private bool _loaderTabLoaded;

    private void LoadLoaderTab()
    {
        _loaderTabFilling = true;
        try
        {
            LoaderExePathInput.Text = _services.Cfg.LoaderExePath();

            if (LoaderModeCombo.Items.Count == 0)
                foreach (var mode in new[] { PlcConnectionMode.Unspecified, PlcConnectionMode.Usb, PlcConnectionMode.Ethernet })
                    LoaderModeCombo.Items.Add(new ModeOption(mode));
            var current = LoaderConnectionSettings.ParseMode(_services.Cfg.LoaderConnectionMode());
            LoaderModeCombo.SelectedItem = LoaderModeCombo.Items.Cast<ModeOption>().First(o => o.Mode == current);

            LoaderIpInput.Text = _services.Cfg.LoaderPlcIp();

            // Список адаптеров перечитывается при каждом заходе: переходник USB-Ethernet наладчик
            // втыкает уже после запуска программы, и «его нет в списке» было бы враньём.
            var saved = _services.Cfg.LoaderNetworkAdapter();
            LoaderAdapterCombo.Items.Clear();
            LoaderAdapterCombo.Items.Add("Как в Loader");
            var adapters = PlcLinkCheck.AdapterDetails();
            foreach (var adapter in adapters) LoaderAdapterCombo.Items.Add(adapter);
            // Сохранённого адаптера может уже не быть в системе (переходник вынут) — показываем его
            // отдельной строкой, иначе выбор молча слетел бы на «Как в Loader».
            var selected = PlcNetworkAdapterInfo.Find(adapters, saved);
            if (saved.Length > 0 && selected is null)
            {
                selected = new(saved, "Сохранённый адаптер", "", false);
                LoaderAdapterCombo.Items.Add(selected);
            }
            LoaderAdapterCombo.SelectedItem = saved.Length == 0
                ? LoaderAdapterCombo.Items[0]
                : selected;

            LoaderCheckLinkCheck.IsChecked = _services.Cfg.LoaderCheckLink();
            LoaderLinkTimeoutInput.Text = _services.Cfg.LoaderLinkTimeoutMs().ToString();
            LoaderPrepareDefaultCheck.IsChecked = _services.Cfg.LoaderFormatAndUpdateDefault();
        }
        finally
        {
            _loaderTabFilling = false;
        }

        _loaderTabLoaded = true;
        RefreshLoaderStatus();
        RefreshLoaderConnectionHint();
        RefreshAdapterHint();
    }

    /// <summary>Строка под путём: найден ли Loader и что именно нашлось. Без неё «пустой путь =
    /// встроенная копия» проверяется только заливкой, то есть в поле и в самый неподходящий момент.</summary>
    private void RefreshLoaderStatus()
    {
        if (!_loaderTabLoaded) return;
        var backend = FirmwareLoaderFactory.Create(_services.Cfg.LoaderExePath());
        LoaderStatusText.Text = backend.IsAvailable
            ? $"Loader найден: {backend.Name}{(string.IsNullOrEmpty(backend.DisplayVersion) ? "" : $", версия {backend.DisplayVersion}")}"
            : $"Loader не найден: {backend.UnavailableReason}";
    }

    /// <summary>Строка под списком «Способ подключения»: что стоит у нас и что — у самого Loader.
    /// Состояние приходит готовым, когда его только что посчитали после переноса, и читается с
    /// диска при открытии вкладки.</summary>
    private void RefreshLoaderConnectionHint(LoaderConnectionState? state = null)
    {
        var current = state ?? LoaderConnectionSettings.StateFor(
            LoaderConnectionSettings.ParseMode(_services.Cfg.LoaderConnectionMode()));
        LoaderModeHint.Text = current.Summary;
        LoaderModeHint.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
            current.Agreement == LoaderConnectionAgreement.Agreed ? "TextMutedBrush" : "WarningBrush");
    }

    private void RefreshAdapterHint()
    {
        var adapter = _services.Cfg.LoaderNetworkAdapter();
        if (adapter.Length == 0)
        {
            LoaderAdapterHint.Text = "Адаптер выбирает сам Loader.";
            return;
        }
        var nic = PlcNetworkAdapterInfo.Find(PlcLinkCheck.AdapterDetails(), adapter);
        LoaderAdapterHint.Text = nic is null
            ? "Сохранённый адаптер сейчас не найден — подключите переходник или выберите другой."
            : !nic.IsUp ? $"{nic.Name}: нет связи — проверьте кабель и состояние адаптера."
            : nic.Address.Length > 0 ? $"Адрес этого адаптера сейчас: {nic.Address}"
            : "У этого адаптера сейчас нет IPv4-адреса — проверьте его сетевые настройки.";
    }

    private void LoaderMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loaderTabFilling || LoaderModeCombo.SelectedItem is not ModeOption option) return;
        _services.Cfg.SetLoaderConnectionMode(LoaderConnectionSettings.ModeToConfig(option.Mode));
        // Переносим выбор в настройки самого Loader СРАЗУ и показываем, что из этого вышло. Раньше
        // здесь писалось просто «Подключение к ПЛК: USB» — и это было обещание, а не факт: до
        // настоящего переноса дело доходило только при заливке, а если знакомого поля в чужом
        // settings.json не находилось, не доходило никогда (тикет от 19.11.2026).
        var state = LoaderDialog.ApplyConnectionChoice(_services.Cfg);
        _host.ShowStatus(state.Summary, category: NotificationCategory.SettingsChanged);
        RefreshLoaderConnectionHint(state);
    }

    private void LoaderAdapter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loaderTabFilling || LoaderAdapterCombo.SelectedItem is null) return;
        // Первая строка списка — «как в Loader», то есть пустое значение настройки.
        // ID переживает смену IP и имени интерфейса; старое имя разрешается при чтении списка.
        _services.Cfg.SetLoaderNetworkAdapter(LoaderAdapterCombo.SelectedIndex == 0 ? ""
            : LoaderAdapterCombo.SelectedItem is PlcNetworkAdapterInfo adapter ? adapter.Id
            : (string)LoaderAdapterCombo.SelectedItem);
        RefreshAdapterHint();
        var state = LoaderDialog.ApplyConnectionChoice(_services.Cfg);
        RefreshLoaderConnectionHint(state);
        _host.ShowStatus(state.Trouble ?? "Сетевой адаптер для ПЛК сохранён", category: NotificationCategory.SettingsChanged);
    }

    private void LoaderIp_LostFocus(object sender, RoutedEventArgs e) => SaveLoaderIp();

    private void LoaderIp_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SaveLoaderIp();
    }

    private void SaveLoaderIp()
    {
        var ip = LoaderIpInput.Text.Trim();
        if (ip == _services.Cfg.LoaderPlcIp()) return;
        _services.Cfg.SetLoaderPlcIp(ip);
        _host.ShowStatus(ip.Length == 0 ? "Адрес ПЛК очищен" : $"Адрес ПЛК сохранён: {ip}", category: NotificationCategory.SettingsChanged);
    }

    private void LoaderCheckLink_Click(object sender, RoutedEventArgs e)
    {
        if (_loaderTabFilling) return;
        _services.Cfg.SetLoaderCheckLink(LoaderCheckLinkCheck.IsChecked == true);
        _host.ShowStatus(LoaderCheckLinkCheck.IsChecked == true
            ? "Связь с ПЛК будет проверяться перед заливкой"
            : "Проверка связи перед заливкой выключена", category: NotificationCategory.SettingsChanged);
    }

    private void LoaderPrepareDefault_Click(object sender, RoutedEventArgs e)
    {
        if (_loaderTabFilling) return;
        _services.Cfg.SetLoaderFormatAndUpdateDefault(LoaderPrepareDefaultCheck.IsChecked == true);
        _host.ShowStatus("Значение по умолчанию для окна загрузки сохранено", category: NotificationCategory.SettingsChanged);
    }

    private void LoaderLinkTimeout_LostFocus(object sender, RoutedEventArgs e) => SaveLoaderLinkTimeout();

    private void LoaderLinkTimeout_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SaveLoaderLinkTimeout();
    }

    private void SaveLoaderLinkTimeout()
    {
        if (!int.TryParse(LoaderLinkTimeoutInput.Text.Trim(), out var ms) || ms <= 0)
        {
            // Возвращаем показанное значение к сохранённому, а не ругаемся окном: поле числовое,
            // и молча принять «абв» хуже, чем показать, что осталось прежним.
            LoaderLinkTimeoutInput.Text = _services.Cfg.LoaderLinkTimeoutMs().ToString();
            return;
        }
        if (ms == _services.Cfg.LoaderLinkTimeoutMs()) return;
        _services.Cfg.SetLoaderLinkTimeoutMs(ms);
        _host.ShowStatus($"Ожидание ответа ПЛК: {ms} мс", category: NotificationCategory.SettingsChanged);
    }

    private async void CheckPlcLink_Click(object sender, RoutedEventArgs e)
    {
        SaveLoaderIp();
        SaveLoaderLinkTimeout();
        var button = (Button)sender;
        button.IsEnabled = false;
        LoaderLinkResultText.Text = "Проверяем связь…";
        try
        {
            LoaderLinkResultText.Text = await PlcLinkDiagnostics.CheckAsync(_services.Cfg, _services.Operations);
        }
        catch (Exception ex)
        {
            LoaderLinkResultText.Text = $"Не удалось выполнить проверку связи: {ex.Message}. Повторите проверку.";
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    /// <summary>Как SearchAutoSync_Changed выше — сохраняется сразу по щелчку, без отдельной кнопки
    /// «Сохранить». UploadView перечитывает значение через ConfigService.UnifiedPlcHmiZoneEnabled()
    /// при каждом переходе на страницу «Загрузка прошивки» (см. UploadView.ReloadCombos), так что
    /// уже открытая где-то в фоне вкладка Загрузки подхватит новое значение не мгновенно, а при
    /// следующем возврате на неё — см. комментарий у самой галочки в XAML.</summary>
    private void UnifiedPlcHmiZone_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingGeneral) return;
        var on = UnifiedPlcHmiZoneCheck.IsChecked == true;
        if (on == _services.Cfg.UnifiedPlcHmiZoneEnabled()) return;

        _services.Cfg.SetUnifiedPlcHmiZoneEnabled(on);
        _host.ShowStatus(on
            ? "Единая зона ПЛК+HMI включена — применится при следующем открытии «Загрузки прошивки»"
            : "Вернулись к раздельным зонам ПЛК и HMI", category: NotificationCategory.SettingsChanged);
    }

    // ── Раскладка клавиатуры (обучение подсказки поиска) ────────────────────

    private class LayoutFallbackRow
    {
        public string QueryKey { get; init; } = "";
        public int YesCount { get; set; }
        public int NoCount { get; set; }
        public string DecisionLabel { get; init; } = "";
    }

    /// <summary>Правка «да»/«нет» прямо в таблице — задаёт накопленные ответы напрямую и пересчитывает
    /// решение по тем же числам, что и обычный ответ. WPF сначала пишет отредактированное значение в
    /// свойство строки, поэтому читаем из строки (после отложенного применения edit'а).</summary>
    private void LayoutFallbackGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit || e.Row.Item is not LayoutFallbackRow row) return;
        var edited = (e.EditingElement as System.Windows.Controls.TextBox)?.Text;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _services.Db.SetLayoutFallbackCounts(row.QueryKey, row.YesCount, row.NoCount,
                _services.Cfg.LayoutFallbackThreshold());
            RefreshLayoutFallbackGrid();
        }), System.Windows.Threading.DispatcherPriority.Background);
        _ = edited;
    }

    private void RefreshLayoutFallbackGrid()
    {
        LayoutFallbackGrid.ItemsSource = _services.Db.GetAllLayoutFallbackLearning()
            .Select(r => new LayoutFallbackRow
            {
                QueryKey = r.QueryKey,
                YesCount = r.YesCount,
                NoCount = r.NoCount,
                DecisionLabel = r.Decision switch
                {
                    LayoutFallbackDecision.Always => "Всегда подставлять",
                    LayoutFallbackDecision.Never => "Никогда не пробовать",
                    _ => "Спрашивать",
                },
            })
            .ToList();
    }

    private void LayoutFallback_Changed(object sender, RoutedEventArgs e) =>
        _services.Cfg.SetLayoutFallbackEnabled(LayoutFallbackCheck.IsChecked == true);

    private void LayoutFallbackThreshold_Changed(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(LayoutFallbackThresholdInput.Text.Trim(), out var v) && v > 0)
            _services.Cfg.SetLayoutFallbackThreshold(v);
        LayoutFallbackThresholdInput.Text = _services.Cfg.LayoutFallbackThreshold().ToString();
    }

    private void ResetLayoutFallbackSelected_Click(object sender, RoutedEventArgs e)
    {
        if (LayoutFallbackGrid.SelectedItem is not LayoutFallbackRow row) return;
        _services.Db.ResetLayoutFallbackLearning(row.QueryKey);
        RefreshLayoutFallbackGrid();
    }

    private void ResetLayoutFallbackAll_Click(object sender, RoutedEventArgs e)
    {
        var reply = AppMessageBox.Show("Сбросить всю накопленную статистику по раскладке клавиатуры?",
            "Сброс обучения", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        _services.Db.ResetAllLayoutFallbackLearning();
        RefreshLayoutFallbackGrid();
    }

    // ── Статистика выборов прошивки (Database.FwUsage.cs) ────────────────────

    private void UsageConfirm_Changed(object sender, RoutedEventArgs e) =>
        _services.Cfg.SetUsageConfirmEnabled(UsageConfirmCheck.IsChecked == true);

    /// <summary>Сброс — намеренно для всех машин сразу, а не только у себя: статистика общая, и
    /// сброшенная в одиночку она вернулась бы с первым же чужим снимком. Отметка времени сброса
    /// уезжает в общем конфиге, и каждая машина, увидев отметку новее своей, чистит статистику у
    /// себя (ConfigSyncService.ApplyUsageResetMark). Как и любая правка справочника, отметка ждёт
    /// кнопки «Отправить всё» на плашке — до отправки сброс останется локальным.</summary>
    private void ResetFwUsage_Click(object sender, RoutedEventArgs e)
    {
        var total = _services.Db.TotalFwUsageCount();
        var reply = AppMessageBox.Show(
            $"Сбросить статистику выборов прошивок (учтено выборов: {total})?\n\n" +
            "Сброс распространяется на все машины — он уедет вместе со следующей отправкой конфига на сетевой диск.",
            "Сброс статистики", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        var now = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
        _services.Db.ResetAllFwUsage();
        _services.Cfg.SetFwUsageResetAt(now);
        _services.Cfg.SetFwUsageResetAppliedAt(now);
        RefreshUsageStats();
        _host?.PushCatalogChange("сброшена статистика выборов прошивок", category: NotificationCategory.SettingsChanged);
    }

    private void ResetUsageConfirmLearning_Click(object sender, RoutedEventArgs e)
    {
        _services.Db.ResetFwUsageConfirmLearning();
        RefreshUsageStats();
    }

    private void RefreshUsageStats()
    {
        UsageConfirmCheck.IsChecked = _services.Cfg.UsageConfirmEnabled();
        var decision = _services.Db.GetFwUsageConfirmDecision() switch
        {
            UsageConfirmDecision.Always => "выборы засчитываются без вопроса",
            UsageConfirmDecision.Never => "выборы не засчитываются",
            _ => "спрашивает при каждом выборе",
        };
        UsageStatsLabel.Text = $"Сейчас учтено выборов: {_services.Db.TotalFwUsageCount()} · {decision}";
        RefreshFwUsageGrid();
    }

    private class FwUsageRow
    {
        public string QueryKey { get; init; } = "";
        public string SubtypeName { get; init; } = "";
        public string ControllerName { get; init; } = "";
        public string VersionRaw { get; init; } = "";
        public int Uses { get; set; }
        /// <summary>Ручной вес под этот запрос. Правится прямо в таблице (двойной клик) и адресно в
        /// модерации прошивки — обе правки пишут одну строку (SetLocalFwWeight).</summary>
        public int Weight { get; set; }
        /// <summary>Доля чужого снимка в показанных Uses/Weight — её правкой не сдвинуть (синхронизация
        /// вернёт назад), поэтому при правке своего вклада мы вычитаем именно её из введённого числа.</summary>
        public int SharedUses { get; init; }
        public int SharedWeight { get; init; }
        /// <summary>Локальная строка fw_versions, к которой относится эта пара запрос→версия — нужна
        /// для записи ручной правки веса. Null, если строка целиком чужая и локальной версии под неё
        /// нет (тогда править нечего — правка идёт у машины-источника).</summary>
        public int? LocalVersionId { get; init; }
    }

    /// <summary>Ручная правка числа выборов или веса прямо в таблице — задаёт вклад ЭТОЙ машины по паре
    /// запрос→версия (SetLocalFwUsage / SetLocalFwWeight). Значение берём напрямую из редактируемого
    /// TextBox, а не из row.*: на момент CellEditEnding двусторонняя привязка ещё не записала введённое
    /// в источник, поэтому опора на row дала бы старое число («не сохраняется»). Показанное — сумма
    /// своего и чужого снимка, правим только свой вклад: вычитаем чужую долю, ниже неё не опускаем
    /// (синхронизация всё равно вернёт её). Пусто = обнулить свой вклад; не-целое и отрицательное —
    /// откат к тому, что в базе.</summary>
    private void FwUsageGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit || e.Row.Item is not FwUsageRow row) return;
        if (row.LocalVersionId is not int id) return;

        var text = (e.EditingElement as System.Windows.Controls.TextBox)?.Text?.Trim() ?? "";
        var isWeight = (e.Column?.Header as string) == "Вес";
        int? typed = text.Length == 0 ? 0
            : (int.TryParse(text, out var v) && v >= 0 ? v : (int?)null);

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (typed is int t)
            {
                var local = Math.Max(0, t - (isWeight ? row.SharedWeight : row.SharedUses));
                if (isWeight) _services.Db.SetLocalFwWeight(row.QueryKey, id, local);
                else _services.Db.SetLocalFwUsage(row.QueryKey, id, local);
            }
            RefreshUsageStats();
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>Таблица накопленной статистики выборов: столбцы «Выборов» и «Вес» правятся на месте
    /// (FwUsageGrid_CellEditEnding), остальные — идентификаторы. Сортировка по убыванию числа выборов
    /// уже сделана в Database.GetAllFwUsage. Порог ранжирования здесь не фильтрует строки: таблица
    /// показывает всё, что накопилось, а не только то, что уже двигает выдачу (см. её doc-комментарий).</summary>
    private void RefreshFwUsageGrid()
    {
        FwUsageGrid.ItemsSource = _services.Db.GetAllFwUsage()
            .Select(r => new FwUsageRow
            {
                QueryKey = r.QueryKey,
                SubtypeName = r.SubtypeName,
                ControllerName = r.ControllerName,
                VersionRaw = r.DisplayVersion,
                Uses = r.Uses,
                Weight = r.Weight,
                SharedUses = r.Uses - r.LocalUses,
                SharedWeight = r.Weight - r.LocalWeight,
                LocalVersionId = r.LocalVersionId,
            })
            .ToList();
    }

    private void FwUsageThreshold_Changed(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(FwUsageThresholdInput.Text.Trim(), out var v) && v > 0)
            _services.Cfg.SetFwUsageThreshold(v);
        FwUsageThresholdInput.Text = _services.Cfg.FwUsageThreshold().ToString();
    }

    /// <summary>Множитель популярности — синхронизируемый (уезжает на все машины). Принимаем и дробное
    /// («1.5»), инвариантной культурой, чтобы одинаково читалось при любой локали; отрицательное и
    /// мусор откатываются к текущему значению. После правки обновляем подсказку с актуальным потолком
    /// авто-вклада — ориентиром для ручного веса.</summary>
    private void FwUsageMultiplier_Changed(object sender, RoutedEventArgs e)
    {
        if (double.TryParse(FwUsageMultiplierInput.Text.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) && v >= 0)
            _services.Cfg.SetFwUsageMultiplier(v);
        RefreshUsageMultiplierUi();
    }

    private void FwWeightShared_Changed(object sender, RoutedEventArgs e) =>
        _services.Cfg.SetFwWeightShared(FwWeightSharedCheck.IsChecked == true);

    /// <summary>Подтягивает поле множителя, галочку «делиться весом» и подсказку с текущим потолком
    /// авто-вклада (FwUsageMaxAutoBonus) — то самое число, выше которого ставят ручной вес, чтобы
    /// обойти популярность.</summary>
    private void RefreshUsageMultiplierUi()
    {
        FwUsageMultiplierInput.Text = _services.Cfg.FwUsageMultiplier()
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
        FwWeightSharedCheck.IsChecked = _services.Cfg.FwWeightShared();
        FwUsageMultiplierHint.Text =
            $"На сколько частота выбора двигает выдачу. 1 — как обычно, больше — сильнее, 0 — популярность не влияет вовсе. " +
            $"Сейчас счётчик открытий добавляет к версии не больше {_services.Cfg.FwUsageMaxAutoBonus()} баллов — " +
            $"задавайте ручной вес выше этого числа, чтобы поднять версию над самой популярной.";
    }

    /// <summary>Reads both radios' current IsChecked rather than trusting which one raised the
    /// event — LoadGeneral sets both in sequence when populating the tab, so only the one flipped
    /// to true actually fires Checked (WPF radio-group auto-uncheck doesn't raise Checked on the
    /// other), and by the time it does both controls already reflect the final desired state.</summary>
    private void CloseAction_Changed(object sender, RoutedEventArgs e) =>
        _services.Cfg.SetCloseAction(CloseActionTrayRadio.IsChecked == true ? "tray" : "close");

    // ── Цвет оформления ──────────────────────────────────────────────────────
    //
    // Цвет читается и пишется прямо в настройки и применяется через ThemeManager, минуя
    // MainWindowViewModel: тема и цвет — разные настройки, и заводить ради цвета второй источник
    // правды о теме не нужно. Текущая тема берётся у самого ThemeManager, он её и так помнит.

    /// <summary>Тема переехала сюда из сайдбара по просьбе владельца. Раньше её здесь не было из
    /// опасения завести второй источник правды: страница настроек — отдельный UserControl без доступа
    /// к MainWindowViewModel.IsDarkTheme. Но опасение снимается тем, что переключатель в сайдбаре
    /// убран совсем: правда теперь одна — сохранённая настройка, а её текущее значение помнит сам
    /// ThemeManager. Дублирования не осталось.</summary>
    private void InitThemeUi()
    {
        _loadingGeneral = true;
        DarkThemeCheck.IsChecked = ThemeManager.Current == "dark";
        ThemeLabelText.Text = ThemeManager.Current == "dark" ? "Тёмная тема" : "Светлая тема";
        _loadingGeneral = false;
    }

    /// <summary>«Пройти обучение» — тот же тур, что показывается при первом запуске. Живёт в
    /// настройках, потому что нужен редко и осознанно; в меню кнопка остаётся только у новичка и
    /// уходит сама (см. MainWindow.SetupOnboardingButton).</summary>
    private void RunOnboarding_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main) main.RunOnboardingAgain();
    }

    /// <summary>Выбор темы списком. Появляется, только когда тем больше двух: тумблер
    /// «светлая/тёмная» их показать не может, а дублировать его списком из двух пунктов незачем.
    /// Просьба Ильи (бета 2.0): «добавь темы типа матиреал дизайн, ликвид Гласс и тп».</summary>
    private void LoadThemePicker()
    {
        var themes = ThemeCatalog.Available;
        if (themes.Count <= 2) return;

        ThemePickerPanel.Visibility = Visibility.Visible;
        // Тумблер прячем: две ручки на одну настройку — верный способ получить вопрос «а почему
        // переключатель показывает не то».
        DarkThemeCheck.Visibility = Visibility.Collapsed;
        ThemeLabelText.Visibility = Visibility.Collapsed;

        ThemeCombo.ItemsSource = themes;
        ThemeCombo.SelectedItem = themes.FirstOrDefault(t => t.Id == _services.Cfg.Theme()) ?? themes[0];
        ShowGlassOpacity();
    }

    /// <summary>Показать ползунок прозрачности, если выбрана тема со стеклом, и увести его с глаз,
    /// если нет. Значение при этом не сбрасывается: вернувшись на «Стекло», человек находит своё.</summary>
    private void ShowGlassOpacity()
    {
        var glass = ThemeCatalog.Resolve(_services.Cfg.Theme()).Backdrop;
        GlassOpacityPanel.Visibility = glass ? Visibility.Visible : Visibility.Collapsed;
        if (!glass) return;

        var saved = _services.Cfg.GlassOpacity();
        var percent = saved > 0 ? GlassSurface.Clamp(saved) : GlassSurface.Default;
        // Под флагом: присваивание Value поднимает ValueChanged, и без него открытие страницы
        // пересобирало бы тему заново на каждом заходе в настройки.
        _loadingGlass = true;
        try { GlassOpacitySlider.Value = percent; }
        finally { _loadingGlass = false; }
        GlassOpacityValue.Text = percent + " %";
    }

    private bool _loadingGlass;

    private void GlassOpacity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // IsInitialized — не перестраховка, а починка падения. Разметка задаёт ползунку Minimum=40,
        // и WPF тут же подтягивает значение с нуля до сорока, то есть ValueChanged срабатывает ПОСРЕДИ
        // InitializeComponent — раньше, чем конструктор успел присвоить _services. Страница настроек
        // от этого падала целиком, с NullReferenceException на ровном месте; поймали тесты отрисовки
        // (ViewsRenderTests), а не глаза. Ровно та гонка инициализации XAML, ради которой живое
        // открытие окна перед релизом и обязательно.
        if (!IsInitialized || _loadingGeneral || _loadingGlass) return;
        var percent = GlassSurface.Clamp((int)Math.Round(e.NewValue));
        GlassOpacityValue.Text = percent + " %";
        _services.Cfg.SetGlassOpacity(percent);
        ThemeManager.GlassOpacity = percent;
        // Только поверхности, без перекладывания темы целиком: Apply переставляет размытие у каждого
        // окна, и на каждом движении ручки это читалось как моргание.
        ThemeManager.RefreshGlass();
    }

    private void GlassOpacityReset_Click(object sender, RoutedEventArgs e)
    {
        _services.Cfg.SetGlassOpacity(GlassSurface.Default);
        ThemeManager.GlassOpacity = GlassSurface.Default;
        ThemeManager.RefreshGlass();
        ShowGlassOpacity();
    }

    private void ThemeCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingGeneral) return;
        if (ThemeCombo.SelectedItem is not AppTheme theme) return;

        _services.Cfg.SetTheme(theme.Id);
        ThemeManager.Apply(theme.Id, ThemeManager.CurrentAccent);
        ShowGlassOpacity();
        // Образец цвета перерисовываем по той же причине, что и у тумблера: оттенок под курсором и
        // подсветка строки считаются с оглядкой на тему.
        ShowAccent(AccentPalette.NormalizeStored(_services.Cfg.Accent()));
    }

    private void InteractiveInstructions_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingGeneral) return;
        var enabled = InteractiveInstructionsCheck.IsChecked == true;
        if (enabled == _services.Cfg.InteractiveInstructions()) return;
        _services.Cfg.SetInteractiveInstructions(enabled);
        _host.InvalidateSearchResults();
        _host.ShowStatus(enabled ? "Интерактивные инструкции включены" : "Интерактивные инструкции выключены");
    }

    private void DarkTheme_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingGeneral) return;
        var theme = DarkThemeCheck.IsChecked == true ? "dark" : "light";
        // Подпись рядом со слайдером показывает ТЕКУЩЕЕ состояние, как и в прежней боковой панели:
        // у переключателя без подписи не понять, «тёмная сейчас» или «включить тёмную».
        ThemeLabelText.Text = theme == "dark" ? "Тёмная тема" : "Светлая тема";
        _services.Cfg.SetTheme(theme);
        ThemeManager.Apply(theme, ThemeManager.CurrentAccent);
        // Образец цвета перерисовываем: подпись «надписи белые/тёмные» зависит от темы не напрямую,
        // но оттенок под курсором и подсветка строки считаются с оглядкой на неё.
        ShowAccent(AccentPalette.NormalizeStored(_services.Cfg.Accent()));
    }

    private void InitAccentUi()
    {
        AccentSamples.ItemsSource = AccentPalette.Samples
            .Select(x => new { x.Hex, x.Name }).ToList();
        ShowAccent(AccentPalette.NormalizeStored(_services.Cfg.Accent()));
    }

    /// <summary>Цвет выбрали мышью на спектре. Применяется сразу, как и щелчок по образцу палитры:
    /// подбор на глаз без немедленного показа результата смысла не имеет.</summary>
    private void AccentSpectrum_ColorPicked(object? sender, System.Windows.Media.Color color) =>
        ApplyAccent(AccentPalette.ToHex(color));

    private void ShowAccent(string hex)
    {
        var color = AccentPalette.Parse(hex);
        AccentHexBox.Text = AccentPalette.ToHex(color);
        // Спектр показывает то же, что и поле кода: выбрали образец или вписали код — маркеры
        // переезжают туда же. Присваивание не зациклится: пока цвет меняем мы, элемент своё
        // событие не шлёт (см. ColorSpectrumPicker).
        AccentSpectrum.SelectedColor = color;
        AccentPreview.Background = new SolidColorBrush(color);
        // Подпись рядом с образцом — не украшение: цвет надписи на кнопках подбирается сам, и человек
        // должен видеть, какой именно выбран, чтобы не гадать, почему текст вдруг стал тёмным.
        var onLight = AccentPalette.TextOn(color) == Colors.White;
        AccentPreviewText.Text = onLight ? "надписи белые" : "надписи тёмные";
    }

    private void ApplyAccent(string hex)
    {
        var color = AccentPalette.Parse(hex);
        var normalized = AccentPalette.ToHex(color);
        _services.Cfg.SetAccent(normalized);
        ThemeManager.Apply(ThemeManager.Current, normalized);
        ShowAccent(normalized);
    }

    private void AccentSample_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string hex }) ApplyAccent(hex);
    }

    private void AccentHexApply_Click(object sender, RoutedEventArgs e) => ApplyAccent(AccentHexBox.Text);

    private void AccentHex_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter) ApplyAccent(AccentHexBox.Text);
    }

    private void AccentReset_Click(object sender, RoutedEventArgs e) => ApplyAccent(AccentPalette.DefaultHex);

    private void Autostart_Changed(object sender, RoutedEventArgs e)
    {
        try
        {
            AutostartService.SetEnabled(AutostartCheck.IsChecked == true);
        }
        catch (Exception ex)
        {
            AppMessageBox.Show($"Не удалось изменить автозапуск:\n{ex.Message}", "Автозапуск", MessageBoxButton.OK, MessageBoxImage.Warning);
            AutostartCheck.IsChecked = AutostartService.IsEnabled(); // reflect whatever actually happened
        }
    }

    private void StartMinimized_Changed(object sender, RoutedEventArgs e) =>
        _services.Cfg.SetAppStartMinimized(StartMinimizedCheck.IsChecked == true);

    /// <summary>Автосохранение вместо кнопки «Сохранить»: путь закрепляется сразу после выбора папки
    /// и при уходе фокуса из поля, о факте сохранения сообщает нижняя строка состояния.</summary>
    private void BrowseAppUpdatePath_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Папка обновлений" };
        if (dlg.ShowDialog() != true) return;
        AppUpdatePathInput.Text = dlg.FolderName;
        SaveAppUpdatePath();
    }

    private void AppUpdatePathInput_LostFocus(object sender, RoutedEventArgs e) => SaveAppUpdatePath();

    private void AppUpdatePath_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SaveAppUpdatePath();
    }

    private void SaveAppUpdatePath()
    {
        if (_loadingGeneral) return;
        var path = AppUpdatePathInput.Text.Trim();
        if (!SettingsAutoSave.PathChanged(path, _services.Cfg.AppUpdatePath())) return;

        _services.Cfg.SetAppUpdatePath(path);
        // Формулировка учитывает общую папку: очистка личного пути не означает «теперь GitHub» —
        // сначала пробуется общая папка (см. UpdateFolderResolver).
        _host.ShowStatus(path.Length == 0
                ? "Папка обновлений этой машины очищена — будет использована общая папка или GitHub"
                : $"Папка обновлений сохранена: {path}",
            category: NotificationCategory.AppUpdateStatus);
    }

    private void AppAutoUpdate_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingGeneral) return;
        var on = AppAutoUpdateCheck.IsChecked == true;
        if (on == _services.Cfg.AppAutoUpdate()) return;

        _services.Cfg.SetAppAutoUpdate(on);
        _host.ShowStatus(on ? "Обновления будут ставиться автоматически при запуске" : "Автоустановка обновлений выключена",
            category: NotificationCategory.AppUpdateStatus);
    }

    private void AppUpdatePathSharedInput_LostFocus(object sender, RoutedEventArgs e)
    {
        var path = AppUpdatePathSharedInput.Text.Trim();
        if (string.Equals(path, _services.Cfg.AppUpdatePathShared(), StringComparison.OrdinalIgnoreCase)) return;

        _services.Cfg.SetAppUpdatePathShared(path);
        _host.ShowStatus(path.Length == 0
                ? "Общая папка обновлений очищена"
                : $"Общая папка обновлений сохранена: {path} (уедет на другие машины со следующей отправкой конфига)",
            category: NotificationCategory.AppUpdateStatus);
    }

    private void ShowConnectionStatus_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SelfCheckDialog(_services) { Owner = Window.GetWindow(this) };
        dlg.ShowDialog();
    }

    // ── Вкладка «Подключение» ─────────────────────────────────────────────────
    // Два независимых вопроса на одном экране: чем подтверждается вход и как ходят общие данные.
    // Оба переключателя намеренно НЕ переключают ничего сами по себе задним числом: смена способа
    // входа действует со следующего запуска (гейт показывается до главного окна), а серверный
    // обмен вообще нельзя включать раньше, чем сервер поднят — см. docs/client-server-plan.md.

    private sealed record AuthOption(string Value, string Caption)
    {
        public override string ToString() => Caption;
    }

    private bool _connectionTabFilling;

    private void ApplyAuthenticationPolicyAccess()
    {
        var canEdit = AuthenticationPolicy.CanEdit(_services.Cfg.CurrentRole());
        AuthenticationPolicyNotice.Text = AuthenticationPolicy.ReadOnlyNotice;
        AuthenticationPolicyNotice.Visibility = canEdit ? Visibility.Collapsed : Visibility.Visible;
        foreach (var input in new[] { AdDomainInput, AdGroupSuperAdminInput, AdGroupAdminInput,
                     AdGroupProgInput, AdGroupNaladchikInput, AdHttpUrlInput, OidcAuthorityInput,
                     OidcClientIdInput, OidcGroupsClaimInput })
            input.IsReadOnly = !canEdit;
        AuthKindCombo.IsEnabled = canEdit;
        AdRequireLoginCheck.IsEnabled = canEdit;
        foreach (var button in new[] { PickSuperAdminGroupButton, PickAdminGroupButton,
                     PickProgrammerGroupButton, PickNaladchikGroupButton, UseDetectedDomainButton })
            button.IsEnabled = canEdit;
    }

    private bool SaveAuthenticationPolicy(IReadOnlyDictionary<string, string> changes)
    {
        if (_connectionTabFilling) return false;
        if (_services.Cfg.TrySaveAuthenticationPolicy(_services.Cfg.CurrentRole(), changes, out var message))
            return true;

        _host.ShowStatus(message, category: NotificationCategory.SettingsChanged);
        // Роль могла измениться после открытия вкладки: возвращаем сохранённые значения,
        // чтобы экран не обещал пользователю несуществующую правку.
        LoadConnectionTab();
        return false;
    }

    private void UpdateSuperAdminPasswordWarning() =>
        SuperAdminDefaultPasswordWarning.Visibility =
            Core.Services.AppSessions.IsSuperAdmin(_services.Cfg.CurrentRole()) && _services.Cfg.IsSuperAdminPasswordDefault()
                ? Visibility.Visible : Visibility.Collapsed;

    private void LoadConnectionTab()
    {
        _connectionTabFilling = true;
        try
        {
            if (AuthKindCombo.Items.Count == 0)
            {
                AuthKindCombo.Items.Add(new AuthOption("ldap", "Домен напрямую (LDAP)"));
                AuthKindCombo.Items.Add(new AuthOption("http", "Веб-проверка пароля"));
                AuthKindCombo.Items.Add(new AuthOption("both", "Домен, при недоступности — веб-проверка"));
                AuthKindCombo.Items.Add(new AuthOption("oidc", "Корпоративный вход (Keycloak / OpenID Connect)"));
            }
            var mode = _services.Cfg.AdAuthMode();
            AuthKindCombo.SelectedItem = AuthKindCombo.Items.Cast<AuthOption>().First(o => o.Value == mode);

            // Поля AD переехали сюда из «Общих» вместе со всей темой входа — заполняются там же, где
            // и способ входа, под тем же флагом «идёт заполнение» (иначе LostFocus/Checked при
            // подстановке значений тут же посчитали бы их правкой оператора).
            AdDomainInput.Text = _services.Cfg.Get("ad_domain");
            ShowDetectedDomain();
            AdGroupAdminInput.Text = _services.Cfg.Get("ad_group_administrator");
            AdGroupSuperAdminInput.Text = _services.Cfg.Get("ad_group_superadmin");
            AdGroupProgInput.Text = _services.Cfg.Get("ad_group_programmer");
            AdGroupNaladchikInput.Text = _services.Cfg.Get("ad_group_naladchik");
            AdHttpUrlInput.Text = _services.Cfg.AdHttpUrl();
            AdRequireLoginCheck.IsChecked = _services.Cfg.AdRequireLogin();
            AdRequireLoginDaysInput.Text = _services.Cfg.AdRequireLoginDefaultDays().ToString();

            OidcAuthorityInput.Text = _services.Cfg.OidcAuthority();
            OidcClientIdInput.Text = _services.Cfg.OidcClientId();
            OidcGroupsClaimInput.Text = _services.Cfg.OidcGroupsClaim();

            ServerUrlInput.Text = _services.Cfg.ServerUrl();
            ServerKeyInput.Password = _services.Cfg.ServerKey();
        }
        finally
        {
            _connectionTabFilling = false;
        }

        UpdateConnectionSections();
        ApplyAuthenticationPolicyAccess();
    }

    /// <summary>Поля SSO и сервера показываются всегда, но приглушаются, когда соответствующий
    /// способ не выбран: заполнить их ДО переключения — нормальный порядок действий (сначала ИТ
    /// прислал параметры, потом переключаем), поэтому прятать их совсем было бы неудобно.</summary>
    private void UpdateConnectionSections()
    {
        var oidc = (AuthKindCombo.SelectedItem as AuthOption)?.Value == "oidc";
        OidcSection.Opacity = oidc ? 1.0 : 0.6;
        // При корпоративном входе домен не используется, а группы берутся из claim токена.
        // Поля видны и в другом режиме, чтобы супер-администратор мог настроить их до переключения.
        AdSection.Opacity = oidc ? 0.6 : 1.0;
        // Служба обмена: пока адрес не задан, раздел приглушён — но остаётся заполнимым, потому что
        // именно в этот момент его и заполняют.
        ServerSection.Opacity = string.IsNullOrWhiteSpace(ServerUrlInput.Text) ? 0.6 : 1.0;
    }

    private void AuthKind_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_connectionTabFilling || AuthKindCombo.SelectedItem is not AuthOption option) return;

        if (option.Value == "oidc" && !_services.Cfg.OidcConfigured())
        {
            AppMessageBox.Show(
                "Сначала заполните адрес realm и клиент — без них корпоративный вход выполнить нечем.\n" +
                "Параметры выдаёт ИТ, когда поднимет Keycloak.",
                "Корпоративный вход", MessageBoxButton.OK, MessageBoxImage.Information);
            LoadConnectionTab();
            return;
        }

        if (!SaveAuthenticationPolicy(new Dictionary<string, string> { ["ad_auth_mode"] = option.Value })) return;
        UpdateConnectionSections();
        _host.ShowStatus($"Способ входа сохранён: {option.Caption}. Подействует при следующем запуске программы.", category: NotificationCategory.SettingsChanged);
    }

    private void OidcAuthority_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_connectionTabFilling) return;
        var url = OidcAuthorityInput.Text.Trim().TrimEnd('/');
        if (url == _services.Cfg.OidcAuthority()) return;
        if (!SaveAuthenticationPolicy(new Dictionary<string, string> { ["oidc_authority"] = url })) return;
        _host.ShowStatus("Адрес сервера входа сохранён", category: NotificationCategory.SettingsChanged);
    }

    private void OidcClientId_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_connectionTabFilling) return;
        var id = OidcClientIdInput.Text.Trim();
        if (id == _services.Cfg.OidcClientId()) return;
        if (!SaveAuthenticationPolicy(new Dictionary<string, string> { ["oidc_client_id"] = id })) return;
        _host.ShowStatus("Клиент сервера входа сохранён", category: NotificationCategory.SettingsChanged);
    }

    private void OidcGroupsClaim_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_connectionTabFilling) return;
        var claim = OidcGroupsClaimInput.Text.Trim();
        if (claim.Length == 0 || claim == _services.Cfg.OidcGroupsClaim()) return;
        if (!SaveAuthenticationPolicy(new Dictionary<string, string> { ["oidc_groups_claim"] = claim })) return;
        _host.ShowStatus("Поле с ролями сохранено", category: NotificationCategory.SettingsChanged);
    }

    /// <summary>Enter в любом поле SSO = «сохранить», как и уход фокусом: три поля с одинаковым
    /// поведением не заслуживают трёх одинаковых обработчиков.</summary>
    private void OidcField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (sender == OidcAuthorityInput) OidcAuthority_LostFocus(sender, e);
        else if (sender == OidcClientIdInput) OidcClientId_LostFocus(sender, e);
        else if (sender == OidcGroupsClaimInput) OidcGroupsClaim_LostFocus(sender, e);
    }

    private async void CheckOidc_Click(object sender, RoutedEventArgs e)
    {
        var authority = OidcAuthorityInput.Text.Trim().TrimEnd('/');
        OidcCheckResultText.Text = "Спрашиваем сервер…";
        var result = await OidcIdentityProvider.DiscoverAsync(authority);
        OidcCheckResultText.Text = result.Message;
    }

    private void ServerUrl_LostFocus(object sender, RoutedEventArgs e)
    {
        var url = ServerUrlInput.Text.Trim().TrimEnd('/');
        if (url == _services.Cfg.ServerUrl()) return;
        _services.Cfg.SetServerUrl(url);
        UpdateConnectionSections();
        _host.ShowStatus("Адрес службы обмена сохранён", category: NotificationCategory.SettingsChanged);
    }

    /// <summary>Ключ сохраняется по мере ввода, а не по потере фокуса: его вставляют из буфера и
    /// сразу жмут «Проверить связь», не уводя фокус, — и проверка уходила бы со старым ключом.</summary>
    private void ServerKey_Changed(object sender, RoutedEventArgs e)
    {
        if (_connectionTabFilling) return;
        var key = ServerKeyInput.Password.Trim();
        if (key == _services.Cfg.ServerKey()) return;
        _services.Cfg.SetServerKey(key);
    }

    private void ServerUrl_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ServerUrl_LostFocus(sender, e);
    }

    /// <summary>Проверка идёт по протоколу самой службы (GET /ping с ключом), а не «отвечает ли
    /// адрес»: ответ обязан сказать, признала ли служба эту машину и что ей разрешено — иначе
    /// «проверено» означало бы только «что-то по адресу есть».</summary>
    private async void CheckServer_Click(object sender, RoutedEventArgs e)
    {
        var settings = new SyncServerSettings(
            ServerUrlInput.Text.Trim().TrimEnd('/'),
            ServerKeyInput.Password.Trim());

        ServerCheckResultText.Text = "Проверяем связь…";
        var result = await SyncServerProbe.CheckAsync(settings);
        ServerCheckResultText.Text = result.Message;
    }

    // ── Вкладка «Печать» ──────────────────────────────────────────────────────
    // Этикетка с QR на инструкцию + папка с шаблонами наклеек. Разделение настроек здесь важнее
    // обычного: адрес диска инструкций, тексты этикетки и папка наклеек — ОБЩИЕ (уезжают на все
    // машины с конфигом, задаёт администратор), а имя принтера и размер наклейки — своё у каждой
    // машины (ConfigSyncService.SkipSettingsKeys). Поэтому поля общих настроек скрыты от наладчика с
    // программистом, а принтер, размер и сама печать доступны всем — печатает как раз наладчик.

    private bool _printingTabFilling;

    /// <summary>Подпись пустого выбора в списке принтеров. Не имя принтера — печать на «принтер
    /// Windows по умолчанию», то есть в настройках хранится пустая строка.</summary>
    private const string DefaultPrinterCaption = "Принтер по умолчанию";

    private void LoadPrintingTab()
    {
        _printingTabFilling = true;
        try
        {
            QrInstructionIconOnlyCheck.IsChecked = _services.Cfg.QrInstructionIconOnly();
            InstructionBaseUrlInput.Text = _services.Cfg.InstructionBaseUrl();
            LabelWidthInput.Text = _services.Cfg.LabelWidthMm().ToString("0.##", CultureInfo.CurrentCulture);
            LabelHeightInput.Text = _services.Cfg.LabelHeightMm().ToString("0.##", CultureInfo.CurrentCulture);

            var labelLayout = LabelLayout.FromConfig(_services.Cfg);
            LabelHeadlineInput.Text = labelLayout.HeadlineText;
            LabelShowHeadlineCheck.IsChecked = labelLayout.ShowHeadline;
            LabelHoleTextInput.Text = labelLayout.HoleText;
            PrintAutoCloseCheck.IsChecked = _services.Cfg.LabelPrintAutoClose();

            // Список принтеров перечитывается на каждый заход: принтер могли добавить, пока
            // программа открыта. Сохранённое имя добавляем в список, даже если такого принтера
            // сейчас нет (сеть/принтер отвалились) — иначе выбор молча сбросился бы на «по умолчанию».
            var saved = _services.Cfg.LabelPrinter();
            var names = new List<string> { DefaultPrinterCaption };
            names.AddRange(LabelPrinter.InstalledPrinters().OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase));
            if (saved.Length > 0 && !names.Contains(saved, StringComparer.OrdinalIgnoreCase))
                names.Add(saved);
            LabelPrinterCombo.ItemsSource = names;
            LabelPrinterCombo.SelectedItem = saved.Length == 0
                ? DefaultPrinterCaption
                : names.FirstOrDefault(n => n.Equals(saved, StringComparison.OrdinalIgnoreCase)) ?? DefaultPrinterCaption;

            StickersFolderInput.Text = _services.Cfg.StickersFolder();
            ShowStickersFolderStatus();

            PassportTemplatesFolderInput.Text = _services.Cfg.PassportTemplatesFolder();
            PassportPlaceholderInput.Text = _services.Cfg.PassportNamePlaceholder();
            PassportDuplexCheck.IsChecked = _services.Cfg.PassportDuplexShortEdge();
            ShowPassportTemplatesStatus();
        }
        finally
        {
            _printingTabFilling = false;
        }
    }

    private void QrInstructionIconOnly_Changed(object sender, RoutedEventArgs e)
    {
        if (_printingTabFilling || _services is null) return;
        var iconOnly = QrInstructionIconOnlyCheck.IsChecked == true;
        if (iconOnly == _services.Cfg.QrInstructionIconOnly()) return;
        _services.Cfg.SetQrInstructionIconOnly(iconOnly);
        // Поиск кэширует карточки: без пометки возврат из настроек оставил бы прежний вид кнопки.
        _host.InvalidateSearchResults();
    }

    /// <summary>Куда программа будет смотреть за наклейками с текущими настройками — то же
    /// вычисление, что и в самом окне наклеек, чтобы «настроил одно, открылось другое» было
    /// невозможно.</summary>
    private void ShowStickersFolderStatus()
    {
        var folder = StickerTemplates.FolderFor(_services.Cfg.RootPath(), _services.Cfg.StickersFolder());
        if (folder is null)
        {
            StickersFolderStatus.Text = "Сетевой диск не настроен — папку наклеек взять неоткуда.";
            return;
        }
        var count = StickerTemplates.List(folder).Count;
        StickersFolderStatus.Text = count > 0
            ? $"{folder} — шаблонов: {count}"
            : $"{folder} — пусто или недоступно.";
    }

    private void PrintingField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (sender == InstructionBaseUrlInput) InstructionBaseUrl_LostFocus(sender, e);
        else if (sender == LabelWidthInput || sender == LabelHeightInput) LabelSize_LostFocus(sender, e);
        else if (sender == LabelHeadlineInput) LabelHeadline_LostFocus(sender, e);
        else if (sender == LabelHoleTextInput) LabelHoleText_LostFocus(sender, e);
        else if (sender == StickersFolderInput) StickersFolder_LostFocus(sender, e);
    }

    /// <summary>Подпись назначения. Пустое поле — ЗНАЧЕНИЕ («подписи не надо»), а не «настройку не
    /// трогали»: поэтому оно и сохраняется как пустая строка, а не откатывается к умолчанию (см.
    /// ConfigService.LabelText / Database.HasSetting — без этого различия стёртая подпись
    /// возвращалась бы обратно при каждом чтении).</summary>
    private void LabelHeadline_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_printingTabFilling) return;
        var current = LabelLayout.FromConfig(_services.Cfg);
        var value = (LabelHeadlineInput.Text ?? "").Trim();
        if (string.Equals(value, current.HeadlineText, StringComparison.Ordinal)) return;

        (current with { HeadlineText = value }).SaveTo(_services.Cfg);
        LabelHeadlineInput.Text = LabelLayout.FromConfig(_services.Cfg).HeadlineText;
        _host.ShowStatus(value.Length == 0
            ? "Подпись назначения на этикетке очищена"
            : $"Подпись назначения на этикетке: {value}", category: NotificationCategory.SettingsChanged);
    }

    private void LabelShowHeadline_Click(object sender, RoutedEventArgs e)
    {
        if (_printingTabFilling) return;
        var show = LabelShowHeadlineCheck.IsChecked == true;
        (LabelLayout.FromConfig(_services.Cfg) with { ShowHeadline = show }).SaveTo(_services.Cfg);
        _host.ShowStatus(show ? "Подпись назначения печатается" : "Подпись назначения выключена", category: NotificationCategory.SettingsChanged);
    }

    private void LabelHoleText_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_printingTabFilling) return;
        var current = LabelLayout.FromConfig(_services.Cfg);
        var value = (LabelHoleTextInput.Text ?? "").Trim();
        if (string.Equals(value, current.HoleText, StringComparison.Ordinal)) return;

        (current with { HoleText = value }).SaveTo(_services.Cfg);
        LabelHoleTextInput.Text = LabelLayout.FromConfig(_services.Cfg).HoleText;
        _host.ShowStatus(value.Length == 0
            ? "Код печатается без окошка в центре"
            : $"Подпись в центре кода: {value}", category: NotificationCategory.SettingsChanged);
    }

    private void InstructionBaseUrl_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_printingTabFilling) return;
        var url = InstructionBaseUrlInput.Text.Trim().TrimEnd('/');
        if (url == _services.Cfg.InstructionBaseUrl()) return;

        _services.Cfg.SetInstructionBaseUrl(url);
        // Пустой адрес возвращает предустановку компании (ConfigService.PresetKeys) — поле
        // перечитывается, чтобы человек видел сохранённое значение, а не пустоту.
        InstructionBaseUrlInput.Text = _services.Cfg.InstructionBaseUrl();
        _host.ShowStatus(url.Length == 0
            ? $"Поле очищено — вернулся предустановленный адрес: {_services.Cfg.InstructionBaseUrl()}"
            : $"Веб-адрес диска инструкций сохранён: {url}", category: NotificationCategory.SettingsChanged);
    }

    /// <summary>Макет страницы-заглушки — отдельным окном с живым предпросмотром, а не полями здесь:
    /// подобрать текст и размеры вслепую нельзя, а страницу эту видит заказчик (см. StubLayoutWindow).</summary>
    private void EditStubLayout_Click(object sender, RoutedEventArgs e)
    {
        var win = new StubLayoutWindow(_services, _host) { Owner = Window.GetWindow(this) };
        win.ShowDialog();
    }

    /// <summary>Проверка ссылки — ровно то, чего не хватает при настройке: собранный адрес открывается
    /// или нет. Спрашивается САМ базовый адрес (что за ним лежит конкретный файл — уже видно в окне
    /// этикетки): промахнуться можно в схеме, хосте или корне, а не в хвосте.</summary>
    private async void CheckInstructionUrl_Click(object sender, RoutedEventArgs e)
    {
        var url = InstructionBaseUrlInput.Text.Trim().TrimEnd('/');
        if (url.Length == 0)
        {
            InstructionUrlCheckText.Text = "Адрес не задан — в QR уйдёт сетевой путь к файлу.";
            return;
        }

        InstructionUrlCheckText.Text = "Спрашиваем сервер…";
        var result = await UrlReachabilityCheck.CheckAsync(url);
        InstructionUrlCheckText.Text = result.Message;
    }

    private void LabelSize_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_printingTabFilling) return;

        var width = ParseMm(LabelWidthInput);
        var height = ParseMm(LabelHeightInput);
        if (width is null || height is null)
        {
            _host.ShowStatus("Размер этикетки: нужны миллиметры больше нуля (например 97,5 × 72)", category: NotificationCategory.SettingsChanged);
            LoadPrintingTab();
            return;
        }

        var changed = false;
        if (Math.Abs(width.Value - _services.Cfg.LabelWidthMm()) > 0.001)
        {
            _services.Cfg.SetLabelWidthMm(width.Value);
            changed = true;
        }
        if (Math.Abs(height.Value - _services.Cfg.LabelHeightMm()) > 0.001)
        {
            _services.Cfg.SetLabelHeightMm(height.Value);
            changed = true;
        }
        if (changed)
            _host.ShowStatus($"Размер этикетки: {width.Value:0.##} × {height.Value:0.##} мм", category: NotificationCategory.SettingsChanged);
    }

    /// <summary>Размер вводят и «97,5», и «97.5» — принимаем оба независимо от локали машины
    /// (хранится он всегда через точку, см. ConfigService).</summary>
    private static double? ParseMm(TextBox box)
    {
        var raw = box.Text.Trim().Replace(',', '.');
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
    }

    private void PrintAutoClose_Changed(object sender, RoutedEventArgs e)
    {
        // Обработчик срабатывает из разметки — до InitializeComponent полей ещё нет.
        if (!IsInitialized || _printingTabFilling) return;
        _services.Cfg.SetLabelPrintAutoClose(PrintAutoCloseCheck.IsChecked == true);
    }

    private void LabelPrinter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_printingTabFilling) return;
        var name = LabelPrinterCombo.SelectedItem as string ?? DefaultPrinterCaption;
        var value = name == DefaultPrinterCaption ? "" : name;
        if (value == _services.Cfg.LabelPrinter()) return;

        _services.Cfg.SetLabelPrinter(value);
        _host.ShowStatus(value.Length == 0 ? "Этикетки печатаются на принтер Windows по умолчанию" : $"Принтер этикеток: {value}", category: NotificationCategory.SettingsChanged);
    }

    /// <summary>Образец этикетки того же размера и тем же кодом, что и настоящая (LabelPrinter.
    /// BuildLabel) — иначе проверка полей ничего не проверяет.</summary>
    private void TestPrintLabel_Click(object sender, RoutedEventArgs e)
    {
        var layout = LabelLayout.FromConfig(_services.Cfg);
        var label = LabelPrinter.BuildLabel(layout, "https://example.org/проверка", "Пробная этикетка",
            $"{layout.SizeCaption()} мм, поля {layout.MarginsCaption()} мм",
            "Если что-то срезано по краю — увеличьте поля или подвиньте макет: кнопка «QR инструкции» на карточке версии.",
            // Подпись в центре кода берётся настоящая, а не «ТЕСТ»: образец должен показывать ровно ту
            // этикетку, которая пойдёт на шкаф, вместе с подписью назначения над кодом.
            layout.EffectiveHoleText());
        var outcome = LabelPrinter.Print(label, _services.Cfg.LabelPrinter(), "Пробная этикетка", layout);
        _host.ShowStatus(outcome.Message, category: NotificationCategory.SettingsChanged);
        if (!outcome.Ok)
            AppMessageBox.Show(outcome.Message, "Пробная печать", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void StickersFolder_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_printingTabFilling) return;
        var path = StickersFolderInput.Text.Trim();
        if (string.Equals(path, _services.Cfg.StickersFolder(), StringComparison.OrdinalIgnoreCase)) return;

        _services.Cfg.SetStickersFolder(path);
        ShowStickersFolderStatus();
        _host.ShowStatus(path.Length == 0 ? "Наклейки берутся из Конфиг\\Наклейки на общем диске" : $"Папка наклеек: {path}", category: NotificationCategory.SettingsChanged);
    }

    private void BrowseStickersFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Папка с шаблонами наклеек" };
        if (dlg.ShowDialog() != true) return;

        // Обзор всегда отдаёт абсолютный путь с буквой ЭТОЙ машины, а настройка синхронизируется:
        // папка наклеек общая, «только буква разная» — записав «Z:\…», мы прятали бы её от всех, у
        // кого тот же диск подключён под другой буквой. Внутри общего диска — сохраняем хвост.
        StickersFolderInput.Text = SharedFolderPath.ToPortable(
            _services.Cfg.RootPath(), dlg.FolderName, StickerTemplates.DefaultSubfolder);
        StickersFolder_LostFocus(sender, e);
    }

    private void OpenStickers_Click(object sender, RoutedEventArgs e) =>
        StickersWindow.ShowFor(Window.GetWindow(this), _services, _host);

    private void OpenStickersFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = StickerTemplates.FolderFor(_services.Cfg.RootPath(), _services.Cfg.StickersFolder());
        if (folder is null)
        {
            AppMessageBox.Show("Сетевой диск не настроен — открывать нечего.", "Наклейки",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        // Папку создаём по требованию: пока в неё ничего не положили, её на диске может и не быть, а
        // «открыть папку» должно открывать папку, а не ошибку проводника.
        try { Directory.CreateDirectory(folder); } catch (Exception) { /* сеть недоступна — покажем как есть */ }
        PrintableDocActions.Open(folder);
        ShowStickersFolderStatus();
    }

    // ── Шаблоны паспортов ──────────────────────────────────────────────────────

    /// <summary>Куда программа будет смотреть за шаблонами паспортов с текущими настройками — тем же
    /// вычислением, что и само окно печати. Шаблоны — это просто файлы в общей папке (записей в базе
    /// у них нет), поэтому и считаем именно файлы.</summary>
    private void ShowPassportTemplatesStatus()
    {
        var folder = PassportService.TemplatesFolder(_services.Cfg.RootPath(), _services.Cfg.PassportTemplatesFolder());
        if (folder is null)
        {
            PassportTemplatesStatus.Text = "Сетевой диск не настроен — папку шаблонов взять неоткуда.";
            return;
        }
        var count = CountPassportTemplateFiles(folder);
        PassportTemplatesStatus.Text = count > 0
            ? $"{folder} — шаблонов: {count}"
            : $"{folder} — шаблонов пока нет. Нажмите «Загрузить…» или положите файлы в эту папку.";
    }

    /// <summary>Сколько файлов-шаблонов лежит в папке (верхний уровень, без ярлыков). Недоступная
    /// папка — ноль, а не исключение: шара отваливается регулярно.</summary>
    private static int CountPassportTemplateFiles(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly)
                .Count(f => !DocFileResolver.IsShortcut(f));
        }
        catch (Exception) { return 0; }
    }

    /// <summary>Загрузка шаблона паспорта — то же, что «Загрузить…» в окне наклеек: копирование файла
    /// в общую папку, без всякой записи в базу. Несколько шаблонов / разные редакции просто лежат
    /// файлами рядом.</summary>
    private void UploadPassportTemplate_Click(object sender, RoutedEventArgs e)
    {
        var folder = PassportService.TemplatesFolder(_services.Cfg.RootPath(), _services.Cfg.PassportTemplatesFolder());
        if (folder is null)
        {
            AppMessageBox.Show("Сетевой диск не настроен — класть шаблон некуда.", "Шаблоны паспортов",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выберите файлы шаблонов паспортов",
            Multiselect = true,
            Filter = "Документы (*.docx;*.doc;*.pdf)|*.docx;*.doc;*.pdf|Все файлы (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;

        var copied = 0;
        var errors = new List<string>();
        foreach (var source in dlg.FileNames)
        {
            try
            {
                Directory.CreateDirectory(folder);
                var dst = Path.Combine(folder, Path.GetFileName(source));
                if (File.Exists(dst))
                {
                    var answer = AppMessageBox.Show(
                        $"«{Path.GetFileName(source)}» в папке уже есть. Заменить?",
                        "Шаблоны паспортов", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                    if (answer != MessageBoxResult.Yes) continue;
                }
                File.Copy(source, dst, overwrite: true);
                copied++;
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(source)}: {ex.Message}");
            }
        }

        ShowPassportTemplatesStatus();
        if (errors.Count > 0)
            AppMessageBox.Show(string.Join("\n", errors), "Шаблоны паспортов", MessageBoxButton.OK, MessageBoxImage.Warning);
        if (copied > 0)
            _host.ShowStatus(copied == 1
                ? "Шаблон паспорта загружен — он уже виден коллегам"
                : $"Загружено шаблонов: {copied} — они уже видны коллегам", category: NotificationCategory.SettingsChanged);
    }

    private void PassportTemplatesFolder_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_printingTabFilling) return;
        var path = PassportTemplatesFolderInput.Text.Trim();
        if (string.Equals(path, _services.Cfg.PassportTemplatesFolder(), StringComparison.OrdinalIgnoreCase)) return;

        _services.Cfg.SetPassportTemplatesFolder(path);
        ShowPassportTemplatesStatus();
        _host.ShowStatus(path.Length == 0
            ? "Шаблоны паспортов берутся из Конфиг\\Паспорта на общем диске"
            : $"Папка шаблонов паспортов: {path}", category: NotificationCategory.SettingsChanged);
    }

    private void BrowsePassportTemplatesFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Папка с шаблонами паспортов" };
        if (dlg.ShowDialog() != true) return;

        // Хвост от корня диска, а не буква этой машины — см. BrowseStickersFolder_Click рядом.
        PassportTemplatesFolderInput.Text = SharedFolderPath.ToPortable(
            _services.Cfg.RootPath(), dlg.FolderName, PassportService.DefaultTemplatesSubfolder);
        PassportTemplatesFolder_LostFocus(sender, e);
    }

    /// <summary>Метка подстановки. Пустое поле — не «подставлять везде», а возврат к значению по
    /// умолчанию: пустая метка нашлась бы в каждой точке текста и испортила бы весь шаблон.</summary>
    private void PassportPlaceholder_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_printingTabFilling) return;
        var value = PassportPlaceholderInput.Text.Trim();
        if (string.Equals(value, _services.Cfg.PassportNamePlaceholder(), StringComparison.Ordinal)) return;

        _services.Cfg.SetPassportNamePlaceholder(value);
        PassportPlaceholderInput.Text = _services.Cfg.PassportNamePlaceholder();
        _host.ShowStatus($"Метка названия в шаблоне: {_services.Cfg.PassportNamePlaceholder()}", category: NotificationCategory.SettingsChanged);
    }

    /// <summary>Двусторонняя печать паспорта. Переворот всегда по короткой стороне — по длинной
    /// оборот разворота встаёт вверх ногами, и другого осмысленного варианта для шаблона нет,
    /// поэтому переключатель один, а не выбор из двух видов дуплекса.</summary>
    private void PassportDuplex_Click(object sender, RoutedEventArgs e)
    {
        if (_printingTabFilling) return;
        _services.Cfg.SetPassportDuplexShortEdge(PassportDuplexCheck.IsChecked == true);
        _host.ShowStatus(PassportDuplexCheck.IsChecked == true
            ? "Паспорт печатается с двух сторон, переворот по короткой стороне"
            : "Паспорт печатается односторонним", category: NotificationCategory.SettingsChanged);
    }

    private void OpenPassportPrint_Click(object sender, RoutedEventArgs e) =>
        PassportPrintWindow.ShowFor(Window.GetWindow(this), _services, _host);

    private void OpenPassportTemplatesFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = PassportService.TemplatesFolder(_services.Cfg.RootPath(), _services.Cfg.PassportTemplatesFolder());
        if (folder is null)
        {
            AppMessageBox.Show("Сетевой диск не настроен — открывать нечего.", "Шаблоны паспортов",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try { Directory.CreateDirectory(folder); } catch (Exception) { /* сеть недоступна — покажем как есть */ }
        PrintableDocActions.Open(folder);
        ShowPassportTemplatesStatus();
    }

    /// <summary>Опрашивает ОБА источника (папка и GitHub) и показывает всё сразу: что нашлось в
    /// папке, что на GitHub, что установлено и какой источник будет использован. Раньше здесь
    /// спрашивался только тот источник, который сработал первым, и «папка отвалилась, работаем с
    /// GitHub» выглядело точно так же, как «папка не настроена» — то есть недоступность источника
    /// была не видна. Список версий для отката по-прежнему берётся из ТОГО источника, который будет
    /// использован (устанавливать можно только оттуда, откуда действительно можно скачать).</summary>
    /// <summary>Подключить бета-тестирование.
    ///
    /// Бета — ОТДЕЛЬНАЯ программа: ставится рядом, со своей папкой, своим ярлыком и своей базой
    /// настроек. Поэтому здесь ничего не скачивается и не запускается само — открывается страница
    /// релиза, откуда человек сам берёт установщик. Это не лень: подменять работающую программу
    /// нажатием кнопки в настройках нельзя, а установка рядом — осознанное действие, после которого
    /// рабочая версия остаётся ровно такой, какой была.
    ///
    /// Сама эта (рабочая) программа бету как обновление НЕ ВИДИТ и увидеть не может — предрелизы
    /// отсекаются тремя независимыми барьерами в AppUpdateService.</summary>
    private async void JoinBeta_Click(object sender, RoutedEventArgs e)
    {
        BetaJoinBtn.IsEnabled = false;
        BetaStatusText.Text = "Ищу бета-версию…";
        try
        {
            var beta = await AppUpdateService.FindLatestBetaAsync();
            if (beta is null)
            {
                BetaStatusText.Text = "Бета-версии сейчас нет — либо её ещё не выпускали, либо не вышло связаться с GitHub.";
                return;
            }

            var answer = AppMessageBox.Show(
                $"Бета-версия {beta.Value.Version} ставится ОТДЕЛЬНОЙ программой, рядом с этой."
                + Environment.NewLine + Environment.NewLine
                + "Рабочая версия останется на месте: свой ярлык, свои настройки, своя база. "
                + "Открыть страницу загрузки?",
                "Бета-тестирование", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
            if (answer != MessageBoxResult.Yes)
            {
                BetaStatusText.Text = $"Доступна бета {beta.Value.Version}.";
                return;
            }

            BetaStatusText.Text = $"Открыл страницу беты {beta.Value.Version}. Там лежит установщик "
                                + "AntarusPoFinderBeta-…-setup.msi — он ставится рядом с рабочей программой.";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(beta.Value.PageUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            BetaStatusText.Text = $"Не вышло: {ex.Message}";
        }
        finally
        {
            BetaJoinBtn.IsEnabled = true;
        }
    }

    private async void CheckAppUpdates_Click(object sender, RoutedEventArgs e)
    {
        AppUpdateStatusText.Text = "Проверка обновлений…";
        InstallLatestBtn.IsEnabled = false;

        var report = await AppUpdateService.ProbeSourcesAsync(_services.Cfg.EffectiveAppUpdatePath(),
            Services.ConnectionStatusService.DefaultTimeout);
        AppUpdateStatusText.Text = AppUpdateService.DescribeSources(report);

        if (report.EffectiveSource is null)
        {
            _latestAppRelease = null;
            AppVersionsCombo.ItemsSource = null;
            return;
        }

        UpdateCheckResult result;
        try
        {
            result = await AppUpdateService.CheckForUpdatesAsync(_services.Cfg.EffectiveAppUpdatePath());
        }
        catch (Exception ex)
        {
            AppUpdateStatusText.Text = $"Не удалось проверить обновления: {AppUpdateService.DescribeError(ex)}";
            _latestAppRelease = null;
            AppVersionsCombo.ItemsSource = null;
            return;
        }

        AppVersionsCombo.ItemsSource = result.Releases.Select(r => new AppVersionOption { Release = r }).ToList();
        if (result.Releases.Count > 0) AppVersionsCombo.SelectedIndex = 0;

        if (result.Releases.Count == 0)
        {
            _latestAppRelease = null;
            return;
        }

        _latestAppRelease = result.Releases[0];
        if (_latestAppRelease.Version > AppUpdateService.CurrentVersion)
        {
            AppUpdateStatusText.Text += $"\nДоступна новая версия: {_latestAppRelease.Version}.";
            InstallLatestBtn.IsEnabled = true;
        }
    }

    private void InstallLatestUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_latestAppRelease == null) return;
        _ = InstallAppVersionAsync(_latestAppRelease);
    }

    /// <summary>Открыть постоянный журнал «что менялось по версиям программы» — то же, что разовое
    /// окно «Что нового» после обновления, но сохранённое (ConfigService.AppChangelogHistory), чтобы
    /// вернуться в любой момент.</summary>
    private async void ShowAppChangelog_Click(object sender, RoutedEventArgs e)
    {
        // Журнал копится по факту обновлений, поэтому у свежей установки он пуст. Один раз
        // заполняем его из самих релизов — иначе человек открывает «Историю изменений» и видит
        // пустое окно, хотя версий вышло полтора десятка.
        var history = _services.Cfg.AppChangelogHistory();
        if (history.Count == 0)
        {
            foreach (var (version, notes, published) in await AppUpdateService.ListChannelNotesAsync())
                _services.Cfg.AddAppChangelogEntry(version, notes, published);
            history = _services.Cfg.AppChangelogHistory();
        }

        var win = new AppChangelogWindow(history) { Owner = Window.GetWindow(this) };
        win.ShowDialog();
    }

    private void InstallSelectedVersion_Click(object sender, RoutedEventArgs e)
    {
        if (AppVersionsCombo.SelectedItem is not AppVersionOption option)
        {
            AppMessageBox.Show("Сначала нажмите «Проверить обновления» и выберите версию.", "Установка версии",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _ = InstallAppVersionAsync(option.Release);
    }

    /// <summary>async Task, а не async void: обработчик — это кнопка выше, а не сам метод, и падение
    /// внутри async void ушло бы мимо try/catch прямо в необработанное исключение приложения.
    /// Вызывается как «пустил и не жду» тем же `_ = …`, что и остальные такие места в проекте.</summary>
    private async Task InstallAppVersionAsync(UpdateRelease release)
    {
        // Ручная установка тоже закрывает программу — значит она так же опасна посреди заливки в
        // ПЛК, как и автоматическая (см. MainWindowViewModel.InstallUpdate и
        // LongOperationRules.BlocksAppRestart). Разница лишь в том, что здесь человек ждёт ответа
        // от программы, поэтому ему прямо говорят, почему сейчас нельзя, а не откладывают молча.
        if (_services.Operations.RestartBlockReason() is { } busy)
        {
            AppMessageBox.Show(
                $"Сейчас {busy}." + Environment.NewLine + Environment.NewLine
                + "Установка закроет программу и оборвёт эту операцию — контроллер может остаться "
                + "без рабочей прошивки. Дождитесь окончания и повторите.",
                "Установка версии", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var current = AppUpdateService.CurrentVersion;
        var direction = release.Version > current ? "Обновить" : release.Version < current ? "Откатить" : "Переустановить";
        var reply = AppMessageBox.Show(
            $"{direction} приложение до версии {release.Version}?\n\nПриложение закроется и перезапустится автоматически.",
            "Установка версии", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (reply != MessageBoxResult.Yes) return;

        try
        {
            await AppUpdateService.InstallAndRestartAsync(release, _services.Operations);
        }
        catch (AppRestartDeferredException ex)
        {
            AppMessageBox.Show($"Сейчас {ex.Reason}. Дождитесь окончания и повторите установку.",
                "Установка версии", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppMessageBox.Show($"Не удалось установить версию:\n{AppUpdateService.DescribeError(ex)}", "Установка версии",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>Откат/возврат из отката/ручная отметка «текущей» — программист/администраторское
    /// действие (как в Upload); прячем кнопки в Прошивках от всех кроме administrator (единственная
    /// роль с доступом и к Настройкам, и к Загрузке).</summary>
    private void UpdateRollbackAccess()
    {
        var visible = Core.Services.AppSessions.IsAdmin(_services.Cfg.CurrentRole()) ? Visibility.Visible : Visibility.Collapsed;
        RollbackFirmwareBtn.Visibility = visible;
        SetCurrentFirmwareBtn.Visibility = visible;
        UnrollbackFirmwareBtn.Visibility = visible;
        UpdateFirmwareActionState();
    }

    private void Password_LostFocus(object sender, RoutedEventArgs e) => SavePassword(sender as PasswordBox);

    private void Password_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SavePassword(sender as PasswordBox);
    }

    /// <summary>Поля не подставляются текущим паролем при загрузке (см. LoadGeneral — хеш нельзя
    /// развернуть обратно), поэтому пустое поле здесь означает «не трогать этот пароль», а не
    /// «сделать пароль пустым»: иначе обычный проход фокусом по вкладке молча снёс бы пароль
    /// администратора — единственный аварийный вход при проблемах с доменом.
    ///
    /// Кнопки «Сохранить пароли» больше нет — набранный пароль уезжает в конфиг по уходу из поля и
    /// по Enter. Убрать пароль программиста совсем можно только явным действием, кнопкой
    /// «Убрать пароль программиста» (ConfigService.SetProgrammerPassword("") хранит пустую строку как
    /// есть, не хешируя её, — VerifyProgrammerPassword трактует это как «пароль не требуется»).
    /// Само поле после сохранения очищается: показывать набранный пароль дальше незачем.</summary>
    private void SavePassword(PasswordBox? box)
    {
        if (box is null || box.Password.Length == 0) return;
        if (!Core.Services.AppSessions.IsAdmin(_services.Cfg.CurrentRole())) return;

        if (box == SuperAdminPwdInput)
        {
            if (!Core.Services.AppSessions.IsSuperAdmin(_services.Cfg.CurrentRole())) return;
            _services.Cfg.SetSuperAdminPassword(box.Password);
            UpdateSuperAdminPasswordWarning();
            _host.ShowStatus("Пароль супер-администратора сохранён", category: NotificationCategory.SettingsChanged);
            box.Clear();
            return;
        }

        if (ReferenceEquals(box, AdminPwdInput))
        {
            _services.Cfg.SetAdminPassword(box.Password);
            _host.ShowStatus("Пароль администратора сохранён", category: NotificationCategory.SettingsChanged);
        }
        else
        {
            _services.Cfg.SetProgrammerPassword(box.Password);
            _host.ShowStatus("Пароль программиста сохранён", category: NotificationCategory.SettingsChanged);
        }
        box.Password = "";
    }

    private void ClearProgrammerPassword_Click(object sender, RoutedEventArgs e)
    {
        var reply = AppMessageBox.Show(
            "Убрать пароль программиста?\n\nРоль «Программист» перестанет его спрашивать — переключиться на неё сможет любой, кто открыл приложение.",
            "Пароли доступа", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        _services.Cfg.SetProgrammerPassword("");
        ProgPwdInput.Password = "";
        _host.ShowStatus("Пароль программиста убран — роль больше его не спрашивает", category: NotificationCategory.SettingsChanged);
    }

    /// <summary>Показать, В КАКОМ ДОМЕНЕ ЭТОТ КОМПЬЮТЕР, и назвать расхождение с полем «Домен»
    /// вслух. Поле настройки намеренно не переписывается само: администратор мог указать другой
    /// домен осознанно (доверенный домен, переезд), и тихая подмена чужого решения — худший способ
    /// помочь. Кнопка «Подставить найденный домен» рядом — на случай, когда помощь всё же нужна.</summary>
    private void ShowDetectedDomain()
    {
        var detected = MachineDomainProbe.Current();
        ConnMachineDomainText.Text = MachineDomain.Hint(detected, AdDomainInput.Text);
        UseDetectedDomainButton.Visibility =
            detected.Best.Length > 0 && !MachineDomain.Same(detected.Best, AdDomainInput.Text)
                ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UseDetectedDomain_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveAuthenticationPolicy(new Dictionary<string, string>())) return;
        AdDomainInput.Text = MachineDomainProbe.Current().Best;
        SaveAdSettings();
        ShowDetectedDomain();
    }

    private void AdSettings_LostFocus(object sender, RoutedEventArgs e)
    {
        SaveAdSettings();
        // Домен могли только что поправить руками — подсказка о расхождении обязана обновиться
        // сразу, иначе она врёт ровно до следующего открытия настроек.
        ShowDetectedDomain();
    }

    private void AdSettings_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SaveAdSettings();
    }

    private void AdSettings_Changed(object sender, RoutedEventArgs e) => SaveAdSettings();

    private void PickAdGroup_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveAuthenticationPolicy(new Dictionary<string, string>())) return;
        if (sender is not Button { Tag: string role }) return;
        var input = role switch
        {
            "superadmin" => AdGroupSuperAdminInput,
            "administrator" => AdGroupAdminInput,
            "programmer" => AdGroupProgInput,
            "naladchik" => AdGroupNaladchikInput,
            _ => null,
        };
        if (input is null) return;
        var dialog = new AdGroupPickerDialog(role, AdDomainInput.Text, _services.CurrentAdLogin ?? "",
            _services.Db.GetAppUsers())
        {
            Owner = Window.GetWindow(this),
        };
        if (dialog.ShowDialog() != true) return;
        input.Text = dialog.SelectedGroupName;
        // Если домен уточнили в диалоге, выбранная группа должна проверяться именно там.
        AdDomainInput.Text = dialog.Domain;
        SaveAdSettings();
        ShowDetectedDomain();
    }

    /// <summary>Весь AD-блок сохраняется сам, без кнопки «Сохранить группы и способ»: текстовые поля —
    /// по уходу фокуса и по Enter, переключатель способа и галочка «требовать вход» — сразу по выбору.
    /// Пишем только те ключи, что реально изменились, и сообщаем в статус-строку одним сообщением —
    /// иначе каждое открытие вкладки и каждый переход между полями сыпали бы уведомления.
    ///
    /// Срок повторного входа (AdRequireLoginDaysInput) здесь НЕ трогается — у него своё поле и своё
    /// автосохранение (SaveAdRequireLoginDays), видимое всем ролям, а этот блок целиком скрыт от
    /// наладчика/программиста (см. ApplyRoleVisibility).</summary>
    private void SaveAdSettings()
    {
        // Флаг вкладки «Подключение», а не «Общих»: блок AD живёт теперь там и заполняется оттуда.
        if (_connectionTabFilling) return;

        var changed = new List<string>();
        var changes = new Dictionary<string, string>();
        void SaveKey(string key, string value, string label)
        {
            if (!SettingsAutoSave.TextChanged(value, _services.Cfg.Get(key))) return;
            changes[key] = value.Trim();
            changed.Add(label);
        }

        SaveKey("ad_domain", AdDomainInput.Text, "домен");
        SaveKey("ad_group_administrator", AdGroupAdminInput.Text, "группа администратора");
        SaveKey("ad_group_superadmin", AdGroupSuperAdminInput.Text, "группа супер-администратора");
        SaveKey("ad_group_programmer", AdGroupProgInput.Text, "группа программиста");
        SaveKey("ad_group_naladchik", AdGroupNaladchikInput.Text, "группа наладчика");

        SaveKey("ad_http_url", AdHttpUrlInput.Text, "URL веб-сервера");

        // Способ проверки пароля здесь больше не сохраняется: он задаётся комбобоксом «Чем
        // подтверждаем личность» на этой же вкладке (AuthKind_Changed) — один ключ, одно место.

        var requireLogin = AdRequireLoginCheck.IsChecked == true;
        if (requireLogin != _services.Cfg.AdRequireLogin())
        {
            changes["ad_require_login"] = requireLogin ? "true" : "false";
            changed.Add(requireLogin ? "вход по AD включён" : "вход по AD выключен");
        }

        if (changed.Count == 0) return;
        if (!SaveAuthenticationPolicy(changes)) return;
        _host.ShowStatus("Настройки AD сохранены: " + string.Join(", ", changed), category: NotificationCategory.SettingsChanged);
    }

    private void AdRequireLoginDays_LostFocus(object sender, RoutedEventArgs e) => SaveAdRequireLoginDays();

    private void AdRequireLoginDays_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SaveAdRequireLoginDays();
    }

    /// <summary>The one AD-related field naladchik/programmer can see (see ApplyRoleVisibility) —
    /// saves only the "TTL days" value, without touching domain/groups/mode/URL/the require-login
    /// switch itself, since those controls aren't even in the visual tree for those two roles.
    /// Сохраняется само, по уходу фокуса и по Enter (кнопки «Сохранить» больше нет).</summary>
    private void SaveAdRequireLoginDays()
    {
        if (_connectionTabFilling) return;
        var edit = SettingsAutoSave.ParseNumber(AdRequireLoginDaysInput.Text, _services.Cfg.AdRequireLoginDefaultDays(), min: 1,
            "Срок повторного входа по AD: нужно целое число дней больше нуля");
        if (edit.Invalid)
        {
            AdRequireLoginDaysInput.Text = edit.Value.ToString();
            _host.ShowStatus(edit.Message, category: NotificationCategory.SettingsChanged);
            return;
        }
        if (!edit.Save) return;

        _services.Cfg.SetAdRequireLoginDefaultDays(edit.Value);
        _host.ShowStatus($"Срок повторного входа по AD: {edit.Value} дн.", category: NotificationCategory.SettingsChanged);
    }

    // ── Пользователи (собственный AD-ростер, Часть 2/3) ────────────────────────

    private class UserRow
    {
        public AppUser Record { get; init; } = null!;
        public bool SessionOnly => Record.Id is null;
        public bool PendingDomain { get; init; }
        public string AdLogin => Record.AdLogin;
        public string RoleLabel => PendingDomain ? "ожидает назначения" : SessionOnly ? "не подтверждена" : RolesConfig.RoleLabel(Record.Role);
        /// <summary>«Откуда роль» — см. AppUserRoleSource. Именно этого столбца не хватало, чтобы
        /// по таблице можно было ответить на вопрос «почему роль не та».</summary>
        public string RoleSourceLabel => PendingDomain ? "Из AD · роль не определена" : SessionOnly ? "Из сеанса · не учётная запись" : AppUserRoleSource.Label(Record);
        public string DomainCheckLabel => AppUserRoleSource.CheckLabel(Record);
        /// <summary>«Домен входа» — из какого домена этот человек входил в последний раз. Ответ на
        /// «а другие к какому домену относятся»: про свой компьютер Windows отвечает сама
        /// (MachineDomain), про чужие — только эта зафиксированная отметка.</summary>
        public string LogonDomainLabel => AppUserRoleSource.LogonDomainLabel(Record);
        public string FirstLoginAt => Record.FirstLoginAt;
        public string LastLoginAt => Record.LastLoginAt;
        public string GroupsDetails => PendingDomain ? "Общая AD-группа не определяет роль. Выберите роль и нажмите «Сменить роль»." : SessionOnly
            ? "Имя записано в сеансе и может быть именем Windows. Вход по AD не подтверждён; роль назначить нельзя."
            : Record.AdGroupsCapturedAt.Length == 0
            ? $"Снимка групп ещё нет. {AttemptStatus}"
            : $"Снимок групп: {Record.AdGroupsCapturedAt}; домен: {Record.AdGroupsDomain}; групп: {Record.AdGroups.Count}. " +
              $"Состав мог измениться после входа; снимок может быть неполным. {AttemptStatus}\n" +
              (Record.AdGroups.Count == 0 ? "Каталог вернул пустой список групп." : string.Join("\n", Record.AdGroups));
        private string AttemptStatus => Record.AdGroupsAttemptedAt.Length == 0 ? ""
            : $"Последняя попытка: {Record.AdGroupsAttemptedAt}. {Record.AdGroupsStatus}";
    }

    /// <summary>Полный ростер, загруженный из БД — источник для клиентского фильтра (см.
    /// UsersFilterInput/ApplyUsersFilter). Пользователей обычно не так много, чтобы городить
    /// запрос к БД под каждое нажатие клавиши — фильтруем уже загруженный список.</summary>
    private List<UserRow> _allUsersData = new();
    private List<string> _pendingDomainUsers = new();

    private void LoadUsersTab()
    {
        _allUsersData = _services.Db.GetAppUsers().Select(u => new UserRow { Record = u }).ToList();
        var known = new HashSet<string>(_allUsersData.Select(u => AppUserAuthService.NormalizeAdLogin(u.AdLogin)), StringComparer.OrdinalIgnoreCase);
        foreach (var name in _pendingDomainUsers)
            if (known.Add(AppUserAuthService.NormalizeAdLogin(name)))
                _allUsersData.Add(new UserRow { Record = new AppUser { AdLogin = name }, PendingDomain = true });
        foreach (var session in _services.Db.GetSessions())
        {
            var name = session.UserLogin.Trim();
            var key = AppUserAuthService.NormalizeAdLogin(name);
            if (key.Length == 0 || !known.Add(key)) continue;
            _allUsersData.Add(new UserRow { Record = new AppUser { AdLogin = name } });
        }
        ApplyUsersFilter();
        // Ответ на «к какому домену отношусь я» — прямо над таблицей, без единого вопроса человеку.
        UsersMachineDomainText.Text = MachineDomain.Hint(MachineDomainProbe.Current(), _services.Cfg.Get("ad_domain"));

        UpdateUserRoleChoices();
    }

    private void UpdateUserRoleChoices()
    {
        UserRoleCombo.ItemsSource = RolesConfig.Roles
            .Where(r => RolesConfig.CanManageUser(_services.Cfg.CurrentRole(), r.RoleId))
            .Select(r => new RoleOption(r.RoleId, r.Label)).ToList();
        UserRoleCombo.SelectedValuePath = "RoleId";
    }

    private void ApplyUsersFilter()
    {
        var filter = UsersFilterInput.Text.Trim();
        UsersGrid.ItemsSource = filter.Length == 0
            ? _allUsersData
            : _allUsersData.Where(u =>
                    u.AdLogin.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    u.RoleLabel.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    // Фильтр обязан ловить и «откуда роль»: «не найден» и «вручную» — это как раз
                    // те выборки, ради которых администратор сюда и заходит.
                    u.RoleSourceLabel.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    // И по домену входа: «покажи всех, кто входит из такого-то домена» — ровно тот
                    // вопрос, ради которого столбец и заведён.
                    u.LogonDomainLabel.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .ToList();
    }

    private void UsersFilter_Changed(object sender, TextChangedEventArgs e) => ApplyUsersFilter();

    private void RefreshUsers_Click(object sender, RoutedEventArgs e) => LoadUsersTab();

    /// <summary>«ОБНОВИТЬ ИЗ ДОМЕНА» — получить правду, не дожидаясь, пока все перелогинятся.
    ///
    /// <b>Что чинит.</b> Ростер наполняется фактом входа. Значит, кто ни разу не входил на этой
    /// инсталляции — того в списке нет вовсе, а у кого роль записалась давним первым входом — у
    /// того она и висит, пока он не войдёт заново (а при «не переспрашивать никогда» это может не
    /// случиться очень долго, см. AdSessionService). Перечисление состава групп закрывает оба
    /// случая разом — см. AdGroupMembers (поход в домен) и AdRosterSync (правила применения).
    ///
    /// <b>Почему так много текста в ответе.</b> Домен бывает недоступен, прав бывает мало, группа
    /// бывает не настроена — и каждый из этих случаев обязан сказать, ЧТО именно не вышло. Молчаливое
    /// «готово, изменено 0» — это ровно та беда, из-за которой Илья спрашивает второй раз.</summary>
    private async void RefreshUsersFromDomain_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _services.Cfg;
        var dlg = new AdRosterRefreshDialog(cfg.Get("ad_domain"), _services.CurrentAdLogin ?? "")
        {
            Owner = Window.GetWindow(this),
        };
        if (dlg.ShowDialog() != true) return;

        var domain = dlg.Domain;
        var login = dlg.Login;
        var password = dlg.Password;

        RefreshFromDomainButton.IsEnabled = false;
        _host.ShowStatus("Спрашиваем домен о составе групп…", category: NotificationCategory.SettingsChanged);
        try
        {
            // Обход групп — сеть, и на большой группе он не мгновенный: держать на нём поток
            // интерфейса значило бы повесить окно настроек. Сама база трогается уже обратно в
            // потоке интерфейса (SQLite-соединение здесь одно на приложение).
            var scan = await Task.Run(() => AdGroupMembers.Enumerate(cfg, domain, login, password));

            if (scan.FatalError is not null)
            {
                AppMessageBox.Show(scan.FatalError, "Обновить из домена", MessageBoxButton.OK, MessageBoxImage.Warning);
                _host.ShowStatus("Домен не ответил — список не изменён", category: NotificationCategory.SettingsChanged);
                return;
            }
            if (!scan.AnyConfigured)
            {
                AppMessageBox.Show(
                    "Ни одна AD-группа не настроена, поэтому спрашивать у домена нечего." + Environment.NewLine + Environment.NewLine +
                    "В «Настройки → Подключение» выберите группу из домена кнопкой «Выбрать…» рядом с полем роли.",
                    "Обновить из домена", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Домен передаётся в сверку: по нему видно, кого спрашивать было бессмысленно —
            // человека, который входит из другого домена, в этих группах нет и быть не должно.
            var result = AdRosterSync.Apply(_services.Db, scan.Members, scan.Complete, DateTime.Now, domain);
            _pendingDomainUsers = result.PendingLogins.ToList();
            LoadUsersTab();

            // Правда должна доехать до остальных машин, иначе сверку пришлось бы делать на каждой.
            // Best-effort, как и везде в этом файле: недоступная шара не отменяет уже сделанного.
            var pushNote = "";
            try { ConfigSyncService.PushAppUsersOnly(_services, cfg.RootPath(), $"сверка с доменом ({domain})"); }
            catch (Exception ex) { pushNote = Environment.NewLine + Environment.NewLine + $"На общий диск список не уехал: {ex.Message}. Уедет со следующей отправкой конфига."; }

            AppMessageBox.Show(DescribeScan(scan, result, domain) + pushNote, "Обновить из домена",
                MessageBoxButton.OK, scan.Complete ? MessageBoxImage.Information : MessageBoxImage.Warning);
            _host.ShowStatus($"Сверка с доменом: добавлено {result.Added}, ролей изменено {result.RoleChanged}" +
                             (result.OtherDomain > 0 ? $", из другого домена {result.OtherDomain}" : ""), category: NotificationCategory.SettingsChanged);
        }
        finally
        {
            RefreshFromDomainButton.IsEnabled = true;
        }
    }

    /// <summary>Человеческий отчёт о сверке: сначала построчно по каждой группе (включая ненастроенные
    /// и непрочитанные — с причиной), потом итог. Отдельной строкой — предупреждение о неполной
    /// сверке: при ней пометка «в домене не найден» НЕ ставится никому, и об этом надо сказать, иначе
    /// администратор решит, что все нашлись.</summary>
    private static string DescribeScan(AdGroupScan scan, AdRosterSyncResult result, string domain)
    {
        var lines = new List<string>();
        foreach (var p in scan.Probes)
        {
            var role = RolesConfig.RoleLabel(p.Role);
            if (!p.Configured) { lines.Add($"• {role}: группа не настроена"); continue; }
            lines.Add(p.Ok
                ? $"• {role} («{p.GroupName}»): {p.Logins.Count} чел."
                : $"• {role} («{p.GroupName}»): НЕ ПРОЧИТАНА — {p.Error}");
        }

        if (scan.Probes.Where(p => p.Configured).Any(p => RoleFromGroups.GroupNamesMatch(p.GroupName, RoleFromGroups.SharedCorporateGroup) || scan.Probes.Any(other => other.Configured &&
            other.Role != p.Role && RoleFromGroups.GroupNamesMatch(other.GroupName, p.GroupName))))
            lines.Add("Общая AD-группа подтверждает членство, но не определяет роль. Существующие роли сохранены, новые ожидают назначения без рабочей роли.");

        lines.Add("");
        lines.Add($"Заведено новых: {result.Added}");
        lines.Add($"Ролей исправлено: {result.RoleChanged}");
        lines.Add($"Подтверждено прежних: {result.Confirmed}");
        if (result.PendingLogins.Count > 0) lines.Add($"Ожидают назначения роли: {result.PendingLogins.Count}");

        if (scan.Complete)
            lines.Add($"В домене не найдено (оставлены как были): {result.NotFoundInDomain}");
        else
            lines.Add("Часть групп прочитать не удалось, поэтому никому не проставлена пометка " +
                      "«в домене не найден»: по неполному ответу домена этого утверждать нельзя.");

        // Разные домены у разных людей — не ошибка, а факт, и сказать о нём надо прямо: иначе
        // сверка, сделанная не из того домена, просто «не находит» человека, и это выглядит как
        // очередная поломка списка.
        if (result.OtherDomain > 0)
        {
            lines.Add("");
            lines.Add($"Входят из ДРУГОГО домена, поэтому в «{domain}» их не искали ({result.OtherDomain}):");
            foreach (var who in result.OtherDomainLogins.Take(12)) lines.Add($"• {who}");
            if (result.OtherDomain > 12) lines.Add($"• …и ещё {result.OtherDomain - 12}");
            lines.Add("Это не ошибка. Чтобы свериться и по ним, повторите сверку, указав их домен.");
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Быстрый путь к смене роли по образцу двойного клика в других таблицах Настроек
    /// (Иерархия — HierarchyGrid_MouseDoubleClick). Смена роли — не текстовое поле вроде описания/
    /// тегов, которое можно один клик и сразу отредактировать: тут нужно ЕЩЁ И выбрать новую роль,
    /// поэтому двойной клик не меняет роль сам по себе (это было бы неожиданно и рискованно —
    /// случайный двойной клик реально сменил бы права доступа), а только подставляет текущую роль
    /// пользователя в UserRoleCombo и сразу раскрывает список — остаётся выбрать новую роль и
    /// нажать «Сменить роль», без отдельного клика по самому комбобоксу.</summary>
    private void UsersGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!DataGridClickGuard.IsOverDataRow(e)) return;
        if (UsersGrid.SelectedItem is not UserRow row) return;
        if (row.SessionOnly && !row.PendingDomain) return;

        UserRoleCombo.SelectedValue = row.PendingDomain ? null : row.Record.Role;
        UserRoleCombo.Focus();
        UserRoleCombo.IsDropDownOpen = true;
    }

    private void SetUserRole_Click(object sender, RoutedEventArgs e)
    {
        if (UsersGrid.SelectedItem is not UserRow row)
        {
            AppMessageBox.Show("Выберите пользователя в таблице.", "Пользователи", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (row.SessionOnly && !row.PendingDomain)
        {
            AppMessageBox.Show("Это имя из сеанса; вход по AD не подтверждён. Назначить роль можно после входа пользователя по AD.", "Пользователи", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (UserRoleCombo.SelectedItem is not RoleOption selected)
        {
            AppMessageBox.Show("Выберите роль в списке.", "Пользователи", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!RolesConfig.CanAssignUserRole(_services.Cfg.CurrentRole(), row.Record.Role, selected.RoleId))
        {
            _host.ShowStatus("Назначать или изменять роль супер-администратора может только супер-администратор.", category: NotificationCategory.SettingsChanged);
            return;
        }

        if (row.PendingDomain)
        {
            var user = _services.Db.FindAppUserByLogin(AppUserAuthService.NormalizeAdLogin(row.AdLogin));
            if (user is not null && !RolesConfig.CanAssignUserRole(_services.Cfg.CurrentRole(), user.Role, selected.RoleId)) return;
            user ??= _services.Db.CreateAppUserFromDomain(AppUserAuthService.NormalizeAdLogin(row.AdLogin), selected.RoleId, DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            _services.Db.SetAppUserRole(user.Id!.Value, selected.RoleId);
            _pendingDomainUsers.Remove(row.AdLogin);
        }
        else _services.Db.SetAppUserRole(row.Record.Id!.Value, selected.RoleId);
        LoadUsersTab();
        _host.ShowStatus($"Роль «{row.AdLogin}» изменена на «{selected.Label}»", category: NotificationCategory.SettingsChanged);
    }

    private void DeleteUser_Click(object sender, RoutedEventArgs e)
    {
        if (UsersGrid.SelectedItem is not UserRow row)
        {
            AppMessageBox.Show("Выберите пользователя в таблице.", "Пользователи", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (row.SessionOnly)
        {
            AppMessageBox.Show("Это только имя из сеанса, отдельной учётной записи в списке нет.", "Пользователи", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!RolesConfig.CanManageUser(_services.Cfg.CurrentRole(), row.Record.Role))
        {
            _host.ShowStatus("Удалять супер-администратора может только супер-администратор.", category: NotificationCategory.SettingsChanged);
            return;
        }

        var confirm = AppMessageBox.Show(
            $"Удалить пользователя «{row.AdLogin}» из ростера?\n\nПри следующем входе по AD он будет создан заново с ролью «Наладчик».",
            "Удаление пользователя", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        _services.Db.DeleteAppUser(row.Record.Id!.Value);
        LoadUsersTab();
        _host.ShowStatus($"Пользователь «{row.AdLogin}» удалён", category: NotificationCategory.SettingsChanged);
    }

    private void KeepArchives_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingGeneral) return;
        var on = KeepArchivesCheck.IsChecked == true;
        if (on == _services.Cfg.KeepArchives()) return;

        _services.Cfg.Set("keep_archives", on ? "true" : "false");
        _host.ShowStatus(on ? "Архивы будут храниться после извлечения" : "Архивы будут удаляться после извлечения", category: NotificationCategory.SettingsChanged);
    }

    // ── Иерархия ──────────────────────────────────────────────────────────────

    /// <summary>Галочка автоматической диагностики — одна на слепок диска и журнал приложения
    /// (см. ConfigService.AutoDiagnosticsEnabled). Загружается вместе с остальной вкладкой; флаг
    /// _loadingGeneral гасит обработчик, чтобы проставление галочки кодом не выглядело как выбор
    /// человека и не писало настройку обратно.</summary>
    private void AutoDiagnostics_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingGeneral) return;
        _services.Cfg.SetAutoDiagnosticsEnabled(AutoDiagnosticsCheck.IsChecked == true);
    }

    private void LoadHierarchy()
    {
        _loadingGeneral = true;
        try { AutoDiagnosticsCheck.IsChecked = _services.Cfg.AutoDiagnosticsEnabled(); }
        finally { _loadingGeneral = false; }

        var groups = _services.Db.GetAllEquipmentGroups();
        var hierarchyRows = new List<HierarchyRow>();
        foreach (var g in groups)
        {
            var subtypes = _services.Db.GetSubtypesForGroup(g.Id!.Value);
            // Тип без подтипов — тоже строка (см. HierarchyRow): иначе он невидим здесь, но виден в
            // «Загрузке ПО», и удалить его из интерфейса нечем.
            if (subtypes.Count == 0)
                hierarchyRows.Add(new HierarchyRow { Group = g, Subtype = null });
            else
                hierarchyRows.AddRange(subtypes.Select(s => new HierarchyRow { Group = g, Subtype = s, NoInstruction = s.NoInstruction }));
        }
        HierarchyGrid.ItemsSource = hierarchyRows;

        var prevSelection = ControllersGrid.SelectedItem is ControllerModRow prevRow
            ? (prevRow.ControllerId, prevRow.ModificationId)
            : ((int, int?)?)null;

        var controllers = _services.Db.GetAllControllerModels();
        var ctrlRows = new List<ControllerModRow>();
        foreach (var c in controllers)
        {
            var mods = _services.Db.GetModificationsForController(c.Id!.Value);
            if (mods.Count == 0)
            {
                ctrlRows.Add(new ControllerModRow
                {
                    ControllerId = c.Id!.Value, ControllerName = c.Name, SortOrder = c.SortOrder,
                    DisplayName = "(нет модификаций)",
                });
            }
            else
            {
                foreach (var m in mods)
                {
                    ctrlRows.Add(new ControllerModRow
                    {
                        ControllerId = c.Id!.Value, ControllerName = c.Name, SortOrder = c.SortOrder,
                        ModificationId = m.Id, DisplayName = m.DisplayName, HwVersion = m.HwVersion, Description = m.Description,
                    });
                }
            }
        }
        ControllersGrid.ItemsSource = ctrlRows;
        if (prevSelection is not null)
        {
            var idx = ctrlRows.FindIndex(r => r.ControllerId == prevSelection.Value.Item1 && r.ModificationId == prevSelection.Value.Item2);
            if (idx >= 0) ControllersGrid.SelectedIndex = idx;
        }

        ManufList.ItemsSource = _services.Db.GetParamManufacturers();
        LoadParamGroups(null);

        ExtList.Items.Clear();
        foreach (var ext in _services.Db.GetAllowedExtensions())
            ExtList.Items.Add(new ListBoxItem { Content = $".{ext}", Tag = ext });

        ExtHmiList.Items.Clear();
        foreach (var ext in _services.Db.GetAllowedExtensionsHmi())
            ExtHmiList.Items.Add(new ListBoxItem { Content = $".{ext}", Tag = ext });

        ExtSchematicList.Items.Clear();
        foreach (var ext in _services.Db.GetAllowedExtensionsSchematic())
            ExtSchematicList.Items.Add(new ListBoxItem { Content = $".{ext}", Tag = ext });
    }

    /// <summary>A cabinet type can never exist without a subtype (see Database.EnsureEveryGroupHasSubtype),
    /// so creating a type always creates its first subtype in the same flow — there's no way to end
    /// up with an orphaned type via the UI. Use subtype name «—» for a type with no real subtype
    /// division.</summary>
    private void AddGroup_Click(object sender, RoutedEventArgs e)
    {
        var name = TextPromptDialog.Prompt(Window.GetWindow(this), "Добавить тип шкафа", "Название типа шкафа:");
        if (string.IsNullOrWhiteSpace(name)) return;
        var trimmedGroupName = name.Trim();
        if (_services.Db.GetAllEquipmentGroups().Any(g => string.Equals(g.Name, trimmedGroupName, StringComparison.OrdinalIgnoreCase)))
        {
            AppMessageBox.Show($"Тип шкафа «{trimmedGroupName}» уже существует.", "Тип шкафа", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var groupPrefixStr = TextPromptDialog.Prompt(Window.GetWindow(this), "Добавить тип шкафа", "Префикс типа (число):");
        if (!int.TryParse(groupPrefixStr, out var groupPrefix))
        {
            AppMessageBox.Show("Префикс должен быть числом.", "Тип шкафа", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_services.Db.GroupPrefixTaken(groupPrefix))
        {
            AppMessageBox.Show($"Префикс {groupPrefix} уже используется другим типом шкафа.", "Тип шкафа", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var subName = TextPromptDialog.Prompt(Window.GetWindow(this), "Первый подтип", "Название подтипа (напр. КПЧ, или — если подтипов нет):", "—");
        if (string.IsNullOrWhiteSpace(subName)) return;
        var subPrefixStr = TextPromptDialog.Prompt(Window.GetWindow(this), "Первый подтип", "Префикс подтипа (0 — если подтипов нет):", "0");
        if (!int.TryParse(subPrefixStr, out var subPrefix))
        {
            AppMessageBox.Show("Префикс должен быть числом.", "Подтип", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var groupId = _services.Db.UpsertEquipmentGroup(new EquipmentGroup { Name = trimmedGroupName, Prefix = groupPrefix, SortOrder = _services.Db.GetAllEquipmentGroups().Count + 1 });
        var trimmedSubName = subName.Trim();
        var folderName = trimmedSubName == "—" ? trimmedGroupName : $"{trimmedGroupName}-{trimmedSubName}";
        _services.Db.UpsertEquipmentSubtype(new EquipmentSubType { GroupId = groupId, Name = trimmedSubName, Prefix = subPrefix, FolderName = folderName, SortOrder = 1 });

        LoadHierarchy();
        AutoRebuild();
        _host.PushCatalogChange($"Тип шкафа добавлен: {trimmedGroupName} ({folderName})");
    }

    private void SubtypeHidden_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.DataContext is not HierarchyRow row) return;
        if (row.Subtype?.Id is not int id)
        {
            box.IsChecked = false;
            return;
        }

        var hidden = box.IsChecked == true;
        _services.Db.SetSubtypeHidden(id, hidden);
        row.Subtype.Hidden = hidden;
        _host.InvalidateSearchResults();
        _host.PushCatalogChange(hidden
            ? $"«{row.SubtypeName}»: показывать только по явному запросу"
            : $"«{row.SubtypeName}»: показывать в общем поиске");
    }

    /// <summary>"Переименовать тип/подтип"/"Изменить префикс типа/подтипа" used to be four separate
    /// buttons — they no longer fit the toolbar next to Добавить/Удалить, so double-clicking the
    /// relevant cell now does the same thing instead (Explorer/spreadsheet-style "double-click to
    /// edit this field"), routed by which column was actually clicked. Double-clicking any other
    /// column (Папка) falls back to renaming the subtype, the single most common edit.</summary>
    private void HierarchyGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!DataGridClickGuard.IsOverDataRow(e)) return;
        var cell = FindAncestor<DataGridCell>(e.OriginalSource as DependencyObject);
        switch (cell?.Column?.Header as string)
        {
            case "Тип шкафа": RenameGroup_Click(sender, e); break;
            case "Префикс типа": EditGroupPrefix_Click(sender, e); break;
            case "Подтип": RenameSubtype_Click(sender, e); break;
            case "Префикс подтипа": EditSubtypePrefix_Click(sender, e); break;
            // Галочка обрабатывает свои клики сама. Без этой строки двойной клик по ней попадал бы в
            // default и поверх двух переключений открывал окно переименования подтипа.
            case "По запросу":
            case "Инструкции не будет": break;
            default: RenameSubtype_Click(sender, e); break;
        }
    }

    /// <summary>Отметка «на этот шкаф инструкции не будет» — рациональные шкафы (см.
    /// EquipmentSubType.NoInstruction, StubKind.NotPlanned). Пишется сразу по клику: это переключатель
    /// на два положения, диалог с «Сохранить» был бы лишним шагом.
    ///
    /// ⚠️ Вместе с отметкой заводится ОДНА-НА-ВСЕХ страница в корне диска и уходит на хостинг. Иначе
    /// признак наполовину мёртв: наклейка такого шкафа ведёт именно на неё, а окно QR подставляет её
    /// только когда файл РЕАЛЬНО лежит (SearchView.NotPlannedPageFor) — нет файла, и наклейка повела бы
    /// в пустоту. Сама по себе страница появлялась лишь при обходе диска или по «Перезалить всё», то
    /// есть неизвестно когда, а галочку ставят ровно затем, чтобы напечатать наклейку.
    ///
    /// Снятие отметки страницу НЕ удаляет: на других подтипах она может быть ещё нужна, а её адрес уже
    /// напечатан на наклейках.</summary>
    private void SubtypeNoInstruction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.DataContext is not HierarchyRow row) return;

        if (row.Subtype?.Id is not int subtypeId)
        {
            box.IsChecked = false;
            AppMessageBox.Show("У этого типа шкафа ещё нет подтипов — отмечать нечего.",
                "Инструкции не будет", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var value = box.IsChecked == true;
        _services.Db.SetSubtypeNoInstruction(subtypeId, value);
        row.NoInstruction = value;
        row.Subtype.NoInstruction = value;

        _host.PushCatalogChange(value
            ? $"«{row.SubtypeName}»: инструкции не будет, наклейки ведут на страницу сервиса"
            : $"«{row.SubtypeName}»: отметка «инструкции не будет» снята");

        if (!value) return;

        var root = _services.Cfg.RootPath();
        var stubs = _services.StubWriter();
        var publisher = _services.Publisher();
        _ = Task.Run(() =>
        {
            var warnings = new List<string>();
            string message;
            try
            {
                var action = InstructionStub.EnsureShared(root, stubs, warnings, publisher);
                message = warnings.Count > 0
                    ? warnings[0]
                    : action == StubAction.None
                        ? "Страница «Инструкции не будет» уже на месте"
                        : "Страница «Инструкции не будет» готова — на диске и на хостинге";
            }
            catch (Exception ex)
            {
                message = $"Страницу «Инструкции не будет» подготовить не удалось: {ex.Message}";
            }
            Dispatcher.BeginInvoke(new Action(() => _host.ShowStatus(message, category: NotificationCategory.SettingsChanged)));
        });
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match) return match;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private void EditGroupPrefix_Click(object sender, RoutedEventArgs e)
    {
        if (HierarchyGrid.SelectedItem is not HierarchyRow row)
        {
            AppMessageBox.Show("Выберите строку с типом шкафа.", "Тип шкафа", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var group = row.Group;
        var prefixStr = TextPromptDialog.Prompt(Window.GetWindow(this), "Изменить префикс типа",
            $"Префикс типа «{group.Name}» (число):", group.Prefix.ToString());
        if (prefixStr is null) return;
        if (!int.TryParse(prefixStr, out var prefix))
        {
            AppMessageBox.Show("Префикс должен быть числом.", "Тип шкафа", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (prefix != group.Prefix && _services.Db.GroupPrefixTaken(prefix, group.Id))
        {
            AppMessageBox.Show($"Префикс {prefix} уже используется другим типом шкафа.", "Тип шкафа", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _services.Db.UpsertEquipmentGroup(new EquipmentGroup { Name = group.Name, Prefix = prefix, SortOrder = group.SortOrder });
        LoadHierarchy();
        _host.PushCatalogChange($"Префикс типа «{group.Name}» изменён на {prefix}");
    }

    /// <summary>Unlike the prefix (a DB-only value), the group's Name is also its on-disk folder
    /// name — read live by HierarchyService every time it builds a path — so this moves the real
    /// folder (both ПО and Параметры trees) and remaps every already-uploaded firmware/param file's
    /// stored path before touching the DB row, and refuses the rename entirely if either move fails.</summary>
    private void RenameGroup_Click(object sender, RoutedEventArgs e)
    {
        if (HierarchyGrid.SelectedItem is not HierarchyRow row)
        {
            AppMessageBox.Show("Выберите строку с типом шкафа.", "Тип шкафа", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var group = row.Group;
        var name = TextPromptDialog.Prompt(Window.GetWindow(this), "Переименовать тип шкафа",
            $"Новое название для «{group.Name}»:", group.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        var trimmed = name.Trim();
        if (trimmed == group.Name) return;

        if (_services.Db.GroupNameTaken(trimmed, group.Id))
        {
            AppMessageBox.Show($"Тип шкафа «{trimmed}» уже существует.", "Тип шкафа", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var root = _services.Cfg.RootPath();
        if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
        {
            var result = _services.Hierarchy.RenameGroupFolder(root, group.Name, trimmed);
            if (!result.Ok)
            {
                AppMessageBox.Show($"Не удалось переименовать папку на диске:\n{result.Error}\n\nПереименование отменено.",
                    "Тип шкафа", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        _services.Db.RenameEquipmentGroup(group.Id!.Value, trimmed);
        LoadHierarchy();
        _host.PushCatalogChange($"Тип шкафа переименован: «{group.Name}» → «{trimmed}»");
    }

    private void AddSubtype_Click(object sender, RoutedEventArgs e)
    {
        if (HierarchyGrid.SelectedItem is not HierarchyRow selected)
        {
            AppMessageBox.Show("Сначала выберите строку с типом шкафа, к которому нужно добавить подтип.", "Подтип", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var group = selected.Group;
        var name = TextPromptDialog.Prompt(Window.GetWindow(this), "Добавить подтип", $"Название подтипа для «{group.Name}» (напр. КПЧ):");
        if (string.IsNullOrWhiteSpace(name)) return;
        var trimmedName = name.Trim();
        if (_services.Db.GetSubtypesForGroup(group.Id!.Value).Any(s => string.Equals(s.Name, trimmedName, StringComparison.OrdinalIgnoreCase)))
        {
            AppMessageBox.Show($"Подтип «{trimmedName}» уже есть у типа «{group.Name}».", "Подтип", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var prefixStr = TextPromptDialog.Prompt(Window.GetWindow(this), "Добавить подтип", "Префикс подтипа (число):");
        if (!int.TryParse(prefixStr, out var prefix))
        {
            AppMessageBox.Show("Префикс должен быть числом.", "Подтип", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_services.Db.SubtypePrefixTakenInGroup(group.Id!.Value, prefix))
        {
            AppMessageBox.Show($"Префикс {prefix} уже используется другим подтипом типа «{group.Name}».", "Подтип", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var folderName = trimmedName == "—" ? group.Name : $"{group.Name}-{trimmedName}";
        _services.Db.UpsertEquipmentSubtype(new EquipmentSubType
        {
            GroupId = group.Id!.Value,
            Name = trimmedName,
            Prefix = prefix,
            FolderName = folderName,
            SortOrder = _services.Db.GetSubtypesForGroup(group.Id!.Value).Count + 1,
        });
        LoadHierarchy();
        AutoRebuild();
        _host.PushCatalogChange($"Подтип добавлен: {folderName}");
    }

    private void EditSubtypePrefix_Click(object sender, RoutedEventArgs e)
    {
        if (HierarchyGrid.SelectedItem is not HierarchyRow row || row.Subtype is null)
        {
            AppMessageBox.Show("Выберите подтип.", "Подтип", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var prefixStr = TextPromptDialog.Prompt(Window.GetWindow(this), "Изменить префикс подтипа",
            $"Префикс для «{row.FolderName}» (0 — если подтипов нет):", row.Subtype.Prefix.ToString());
        if (prefixStr is null) return;
        if (!int.TryParse(prefixStr, out var prefix))
        {
            AppMessageBox.Show("Префикс должен быть числом.", "Подтип", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (prefix != row.Subtype.Prefix && _services.Db.SubtypePrefixTakenInGroup(row.Subtype.GroupId, prefix, row.Subtype.Id))
        {
            AppMessageBox.Show($"Префикс {prefix} уже используется другим подтипом типа «{row.GroupName}».", "Подтип", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _services.Db.UpsertEquipmentSubtype(new EquipmentSubType
        {
            GroupId = row.Subtype.GroupId,
            Name = row.Subtype.Name,
            Prefix = prefix,
            FolderName = row.Subtype.FolderName,
            SortOrder = row.Subtype.SortOrder,
        });
        LoadHierarchy();
        _host.PushCatalogChange($"Префикс подтипа «{row.FolderName}» изменён на {prefix}");
    }

    /// <summary>Same disk-folder-move reasoning as RenameGroup_Click. Not offered for the "—"
    /// placeholder subtype (Database.EnsureEveryGroupHasSubtype) — it has no folder segment of its
    /// own, so there's nothing meaningful to rename.</summary>
    private void RenameSubtype_Click(object sender, RoutedEventArgs e)
    {
        if (HierarchyGrid.SelectedItem is not HierarchyRow row || row.Subtype is null)
        {
            AppMessageBox.Show("Выберите подтип.", "Подтип", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (row.Subtype.Name == "—")
        {
            AppMessageBox.Show("У этого типа шкафа нет подтипов — переименовывать нечего.", "Подтип", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var name = TextPromptDialog.Prompt(Window.GetWindow(this), "Переименовать подтип",
            $"Новое название подтипа для «{row.GroupName}»:", row.Subtype.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        var trimmed = name.Trim();
        if (trimmed == row.Subtype.Name) return;

        if (_services.Db.SubtypeNameTakenInGroup(row.Subtype.GroupId, trimmed, row.Subtype.Id))
        {
            AppMessageBox.Show($"Подтип «{trimmed}» уже есть у типа «{row.GroupName}».", "Подтип", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var root = _services.Cfg.RootPath();
        if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
        {
            var result = _services.Hierarchy.RenameSubtypeFolder(root, row.GroupName, row.Subtype.Name, trimmed);
            if (!result.Ok)
            {
                AppMessageBox.Show($"Не удалось переименовать папку на диске:\n{result.Error}\n\nПереименование отменено.",
                    "Подтип", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        var newFolderName = $"{row.GroupName}-{trimmed}";
        _services.Db.RenameEquipmentSubtype(row.Subtype.Id!.Value, trimmed, newFolderName);
        LoadHierarchy();
        _host.PushCatalogChange($"Подтип переименован: «{row.Subtype.Name}» → «{trimmed}»");
    }

    /// <summary>Deletes the subtype in the selected row. A group can't be left without any subtype
    /// (see Database.EnsureEveryGroupHasSubtype), so deleting the last remaining subtype of a group
    /// asks to delete the whole type instead of silently leaving/recreating an orphaned one.</summary>
    private void DeleteSubtype_Click(object sender, RoutedEventArgs e)
    {
        if (HierarchyGrid.SelectedItem is not HierarchyRow row)
        {
            AppMessageBox.Show("Выберите строку для удаления.", "Удаление", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Тип без подтипов (см. HierarchyRow) — удалять нечего, кроме самого типа.
        if (row.Subtype is null)
        {
            var replyGroup = AppMessageBox.Show(
                $"У типа «{row.GroupName}» нет ни одного подтипа. Удалить сам тип шкафа?",
                "Удалить тип шкафа", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (replyGroup != MessageBoxResult.Yes) return;

            _services.Db.DeleteEquipmentGroup(row.Group.Id!.Value);
            LoadHierarchy();
            MoveDeletedFolder(row.GroupName);
            _host.PushCatalogChange($"Тип шкафа «{row.GroupName}» удалён");
            return;
        }

        var isLastSubtype = _services.Db.CountSubtypesForGroup(row.Subtype.GroupId) <= 1;
        if (isLastSubtype)
        {
            var reply = AppMessageBox.Show(
                $"«{row.SubtypeName}» — последний подтип типа «{row.GroupName}». Тип шкафа не может остаться без подтипа.\n\nУдалить весь тип «{row.GroupName}» вместе с ним?",
                "Удалить тип шкафа", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (reply != MessageBoxResult.Yes) return;

            _services.Db.DeleteEquipmentGroup(row.Subtype.GroupId);
            LoadHierarchy();
            MoveDeletedFolder(row.GroupName);
            _host.PushCatalogChange($"Тип шкафа «{row.GroupName}» удалён");
            return;
        }

        var replySub = AppMessageBox.Show($"Удалить подтип «{row.FolderName}»?", "Удалить подтип",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (replySub != MessageBoxResult.Yes) return;

        _services.Db.DeleteEquipmentSubtype(row.Subtype.Id!.Value);
        LoadHierarchy();
        MoveDeletedFolder(row.FolderName);
        _host.PushCatalogChange($"Подтип «{row.FolderName}» удалён");
    }

    private void AddController_Click(object sender, RoutedEventArgs e)
    {
        var name = TextPromptDialog.Prompt(Window.GetWindow(this), "Добавить контроллер", "Название (напр. SMH6):");
        if (string.IsNullOrWhiteSpace(name)) return;
        var upper = name.Trim().ToUpperInvariant();
        _services.Db.UpsertControllerModel(new ControllerModel { Name = upper, SortOrder = ControllersGrid.Items.Count + 1 });
        LoadHierarchy();
        AutoRebuild();
        _host.PushCatalogChange($"Контроллер добавлен: {upper}");
    }

    private void AddModification_Click(object sender, RoutedEventArgs e)
    {
        if (ControllersGrid.SelectedItem is not ControllerModRow row)
        {
            AppMessageBox.Show("Выберите контроллер в таблице выше.", "Модификация", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new AddModificationDialog(row.ControllerName) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;

        _services.Db.AddControllerModification(row.ControllerId, dlg.ModName, dlg.HwVersion, dlg.Description);
        LoadHierarchy();
        _host.PushCatalogChange($"Модификация добавлена: {dlg.ModName}");
        _host.ShowStatus($"Модификация добавлена: {dlg.ModName} (hw{dlg.HwVersion})", category: NotificationCategory.HierarchyChanged);
    }

    private void ControllersGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!DataGridClickGuard.IsOverDataRow(e)) return;
        if (ControllersGrid.SelectedItem is not ControllerModRow row) return;

        // Строка-контроллер без модификаций — правится только имя типа.
        if (row.ModificationId is not int modId)
        {
            var newName = TextPromptDialog.Prompt(Window.GetWindow(this), "Переименовать контроллер", "Название:", row.ControllerName);
            if (string.IsNullOrWhiteSpace(newName)) return;
            var upperName = newName.Trim().ToUpperInvariant();
            if (upperName == row.ControllerName) return;

            var root0 = _services.Cfg.RootPath();
            if (!string.IsNullOrEmpty(root0) && Directory.Exists(root0))
            {
                var moved = _services.Hierarchy.RenameControllerFolders(root0, row.ControllerName, upperName);
                if (!moved.Ok)
                {
                    AppMessageBox.Show($"Не удалось переименовать папки контроллера на диске:\n{moved.Error}\n\nПереименование отменено.",
                        "Контроллер", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            _services.Db.UpdateControllerModelName(row.ControllerId, upperName);
            LoadHierarchy();
            AutoRebuild();
            _host.PushCatalogChange($"Контроллер переименован: «{row.ControllerName}» → «{upperName}»");
            _host.ShowStatus($"Контроллер переименован: {upperName}", category: NotificationCategory.HierarchyChanged);
            return;
        }

        // Строка-модификация — полноценная правка (тип / название / hw / описание).
        var controllers = _services.Db.GetAllControllerModels();
        var loadedCount = _services.Db.GetFwVersionsByControllerAndHw(row.ControllerId, row.HwVersion).Count;
        var hint = loadedCount > 0
            ? $"Уже загружено прошивок с hw{row.HwVersion}: {loadedCount}. При смене hw будет предложено переписать их (с переименованием папок на диске)."
            : null;

        var dlg = new AddModificationDialog(controllers, row.ControllerId, row.DisplayName, row.HwVersion, row.Description, hint)
            { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;

        var newCtrlId = dlg.SelectedControllerId ?? row.ControllerId;
        var hwChanged = dlg.HwVersion != row.HwVersion;
        var ctrlChanged = newCtrlId != row.ControllerId;

        _services.Db.UpdateControllerModification(modId, newCtrlId, dlg.ModName, dlg.HwVersion, dlg.Description);

        // Переписывание уже загруженных прошивок предлагаем только когда сменился именно hw и контроллер
        // остался прежним — перенос модификации к другому типу это отдельная редкая правка справочника,
        // её файлы на диске трогать не станем без явного сценария.
        if (hwChanged && !ctrlChanged && loadedCount > 0)
        {
            var ask = AppMessageBox.Show(
                $"Найдено уже загруженных прошивок с hw{row.HwVersion} для «{row.ControllerName}»: {loadedCount}.\n\n" +
                $"Переписать их на hw{dlg.HwVersion} (переименовать папки версий на диске)?",
                "Переписать hw прошивок", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
            if (ask == MessageBoxResult.Yes)
            {
                var root = _services.Cfg.RootPath();
                var res = _services.Hierarchy.RewriteControllerHwVersion(root, row.ControllerId, row.HwVersion, dlg.HwVersion);
                if (res.Errors.Count > 0)
                    AppMessageBox.Show(
                        $"Переписано версий: {res.UpdatedRows}.\nНе удалось: {res.Errors.Count}.\n\n" + string.Join("\n", res.Errors),
                        "Переписать hw", MessageBoxButton.OK, MessageBoxImage.Warning);
                _host.ShowStatus($"hw прошивок переписан: {res.UpdatedRows} версий (hw{row.HwVersion} → hw{dlg.HwVersion})",
                    category: NotificationCategory.HierarchyChanged);

                // Рассылаем переписывание hw как ЯВНУЮ операцию-переименование: без этого смена hw
                // едет как обычный дифф строк fw_versions (hw зашит в version_raw = натуральный ключ),
                // и у коллег старая строка остаётся фантомом «нет папки на диске», а новая вставляется
                // дублем (ровно то, на что жаловались). Событие проигрывают остальные машины у себя
                // (ConfigSyncService.ReplayHwRewrites), переименовывая свои строки/папки, а не плодя
                // дубли. Отметку времени тут же ставим и своим watermark — чтобы не проиграть своё же.
                var ctrlSyncId = _services.Db.GetControllerSyncId(row.ControllerId);
                if (!string.IsNullOrEmpty(ctrlSyncId))
                {
                    var ts = Database.NowIsoPreciseTs();
                    _services.Db.RecordHwRewrite(ctrlSyncId, row.ControllerName, row.HwVersion, dlg.HwVersion, ts, _services.CurrentUserName);
                    _services.Cfg.SetHwRewriteAppliedAt(ts);
                    _host.PushCatalogChange($"Переписан hw прошивок: {row.ControllerName} hw{row.HwVersion} → hw{dlg.HwVersion} ({res.UpdatedRows} версий)",
                        category: NotificationCategory.FirmwareCatalogChanged);
                }
            }
        }

        LoadHierarchy();
        _host.PushCatalogChange($"Модификация изменена: {dlg.ModName} (hw{dlg.HwVersion})");
        _host.ShowStatus($"Модификация обновлена: {dlg.ModName} (hw{dlg.HwVersion})", category: NotificationCategory.HierarchyChanged);
    }

    private void DeleteControllerRow_Click(object sender, RoutedEventArgs e)
    {
        if (ControllersGrid.SelectedItem is not ControllerModRow row)
        {
            AppMessageBox.Show("Выберите строку в таблице.", "Удаление", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (row.ModificationId is int modId)
        {
            var reply = AppMessageBox.Show($"Удалить модификацию «{row.DisplayName}» (hw{row.HwVersion})?", "Удалить модификацию",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (reply != MessageBoxResult.Yes) return;

            _services.Db.DeleteControllerModification(modId);
            LoadHierarchy();
            _host.PushCatalogChange($"Модификация «{row.DisplayName}» удалена");
            return;
        }

        var replyCtrl = AppMessageBox.Show($"Удалить тип контроллера «{row.ControllerName}»?", "Удалить контроллер",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (replyCtrl != MessageBoxResult.Yes) return;

        _services.Db.DeleteControllerModel(row.ControllerId);
        LoadHierarchy();
        MoveDeletedFolder(row.ControllerName);
        _host.PushCatalogChange($"Контроллер «{row.ControllerName}» удалён");
    }

    private void AddManufacturer_Click(object sender, RoutedEventArgs e)
    {
        var name = TextPromptDialog.Prompt(Window.GetWindow(this), "Добавить производителя", "Название:");
        if (string.IsNullOrWhiteSpace(name)) return;
        _services.Db.AddParamManufacturer(name.Trim());
        LoadHierarchy();
        AutoRebuild();
        _host.PushCatalogChange($"Производитель ПЧ/УПП добавлен: {name.Trim()}");
    }

    private void DeleteManufacturer_Click(object sender, RoutedEventArgs e)
    {
        if (ManufList.SelectedItem is not string name)
        {
            AppMessageBox.Show("Выберите производителя.", "Производитель", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var reply = AppMessageBox.Show($"Удалить производителя «{name}»?", "Удалить производителя",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        _services.Db.DeleteParamManufacturer(name);
        LoadHierarchy();
        MoveDeletedFolder(name);
        _host.PushCatalogChange($"Производитель ПЧ/УПП «{name}» удалён");
    }

    // ── Группы параметров ПЧ/УПП ─────────────────────────────────────────────
    //
    // Справочник разделов таблицы параметров. До этого его правила только миграция: интерфейса не
    // было вообще, и «поля в выпадающих списках» документа были неизменяемы. Вся логика — в
    // Core/Services/ParamGroupEditing.cs под тестами; здесь только показ и вопросы человеку.

    /// <summary>Перечитать список групп, сохранив выделение по НАЗВАНИЮ (а не по номеру строки):
    /// перестановка меняет как раз номер, и по нему выделение уезжало бы на соседнюю группу.</summary>
    private void LoadParamGroups(string? select)
    {
        var groups = _services.Db.GetParamGroups();
        var keep = select ?? ParamGroupList.SelectedItem as string;
        ParamGroupList.ItemsSource = groups;
        if (keep is not null)
            ParamGroupList.SelectedItem = groups.FirstOrDefault(g =>
                string.Equals(g, keep, StringComparison.OrdinalIgnoreCase));

        ParamGroupHint.Text = $"Групп: {groups.Count}. Порядок сверху вниз — порядок разделов в таблице параметров.";
    }

    /// <summary>Показать итог правки справочника: отказ — окном, удача — строкой состояния и
    /// толчком отправки конфига (справочник ездит в общем конфиге, как производители и теги).</summary>
    private bool ShowParamGroupResult(ParamGroupEditing.Result result)
    {
        if (!result.Ok)
        {
            AppMessageBox.Show(result.Message, "Группы параметров", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        _host.PushCatalogChange(result.Message);
        return true;
    }

    private void AddParamGroup_Click(object sender, RoutedEventArgs e)
    {
        var name = TextPromptDialog.Prompt(Window.GetWindow(this), "Добавить группу параметров",
            "Название раздела таблицы: «Насос», «Пожарный режим»:");
        if (name is null) return;

        var result = ParamGroupEditing.Add(_services.Db, name);
        if (!ShowParamGroupResult(result)) return;
        LoadParamGroups(name.Trim());
    }

    private void RenameParamGroup_Click(object sender, RoutedEventArgs e)
    {
        if (ParamGroupList.SelectedItem is not string source)
        {
            AppMessageBox.Show("Выберите группу.", "Группы параметров", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var used = ParamGroupEditing.UsedBy(_services.Db, source);
        var hint = used == 0
            ? "Этой группой пока не помечена ни одна строка."
            : $"Этой группой помечено строк: {used}. Подпись поправится и в них — но только на этой машине: "
              + "строки уже сохранённой редакции по машинам не переписываются, и у коллег в их копиях останется прежнее имя.";

        var name = TextPromptDialog.Prompt(Window.GetWindow(this), "Переименовать группу",
            $"Новое название вместо «{source}».\n{hint}", source);
        if (name is null) return;

        var result = ParamGroupEditing.Rename(_services.Db, source, name);
        if (!ShowParamGroupResult(result)) return;
        LoadParamGroups(name.Trim());
    }

    private void MoveParamGroupUp_Click(object sender, RoutedEventArgs e) => MoveParamGroup(-1);

    private void MoveParamGroupDown_Click(object sender, RoutedEventArgs e) => MoveParamGroup(+1);

    private void MoveParamGroup(int delta)
    {
        if (ParamGroupList.SelectedItem is not string source)
        {
            AppMessageBox.Show("Выберите группу.", "Группы параметров", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var result = ParamGroupEditing.Move(_services.Db, source, delta);
        if (!ShowParamGroupResult(result)) return;
        LoadParamGroups(source);
    }

    private void RemoveParamGroup_Click(object sender, RoutedEventArgs e)
    {
        if (ParamGroupList.SelectedItem is not string source)
        {
            AppMessageBox.Show("Выберите группу.", "Группы параметров", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var used = ParamGroupEditing.UsedBy(_services.Db, source);
        var tail = used == 0
            ? "Ни одна строка таблиц ею не помечена."
            : $"Ею помечено строк: {used}. Подпись у них останется — группа лежит в строке текстом, а не ссылкой, "
              + "но своего места в порядке показа эти строки лишатся.";

        var reply = AppMessageBox.Show($"Убрать группу «{source}» из справочника?\n\n{tail}",
            "Группы параметров", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        var result = ParamGroupEditing.Remove(_services.Db, source);
        if (!ShowParamGroupResult(result)) return;
        LoadParamGroups(null);
    }

    private void ResetParamGroupOrder_Click(object sender, RoutedEventArgs e)
    {
        var reply = AppMessageBox.Show(
            "Вернуть заводской порядок групп?\n\nНазвания не изменятся: переставятся только места. "
            + "Свои группы останутся, но уедут в конец — перед «Сбросом до заводских».",
            "Группы параметров", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        var result = ParamGroupEditing.ResetToDefaults(_services.Db);
        if (!ShowParamGroupResult(result)) return;
        LoadParamGroups(null);
    }

    private void AddExtension_Click(object sender, RoutedEventArgs e)
    {
        var ext = ExtInput.Text.Trim();
        if (string.IsNullOrEmpty(ext)) return;
        _services.Db.AddAllowedExtension(ext);
        ExtInput.Text = "";
        LoadHierarchy();
        _host.PushCatalogChange($"Расширение добавлено: .{ext.ToLowerInvariant().TrimStart('.')}");
    }

    private void DeleteExtension_Click(object sender, RoutedEventArgs e)
    {
        if (ExtList.SelectedItem is not ListBoxItem item || item.Tag is not string ext)
        {
            AppMessageBox.Show("Выберите расширение.", "Расширение", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var reply = AppMessageBox.Show($"Удалить расширение «.{ext}» из списка?", "Удалить расширение",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        _services.Db.RemoveAllowedExtension(ext);
        LoadHierarchy();
        _host.PushCatalogChange($"Расширение «.{ext}» удалено");
    }

    private void AddExtensionHmi_Click(object sender, RoutedEventArgs e)
    {
        var ext = ExtHmiInput.Text.Trim();
        if (string.IsNullOrEmpty(ext)) return;
        _services.Db.AddAllowedExtensionHmi(ext);
        ExtHmiInput.Text = "";
        LoadHierarchy();
        _host.PushCatalogChange($"Расширение HMI добавлено: .{ext.ToLowerInvariant().TrimStart('.')}");
    }

    private void DeleteExtensionHmi_Click(object sender, RoutedEventArgs e)
    {
        if (ExtHmiList.SelectedItem is not ListBoxItem item || item.Tag is not string ext)
        {
            AppMessageBox.Show("Выберите расширение.", "Расширение HMI", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var reply = AppMessageBox.Show($"Удалить расширение HMI «.{ext}» из списка?", "Удалить расширение HMI",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        _services.Db.RemoveAllowedExtensionHmi(ext);
        LoadHierarchy();
        _host.PushCatalogChange($"Расширение HMI «.{ext}» удалено");
    }

    private void AddExtensionSchematic_Click(object sender, RoutedEventArgs e)
    {
        var ext = ExtSchematicInput.Text.Trim();
        if (string.IsNullOrEmpty(ext)) return;
        _services.Db.AddAllowedExtensionSchematic(ext);
        ExtSchematicInput.Text = "";
        LoadHierarchy();
        _host.PushCatalogChange($"Расширение поиска схем добавлено: .{ext.ToLowerInvariant().TrimStart('.')}");
    }

    private void DeleteExtensionSchematic_Click(object sender, RoutedEventArgs e)
    {
        if (ExtSchematicList.SelectedItem is not ListBoxItem item || item.Tag is not string ext)
        {
            AppMessageBox.Show("Выберите расширение.", "Расширение поиска схем", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var reply = AppMessageBox.Show($"Удалить расширение поиска схем «.{ext}» из списка?", "Удалить расширение",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        _services.Db.RemoveAllowedExtensionSchematic(ext);
        LoadHierarchy();
        _host.PushCatalogChange($"Расширение поиска схем «.{ext}» удалено");
    }

    private async void RebuildHierarchy_Click(object sender, RoutedEventArgs e)
    {
        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            AppMessageBox.Show("Сетевой диск недоступен.", "Иерархия", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // План по БД здесь, создание сотен папок на сетевом диске — в фоне (см. HierarchyService,
        // блок про двухфазные операции): окно во время этого больше не «висит».
        var plan = _services.Hierarchy.PlanStructure(root);
        EnsureStructureResult result;
        // Заглушка «Инструкция в разработке» — там же, где создаются папки: см. InstructionStub и
        // ту же связку в MainWindowViewModel.EnsureHierarchyAsync.
        var stubs = _services.StubWriter();
        using (_host.BeginBusy("Проверка структуры диска…"))
            result = await Task.Run(() => HierarchyService.ApplyStructurePlan(plan, stubs));
        if (result.Errors.Count > 0)
            AppMessageBox.Show(string.Join("\n", result.Errors.Take(10)), "Ошибки", MessageBoxButton.OK, MessageBoxImage.Warning);
        else
            AppMessageBox.Show($"Создано папок: {result.CreatedCount}", "Структура диска", MessageBoxButton.OK, MessageBoxImage.Information);
        _host.ShowStatus($"Структура обновлена: {result.CreatedCount} папок", category: NotificationCategory.DiskMaintenance);
        UnknownFilesDialog.ReportStructureUnknowns(_services, _host, root, result);
    }

    /// <summary>Разовая перестройка уже накопленного диска (DiskMigrationDialog). Отдельно от
    /// «Пересоздать структуру диска» выше: та только СОЗДАЁТ недостающие папки и ничего не двигает,
    /// а эта переименовывает файлы и переносит инструкции — то есть меняет то, что уже лежит.
    /// Список версий окно берёт из БД само; после закрытия перечитываем вкладку «Прошивки», потому
    /// что имена файлов у записей могли поменяться.</summary>
    /// <summary>Открытое окно перестройки. Оно больше не модальное, поэтому «нажали кнопку
    /// второй раз» перестало быть невозможным: без этой ссылки на экране оказались бы два окна
    /// с двумя планами, и второе из них — заведомо устаревшим.</summary>
    private DiskMigrationDialog? _migrationWindow;

    /// <summary>Открытое окно разбора старого диска — по той же причине, что и _migrationWindow
    /// выше: окно немодальное, а в нём лежит ручная разметка найденного, которую нельзя
    /// продублировать вторым окном.</summary>
    private LegacyImportDialog? _legacyWindow;

    /// <summary>СНЯТЬ СЛЕПОК ДИСКА ПРЯМО СЕЙЧАС (docs/disk-snapshot.md).
    ///
    /// Отдельного окна у операции нет намеренно: показывать тут нечего — ни плана, ни выбора, ни
    /// решений. Поэтому кнопка гаснет, рядом идёт строка хода, а работа уходит в фоновый поток:
    /// обход сетевого дерева — это тысячи обращений к шаре, и держать на них поток интерфейса
    /// нельзя.
    ///
    /// Право на запуск берётся у LongOperationRegistry, а не «кнопка же погашена»: кнопка гаснет
    /// только на ЭТОЙ странице, а перестройка диска запускается с другой — и опись, снятая посреди
    /// переезда файлов, была бы описью половины переезда.</summary>
    private async void DiskSnapshot_Click(object sender, RoutedEventArgs e)
    {
        if (!_services.Operations.TryBegin(LongOperationKind.DiskSnapshot,
                LongOperationSubject.None, "Слепок диска", out var lease, out var refusal))
        {
            MessageBox.Show(Window.GetWindow(this), refusal, "Слепок диска",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        DiskSnapshotBtn.IsEnabled = false;
        DiskSnapshotStatus.Text = "обхожу диск…";
        try
        {
            var root = _services.Cfg.RootPath();
            var url = _services.Cfg.DiagnosticsDropUrl();
            var code = _services.Cfg.DiagnosticsDropCode();
            // Progress отдаёт отчёт обратно в поток интерфейса сам — он захватывает контекст
            // синхронизации в момент создания, то есть здесь.
            var progress = new Progress<string>(text => DiskSnapshotStatus.Text = text);

            var result = await Task.Run(() => DiskSnapshotService.SendToDropAsync(
                _services.Db, root, System.Environment.MachineName,
                AppUpdateService.CurrentVersionText, url, code, progress));

            DiskSnapshotStatus.Text = result.Ok
                ? $"отправлено: {result.FileName}, {result.Bytes / 1024} КБ"
                : $"не отправлено: {result.Error}";
        }
        catch (System.Exception ex)
        {
            DiskSnapshotStatus.Text = "сорвалось: " + ex.Message;
        }
        finally
        {
            lease?.Dispose();
            DiskSnapshotBtn.IsEnabled = true;
        }
    }

    private void DiskMigration_Click(object sender, RoutedEventArgs e)
    {
        // Немодально: перестройка идёт минутами, и всё это время программой надо пользоваться.
        // Второй раз её не запустить — окно живёт в одном экземпляре, а самой работе право
        // выдаёт LongOperationRegistry (см. DiskMigrationDialog).
        if (_migrationWindow is { IsLoaded: true } opened)
        {
            if (opened.WindowState == WindowState.Minimized) opened.WindowState = WindowState.Normal;
            opened.Activate();
            return;
        }
        var dlg = new DiskMigrationDialog(_services, _host) { Owner = Window.GetWindow(this) };
        _migrationWindow = dlg;
        // Перечитывать вкладку «Прошивки» надо ПОСЛЕ работы окна, а не после его открытия: имена
        // файлов у записей меняет сама перестройка. Немодальное Show() возвращает управление сразу,
        // поэтому обновление переехало в Closed — иначе список так и остался бы со старыми именами.
        dlg.Closed += (_, _) =>
        {
            _migrationWindow = null;
            LoadFirmwareTab();
        };
        dlg.Show();
    }

    /// <summary>Разбор «дофайндеровского» диска (LegacyImportDialog): обход выбранной папки, поиск
    /// прошивок и построчный перенос отмеченного в структуру Финдера. Отдельно от перестройки выше:
    /// та приводит к правилам СВОЙ диск, а эта забирает чужое накопленное, ничего в нём не меняя.
    /// После закрытия перечитываем вкладку «Прошивки» — версий могло прибавиться.</summary>
    private void LegacyImport_Click(object sender, RoutedEventArgs e)
    {
        // Немодально — по той же причине, что и перестройка диска: разбор чужого дерева и перенос
        // идут десятками минут. Второе окно не заводим: в открытом лежит ручная разметка.
        if (_legacyWindow is { IsLoaded: true } opened)
        {
            if (opened.WindowState == WindowState.Minimized) opened.WindowState = WindowState.Normal;
            opened.Activate();
            return;
        }
        var dlg = new LegacyImportDialog(_services, _host) { Owner = Window.GetWindow(this) };
        _legacyWindow = dlg;
        // Тоже ПОСЛЕ работы окна: версии, которые перенесёт разбор, до его закрытия ещё не заведены.
        dlg.Closed += (_, _) =>
        {
            _legacyWindow = null;
            LoadFirmwareTab();
        };
        dlg.Show();
    }

    /// <summary>Локальная починка путей ОПЦ после переноса их внутрь контроллера
    /// (docs/hierarchy-rework-plan.md, этап 5 — единственный переезд, меняющий disk_path). Нужна на
    /// каждой машине отдельно, потому что путь у совпавшей записи импортом общего конфига не
    /// обновляется никогда: у всех, кроме запускавшего перестройку, ОПЦ-прошивки иначе молча стали бы
    /// «⚠ на диске не найдена». Обход диска — в фоне: у ОПЦ-записей путей сотни.</summary>
    private async void RepairOpcPaths_Click(object sender, RoutedEventArgs e)
    {
        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            AppMessageBox.Show("Сетевой диск недоступен.", "ОПЦ", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        HierarchyService.OpcRepairResult result;
        using (_host.BeginBusy("Ищем переехавшие ОПЦ…"))
            result = await Task.Run(() => _services.Hierarchy.RepairOpcDiskPaths(root));

        var text = result.Repaired == 0 && result.Unresolved == 0
            ? "Все ОПЦ-прошивки на месте — чинить нечего."
            : $"Путь исправлен у {result.Repaired} ОПЦ-прошивок." +
              (result.Unresolved > 0 ? $"\nНе нашлось новое место у {result.Unresolved} — они показаны ниже." : "") +
              (result.Details.Count > 0 ? "\n\n" + string.Join("\n", result.Details.Take(20)) : "");
        AppMessageBox.Show(text, "ОПЦ", MessageBoxButton.OK, MessageBoxImage.Information);
        _host.ShowStatus($"ОПЦ: путь исправлен у {result.Repaired}", category: NotificationCategory.DiskMaintenance);
        LoadFirmwareTab();
    }

    private async void SyncFwFromDisk_Click(object sender, RoutedEventArgs e)
    {
        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            AppMessageBox.Show("Сетевой диск недоступен.", "Синхронизация", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // Обход всех папок версий — единственная долгая часть, и она уходит в фоновый поток; записи
        // в БД по найденному делаются здесь же, на потоке интерфейса.
        var plan = _services.Hierarchy.PlanFwSync(root);
        FwDiskScan scan;
        using (_host.BeginSync("поиск прошивок на диске"))
            scan = await Task.Run(() => HierarchyService.ScanFwDisk(plan));
        var result = _services.Hierarchy.ImportFwCandidates(scan);
        if (!result.Ok)
        {
            var msg = result.Errors.Count > 0 ? string.Join("\n", result.Errors.Take(5)) : "Неизвестная ошибка";
            AppMessageBox.Show(msg, "Синхронизация", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            var summary = $"Добавлено версий: {result.Added}\nПропущено (уже есть): {result.Skipped}";
            var details = result.AddedItems.Count == 0
                ? ""
                : "\n\nЧто добавлено:\n" + string.Join("\n", result.AddedItems.Take(50))
                  + (result.AddedItems.Count > 50 ? $"\n… и ещё {result.AddedItems.Count - 50}" : "");
            AppMessageBox.Show(summary + details, "Синхронизация", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        LoadFirmwareTab();
        _host.ShowStatus($"Синхронизация завершена: +{result.Added} версий" + (result.AddedItems.Count > 0 ? " (" + string.Join(", ", result.AddedItems.Take(3)) + (result.AddedItems.Count > 3 ? "…" : "") + ")" : ""), category: NotificationCategory.ConfigExchange);
    }

    private async void ScanUnknown_Click(object sender, RoutedEventArgs e)
    {
        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            AppMessageBox.Show("Сетевой диск недоступен.", "Сканирование", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var names = _services.Hierarchy.SnapshotNames();
        List<UnknownEntry> unknown;
        using (_host.BeginBusy("Проверка диска на неизвестные файлы…"))
            unknown = await Task.Run(() => HierarchyService.ScanUnknownFiles(root, names));
        if (unknown.Count == 0)
        {
            AppMessageBox.Show("Неизвестных файлов/папок не найдено.", "Сканирование", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new UnknownFilesDialog(_services, root, unknown) { Owner = Window.GetWindow(this) };
        dlg.ShowDialog();
        _host.ShowStatus($"Перенесено: {dlg.Moved}, перемещено в раздел: {dlg.Reassigned}, удалено: {dlg.Deleted}", category: NotificationCategory.DiskMaintenance);
    }

    private void MoveDeletedFolder(string folderName)
    {
        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            _host.ShowStatus("Папка не перенесена — нажмите «Пересоздать структуру диска» позже", category: NotificationCategory.DiskMaintenance);
            return;
        }
        var structure = _services.Hierarchy.EnsureStructure(root);
        UnknownFilesDialog.ReportStructureUnknowns(_services, _host, root, structure);
        var result = _services.Hierarchy.MoveNamedFolders(root, folderName);
        if (result.Moved > 0)
            _host.ShowStatus($"Папки «{folderName}» перенесены в Неизвестное ({result.Moved} шт.)", category: NotificationCategory.DiskMaintenance);
        else if (result.Errors.Count > 0)
            _host.ShowStatus(result.Errors[0], category: NotificationCategory.NetworkSettings);
        else
            _host.ShowStatus($"Папка «{folderName}» не найдена на диске или уже удалена", category: NotificationCategory.DiskMaintenance);
    }

    private void AutoRebuild()
    {
        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return;
        // Заглушки здесь СОЗНАТЕЛЬНО не кладутся, хотя папки «Инструкция» создаются и тут. Эта
        // достройка идёт на потоке интерфейса (её зовут прямо из обработчиков правки справочника), а
        // заглушка требует обойти содержимое каждой папки на сетевом диске — окно настроек начало бы
        // подвисать на ровном месте. Папки, созданные здесь, получат заглушки при следующем запуске
        // (MainWindowViewModel.EnsureHierarchyAsync) или по кнопке «Пересоздать структуру диска» —
        // обе операции идут в фоне. См. InstructionStub.
        var result = _services.Hierarchy.EnsureStructure(root);
        if (result.CreatedCount > 0)
            _host.ShowStatus($"Папки на диске обновлены: +{result.CreatedCount}", category: NotificationCategory.DiskMaintenance);
        UnknownFilesDialog.ReportStructureUnknowns(_services, _host, root, result);
    }

    // ── Прошивки ──────────────────────────────────────────────────────────────

    private void LoadFirmwareTab()
    {
        _fwVersionsData = _services.Db.GetAllFwVersionsWithNames();
        _fwStatusLabels = FwHistoryStatus.LabelsByGroup(_fwVersionsData);
        PopulateFwFilterCombos();
        ApplyFwFilter();
        UpdateRollbackAccess();
        UpdateModerationCount();
    }

    /// <summary>Dropdown values are built from what's actually in _fwVersionsData (not the full
    /// hierarchy) so a Группа/Контроллер with zero uploaded firmware never shows up as a selectable,
    /// always-empty filter. Index 0 in each combo is the "no filter on this field" sentinel.</summary>
    private void PopulateFwFilterCombos()
    {
        void Fill(ComboBox combo, string allLabel, IEnumerable<string> values)
        {
            var prev = combo.SelectedItem as string;
            var items = new List<string> { allLabel };
            items.AddRange(values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct()
                .OrderBy(v => v, StringComparer.CurrentCultureIgnoreCase));
            combo.ItemsSource = items;
            combo.SelectedIndex = prev is not null ? Math.Max(0, items.IndexOf(prev)) : 0;
        }

        Fill(FwGroupFilterCombo, "Группа: все", _fwVersionsData.Select(v => v.GroupName));
        Fill(FwSubtypeFilterCombo, "Подтип: все", _fwVersionsData.Select(v => v.SubtypeName));
        Fill(FwControllerFilterCombo, "Контроллер: все", _fwVersionsData.Select(v => v.CtrlName));
        // Значения совпадают с тем, что реально показано в столбце «Статус» таблицы (вычисленная
        // метка FwHistoryStatus), а не сырое поле status. Раньше здесь были «Активна»/«Откатана», а в
        // таблице значились «Текущая»/«Заменена»/«Откатана» — фильтр не совпадал ни с одной строкой на
        // экране и выглядел неработающим. «Текущая» покрывает и «Текущая (HW n)» — см. StatusCategory.
        Fill(FwStatusFilterCombo, "Статус: все",
            new[] { FwHistoryStatus.Current, FwHistoryStatus.Superseded, FwHistoryStatus.RolledBack, FwHistoryStatus.Disabled });
        Fill(FwTagFilterCombo, "Тег: все", _fwVersionsData.SelectMany(v => TagString.Parse(v.Tags)));
    }

    private void FwFilterCombo_Changed(object sender, SelectionChangedEventArgs e) => ApplyFwFilter();

    private void UpdateModerationCount()
    {
        var count = _services.Db.GetUnreleasedFwVersionsCount();
        var label = count > 0 ? $"Модерация ({count})" : "Модерация";
        var index = Array.FindIndex(_settingsMenuItems, item => item.Button == TabBtnModeration);
        _settingsMenuItems[index] = _settingsMenuItems[index] with { Label = label };
        if (_legacyMenuAppearance.TryGetValue(TabBtnModeration, out var original))
        {
            // Счётчик обновляется и при уже открытом экспериментальном меню. Сохраняем
            // прежний текст для выключения флага, не заменяя Grid со значком строкой.
            original.Content = label;
            _legacyMenuAppearance[TabBtnModeration] = original;
            if (TabBtnModeration.Content is Grid content)
                content.Children.OfType<TextBlock>().Single().Text = label;
            TabBtnModeration.ToolTip = label;
            System.Windows.Automation.AutomationProperties.SetName(TabBtnModeration, label);
        }
        else TabBtnModeration.Content = label;
    }

    private void LoadModerationTab()
    {
        // Одна прошивка — одна строка, как и на странице «Модерация прошивок» в сайдбаре: обе
        // таблицы показывают одно и то же, и расходиться им нельзя.
        var data = _services.Db.GetModerationQueue();
        ModGrid.ItemsSource = data.Select(v => new FwRow { Record = v.Primary, Group = v }).ToList();
        Services.ModerationDiagnosticsReporter.ReportOnce(_services, data.Count);
        ModerationCountText.Text = data.Count > 0
            ? $"Версии, ожидающие модерации — {data.Count}"
            : "Версии, ожидающие модерации — все загруженные версии уже выведены из модерации";
        UpdateModerationCount();
    }

    private void RefreshModeration_Click(object sender, RoutedEventArgs e) => LoadModerationTab();

    private void ModGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataGridClickGuard.IsOverDataRow(e)) ModerateFirmware_Click(sender, e);
    }

    private void ModerateFirmware_Click(object sender, RoutedEventArgs e)
    {
        if (ModGrid.SelectedItem is not FwRow row)
        {
            AppMessageBox.Show("Выберите версию в таблице.", "Модерация", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var v = row.Record;
        var title = $"{v.GroupName} {v.SubtypeName} {v.CtrlName} {v.DisplayVersion}";
        var dlg = new EditFirmwareDialog(_services, v, title, _host) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;

        EditFirmwareDialog.ApplyResult(dlg, _services, _host, v.Id!.Value);

        // Сколько записей выпускается — в самом вопросе: действие задевает все подтипы шкафа,
        // которым прошивка подходит, и узнать об этом человек должен до нажатия.
        var group = row.Group;
        var scope = group is { IsMulti: true }
            ? $"\n\nПрошивка заведена на {group.SubtypeNames.Count} "
              + $"{ModerationQueueItem.Plural(group.SubtypeNames.Count)}: {group.SubtypesFull}."
              + $"\nИз модерации выйдут все её записи ({group.RecordCount})."
            : "";
        var release = AppMessageBox.Show(
            "Вывести версию из модерации и сделать релизной?" + scope,
            "Модерация", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) == MessageBoxResult.Yes;
        // ВСЮ группу разом — см. Database.ReleaseModerationGroup: выпустить одну запись из пяти
        // значит оставить прошивку наполовину выпущенной, а это хуже невыпущенной.
        var delivered = false;
        if (release)
        {
            var ids = group?.Ids ?? new List<int> { v.Id!.Value };
            _services.Db.ReleaseModerationGroup(ids);
            // Узкий канал доставки решения модерации — работает с любой машины, не только с
            // администраторской (см. ConfigSyncService.PushFirmwareAndModerationOnly).
            delivered = ConfigSyncService.RecordAndPushModeration(_services,
                _services.Db.GetModerationGroupDeliveryIds(ids), _services.CurrentUserName);
        }

        _host.ShowStatus(release
            // Названием прошивки, а не голым номером версии: по «2.0.0042.0003» невозможно понять,
            // к чему относится сообщение (тикет коллеги — «не номер прошивки, а название её»).
            ? $"Версия выведена из модерации: {title}" + (delivered ? " (отправлено коллегам)" : "")
            : $"Теги обновлены: {title}", category: release ? NotificationCategory.FirmwarePublished : NotificationCategory.FirmwareCatalogChanged);
        LoadModerationTab();
    }

    private void PopulateFirmwareTable(List<FwVersionRecord> data) =>
        FwGrid.ItemsSource = data.Select(v => new FwRow { Record = v, StatusLabel = LabelFor(v) }).ToList();

    /// <summary>Вычисленная метка статуса записи — ровно та, что показана в столбце «Статус» таблицы.
    /// Общая для отрисовки и для фильтра по статусу, чтобы они не разъезжались.</summary>
    private string LabelFor(FwVersionRecord v) =>
        v.Id is int id && _fwStatusLabels.TryGetValue(id, out var label)
            ? label
            : FwStatus.IsRolledBack(v.Status) ? FwHistoryStatus.RolledBack
            : FwStatus.IsDisabled(v.Status) ? FwHistoryStatus.Disabled
            : FwHistoryStatus.Current;

    /// <summary>Схлопывает «Текущая (HW n)» и «Текущая (исполнение «…»)» до «Текущая», чтобы одна
    /// опция фильтра ловила их все. Остальные метки возвращаются как есть.</summary>
    private static string StatusCategory(string label) =>
        FwHistoryStatus.IsCurrent(label) ? FwHistoryStatus.Current : label;

    private void FwFilter_Changed(object sender, TextChangedEventArgs e) => ApplyFwFilter();

    private void FwModerationFilter_Changed(object sender, RoutedEventArgs e) => ApplyFwFilter();

    private void ApplyFwFilter()
    {
        IEnumerable<FwVersionRecord> rows = _fwVersionsData;
        if (FwNeedsModerationCheck.IsChecked == true)
            rows = rows.Where(v => !v.Released);

        if (FwGroupFilterCombo.SelectedIndex > 0 && FwGroupFilterCombo.SelectedItem is string group)
            rows = rows.Where(v => v.GroupName == group);
        if (FwSubtypeFilterCombo.SelectedIndex > 0 && FwSubtypeFilterCombo.SelectedItem is string subtype)
            rows = rows.Where(v => v.SubtypeName == subtype);
        if (FwControllerFilterCombo.SelectedIndex > 0 && FwControllerFilterCombo.SelectedItem is string ctrl)
            rows = rows.Where(v => v.CtrlName == ctrl);
        if (FwStatusFilterCombo.SelectedIndex > 0 && FwStatusFilterCombo.SelectedItem is string status)
            rows = rows.Where(v => StatusCategory(LabelFor(v)) == status);
        if (FwTagFilterCombo.SelectedIndex > 0 && FwTagFilterCombo.SelectedItem is string tag)
            rows = rows.Where(v => TagString.Contains(v.Tags, tag));

        var filter = FwFilterInput.Text.Trim().ToUpperInvariant();
        if (!string.IsNullOrEmpty(filter))
            rows = rows.Where(v => FwRowMatches(v, filter));

        PopulateFirmwareTable(rows.ToList());
    }

    /// <summary>Строка поиска по списку прошивок. Номер заявки и серийник шкафа ищутся наравне с
    /// остальным: у ОПЦ человек помнит именно их («70102», «SNШ261235936»), а не номер версии —
    /// его в этом случае назначает программа. Без этих двух полей поиск по заявке молча возвращал
    /// пустую таблицу (жалоба Ильи 21.12.2026 «поч не ищет»). Имя файла тоже здесь: иногда
    /// известно только оно.
    ///
    /// <paramref name="upperFilter"/> уже приведён к верхнему регистру — склейка полей делается на
    /// каждую строку, и второй ToUpper на запрос в этом месте ни к чему.</summary>
    internal static bool FwRowMatches(FwVersionRecord v, string upperFilter) =>
        (v.GroupName + v.SubtypeName + v.CtrlName + v.DisplayVersion + v.Tags + v.Status +
         v.RequestNum + v.CabinetSn + v.Filename).ToUpperInvariant().Contains(upperFilter);

    // ── Подключения ───────────────────────────────────────────────────────

    /// <summary>Строка списка подключений. Состояние считается здесь, а не хранится: минимальная
    /// версия меняется в этом же окне, и запомненный ответ разошёлся бы с ней в ту же секунду.</summary>
    private sealed class ConnectionRow
    {
        public string MachineName { get; init; } = "";
        public string UserName { get; init; } = "";
        public string AppVersion { get; init; } = "";
        public string Channel { get; init; } = "";
        public string LastSeen { get; init; } = "";
        public string State { get; init; } = "";
        public bool Outdated { get; init; }
        public string OriginId { get; init; } = "";
    }

    private void LoadConnectionsTab()
    {
        MinVersionInput.Text = _services.Cfg.MinAppVersion();

        var minimum = _services.Cfg.MinAppVersion();
        var ownOrigin = _services.Db.UsageOriginId();
        ConnectionsGrid.ItemsSource =
            _services.Db
                .GetParticipants()
                .Select(p =>
                {
                    var trusted = Core.Services.VersionGate.IsTrusted(p.AppVersion, minimum);
                    return new ConnectionRow
                    {
                        MachineName = p.MachineName.Length > 0 ? p.MachineName : "(не представилась)",
                        UserName = p.UserName,
                        AppVersion = p.AppVersion.Length > 0 ? p.AppVersion : "неизвестна",
                        Channel = p.Channel,
                        LastSeen = p.LastSeenAt.Length >= 16 ? p.LastSeenAt[..16].Replace('T', ' ') : p.LastSeenAt,
                        Outdated = !trusted,
                        OriginId = p.OriginId,
                        State =
                            p.OriginId == ownOrigin ? "это эта машина"
                            : trusted ? "в обмене"
                            : "правки не принимаются — нужна " + minimum,
                    };
                })
                .ToList();
    }

    private void RefreshConnections_Click(object sender, RoutedEventArgs e) => LoadConnectionsTab();

    private void SaveMinVersion_Click(object sender, RoutedEventArgs e)
    {
        var text = MinVersionInput.Text.Trim();
        if (text.Length > 0 && Core.Services.VersionGate.Parse(text) is null)
        {
            AppMessageBox.Show("Версия пишется числами через точку: 1.75.9 или 2.0.2.1.",
                "Минимальная версия", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Запретить самому себе участвовать в обмене — это способ остаться без синхронизации и не
        // понять почему. Проверка стоит до записи, потому что настройка уезжает всем сразу.
        if (text.Length > 0 && !Core.Services.VersionGate.IsTrusted(AppUpdateService.CurrentVersionText, text))
        {
            AppMessageBox.Show(
                "Эта версия сама ниже указанной — после сохранения обмен отрезало бы и у вас." + Environment.NewLine +
                "Сначала обновитесь, потом поднимайте планку.",
                "Минимальная версия", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _services.Cfg.SetMinAppVersion(text);
        _host.PushCatalogChange(text.Length > 0 ? $"Минимальная версия для обмена: {text}" : "Ограничение по версии снято",
            "min_app_version", NotificationCategory.NetworkSettings);
        _host.ShowStatus(text.Length > 0
                ? $"Минимальная версия: {text}. Машины ниже неё в обмене не участвуют."
                : "Ограничение по версии снято.",
            category: NotificationCategory.NetworkSettings);
        LoadConnectionsTab();
    }

    private void ClearMinVersion_Click(object sender, RoutedEventArgs e)
    {
        MinVersionInput.Text = "";
        SaveMinVersion_Click(sender, e);
    }

    private void ForgetConnection_Click(object sender, RoutedEventArgs e)
    {
        if (ConnectionsGrid.SelectedItem is not ConnectionRow row)
        {
            AppMessageBox.Show("Выберите машину в списке.", "Подключения", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _services.Db.ForgetParticipant(row.OriginId);
        LoadConnectionsTab();
    }

    // ── Сеансы ────────────────────────────────────────────────────────────
    //
    // Просьба дословно: «сделай вкладку где можно сессию смотреть и доступ супер админа, чтобы я мог
    // управлять сессиями всеми через него, а обычный пользователь только свои сессии залогиненые
    // видит (так можно будет убивать старые версии или те кто мусор записывают)».
    //
    // Правила (кто живой, кто что видит, кому можно завершать) живут в Core/Services/AppSessions.cs
    // и покрыты тестами без WPF — здесь только отрисовка и нажатия.

    /// <summary>Строка таблицы сеансов. Состояние считается при каждой сборке списка, а не
    /// хранится: «живой» зависит от текущего времени, и запомненный ответ разошёлся бы с ним через
    /// полчаса — ровно та же причина, что и у ConnectionRow выше.</summary>
    private sealed class SessionRow
    {
        public string UserLogin { get; init; } = "";
        public string MachineName { get; init; } = "";
        public string AppVersion { get; init; } = "";
        public string Channel { get; init; } = "";
        public string Started { get; init; } = "";
        public int LaunchCount { get; init; }
        public string Heartbeat { get; init; } = "";
        public string State { get; init; } = "";
        public bool IsOwn { get; init; }
        public bool Outdated { get; init; }
        public bool Live { get; init; }
        public Core.Domain.AppSession Record { get; init; } = new();
    }

    /// <summary>Что видно этому человеку — уже отобранное по роли. Фильтры версии/машины работают
    /// поверх него, а не поверх всей базы: иначе наладчик, выбрав чужую машину в списке, узнал бы
    /// из пустоты ровно то, что ему знать не полагалось.</summary>
    private List<Core.Domain.AppSession> _sessionsData = new();
    private bool _sessionsPullRunning;

    private void LoadSessionsTab()
    {
        if (!_sessionsPullRunning) _ = PullSessionsTabAsync();
        ReloadSessionsTab();
    }

    private async Task PullSessionsTabAsync()
    {
        _sessionsPullRunning = true;
        try
        {
            await Task.Run(() =>
            {
                try { ConfigSyncService.PullForeignSessions(_services, _services.Cfg.RootPath()); }
                catch { }
            });
            // Перечитываем только локальный список: повторный запуск SMB-чтения зациклит reload.
            await Dispatcher.InvokeAsync(ReloadSessionsTab);
        }
        finally
        {
            _sessionsPullRunning = false;
        }
    }

    private void ReloadSessionsTab()
    {
        var role = _services.Cfg.CurrentRole();
        var isSuperAdmin = Core.Services.AppSessions.IsSuperAdmin(role);
        if (!SessionKeepDaysInput.IsKeyboardFocusWithin)
            SessionKeepDaysInput.Text = _services.Cfg.Get("session_keep_days");
        // Вкладку могут открыть через несколько дней после запуска, а подтягивание чужих строк
        // способно вернуть удалённое. Чистим перед каждым чтением, чтобы список соблюдал срок сразу.
        var now = DateTime.Now;
        _services.Db.PruneOldSessions(now, TimeSpan.FromDays(_services.Cfg.SessionKeepDays()));

        SessionsHintText.Text = isSuperAdmin
            ? "Все запущенные копии программы: кто, с какой машины и под какой версией работает. " +
              "Проверка завершения идёт каждые 10 секунд при доступной общей папке. " +
              "Обычное завершение ждёт конца активных операций. «Завершить немедленно» оборвёт их, " +
              "включая заливку в ПЛК: контроллер может остаться без рабочей прошивки."
            : "Ваши сеансы работы: где вы сейчас залогинены и когда программа последний раз подавала " +
              "признаки жизни. Чужие сеансы и завершение доступны супер-администратору.";

        _sessionsData = Core.Services.AppSessions.Visible(
            _services.Db.GetSessions(), role, _services.CurrentUserName, now);

        FillSessionFilter(SessionVersionFilterCombo, _sessionsData.Select(s => s.AppVersion), "Любая");
        FillSessionFilter(SessionMachineFilterCombo, _sessionsData.Select(s => s.MachineName), "Любой");

        ApplySessionFilter();
    }

    /// <summary>Пересобрать список значений фильтра, сохранив выбранное. Пересобирается, а не
    /// дополняется: вкладку открывают по многу раз за сеанс (экземпляр страницы живёт в кэше), и
    /// дополнение означало бы ту же версию в списке трижды — на этом уже обжигались в блоке
    /// локальных копий выше.</summary>
    private static void FillSessionFilter(ComboBox combo, IEnumerable<string> values, string anyLabel)
    {
        var previous = combo.SelectedItem as string;
        combo.Items.Clear();
        combo.Items.Add(anyLabel);
        foreach (var v in values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().OrderBy(v => v, StringComparer.OrdinalIgnoreCase))
            combo.Items.Add(v);
        var index = previous is null ? 0 : combo.Items.IndexOf(previous);
        combo.SelectedIndex = index >= 0 ? index : 0;
    }

    private void SessionFilter_Changed(object sender, RoutedEventArgs e)
    {
        // Прилетает и во время наполнения списков (Items.Clear сбрасывает выбор) — пока таблицы
        // ещё нет, рисовать нечего.
        if (SessionsGrid is null) return;
        ApplySessionFilter();
    }

    private void ApplySessionFilter()
    {
        var now = DateTime.Now;
        var ownSessionId = _services.SessionId;
        var minimum = _services.Cfg.MinAppVersion();

        IEnumerable<Core.Domain.AppSession> rows = _sessionsData;
        if (SessionVersionFilterCombo.SelectedIndex > 0 && SessionVersionFilterCombo.SelectedItem is string version)
            rows = rows.Where(s => s.AppVersion == version);
        if (SessionMachineFilterCombo.SelectedIndex > 0 && SessionMachineFilterCombo.SelectedItem is string machine)
            rows = rows.Where(s => s.MachineName == machine);
        if (SessionOnlyLiveCheck.IsChecked == true)
            rows = rows.Where(s => Core.Services.AppSessions.IsLive(s, now));

        SessionsGrid.ItemsSource = rows
            .Select(s => new SessionRow
            {
                UserLogin = s.UserLogin.Length > 0 ? s.UserLogin : "(не представился)",
                MachineName = s.MachineName.Length > 0 ? s.MachineName : "(не представилась)",
                AppVersion = s.AppVersion.Length > 0 ? s.AppVersion : "неизвестна",
                Channel = s.Channel,
                Started = ShortStamp(s.FirstStartedAt),
                LaunchCount = s.LaunchCount,
                Heartbeat = ShortStamp(s.HeartbeatAt),
                State = Core.Services.AppSessions.StateLabel(s, now),
                IsOwn = string.Equals(s.SessionId, ownSessionId, StringComparison.Ordinal),
                // Подсвечиваем устаревшую версию по той же планке, что и «Подключения»: это и есть
                // тот случай, ради которого просили завершение — «убивать старые версии».
                Outdated = !Core.Services.VersionGate.IsTrusted(s.AppVersion, minimum),
                Live = Core.Services.AppSessions.IsLive(s, now),
                Record = s,
            })
            .ToList();
    }

    /// <summary>«2026-11-17 14:03» — секунды и доли в таблице не нужны, а полная отметка ломает
    /// ширину столбца.</summary>
    private static string ShortStamp(string stamp) =>
        stamp.Length >= 16 ? stamp[..16].Replace('T', ' ') : stamp;

    private void RefreshSessions_Click(object sender, RoutedEventArgs e) => LoadSessionsTab();

    private void SessionKeepDays_LostFocus(object sender, RoutedEventArgs e) => SaveSessionKeepDays();

    private void SessionKeepDays_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SaveSessionKeepDays();
    }

    private void SaveSessionKeepDays()
    {
        if (!Core.Services.AppSessions.IsAdmin(_services.Cfg.CurrentRole())) return;
        var stored = int.TryParse(_services.Cfg.Get("session_keep_days"), out var days) ? Math.Max(0, days) : 0;
        var text = string.IsNullOrWhiteSpace(SessionKeepDaysInput.Text) ? "0" : SessionKeepDaysInput.Text;
        var edit = SettingsAutoSave.ParseNumber(text, stored, min: 0,
            "Срок хранения сеансов: нужно целое число дней, 0 или пусто — как срок логина");
        if (edit.Invalid)
        {
            SessionKeepDaysInput.Text = edit.Value.ToString();
            _host.ShowStatus(edit.Message, category: NotificationCategory.SettingsChanged);
            return;
        }
        if (!edit.Save) return;

        _services.Cfg.SetSessionKeepDays(edit.Value);
        _services.Cfg.MarkEditedHere(new[] { "session_keep_days" });
        ReloadSessionsTab();
        _host.ShowStatus(edit.Value == 0
            ? $"Срок хранения сеансов: как срок логина ({_services.Cfg.SessionKeepDays()} дн.)"
            : $"Срок хранения сеансов: {edit.Value} дн.", category: NotificationCategory.SettingsChanged);
    }

    /// <summary>«Завершить сеанс» — ЗАПИСЬ ПРОСЬБЫ, а не убийство процесса. Программа на той машине
    /// увидит её своей проверкой и выйдет сама, дождавшись окончания долгой операции: на том конце
    /// может идти заливка в ПЛК, и обрыв оставит контроллер без рабочей прошивки. Это те же грабли,
    /// что и с автообновлением, и правило у них общее и физически одно
    /// (AppSessions.ShutdownDelayReason зовёт LongOperationRules.RestartBlockReason).
    ///
    /// «Завершить немедленно» отсрочку СОЗНАТЕЛЬНО обходит — он заведён против внештатного
    /// подключения, где ждать чужую операцию незачем, а цена промедления выше цены оборванной
    /// заливки. Поэтому он отдельное действие с отдельным предупреждением, а не галочка рядом.
    ///
    /// Просьба доезжает до чужой машины ДОПИСАННЫМ ПОЛЕМ (ended_at), а не удалением строки, —
    /// удаления синхронизация не переносит (см. CLAUDE.md и AppSessions.Merge, где разобран случай
    /// «администратор пометил, коллега в это же время отметился живым»).</summary>
    private async void EndSession_Click(object sender, RoutedEventArgs e) => await EndSelectedSessionAsync(false);

    private async void EndSessionImmediately_Click(object sender, RoutedEventArgs e) => await EndSelectedSessionAsync(true);

    private async Task EndSelectedSessionAsync(bool immediately)
    {
        if (SessionsGrid.SelectedItem is not SessionRow row)
        {
            AppMessageBox.Show("Выберите сеанс в списке.", "Сеансы", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var refusal = Core.Services.AppSessions.TerminationRefusal(
            _services.Cfg.CurrentRole(), _services.Db.FindSession(row.Record.SessionId) ?? row.Record,
            _services.SessionId, DateTime.Now, immediately);
        if (refusal is not null)
        {
            AppMessageBox.Show(refusal, "Сеансы", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var warning = immediately
            ? "Программа на той машине закроется принудительно, даже если сейчас идёт операция. " +
              "Если там идёт заливка в ПЛК, она оборвётся на полпути. Контроллер может остаться без рабочей прошивки. " +
              "Несохранённые данные потеряются. Завершить немедленно?"
            : "Программа там закроется после ближайшей проверки (каждые 10 секунд при доступной общей папке). " +
              "Если идёт заливка в ПЛК или другая долгая операция, выход подождёт её окончания.";
        var answer = AppMessageBox.Show(
            $"Завершить сеанс: {row.UserLogin} на {row.MachineName} (версия {row.AppVersion})?" + Environment.NewLine + Environment.NewLine +
            warning, immediately ? "Завершить немедленно" : "Завершить сеанс",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        // Диалог качает Dispatcher: за время подтверждения роль и запись могли измениться.
        refusal = Core.Services.AppSessions.TerminationRefusal(_services.Cfg.CurrentRole(),
            _services.Db.FindSession(row.Record.SessionId) ?? row.Record, _services.SessionId, DateTime.Now, immediately);
        if (refusal is not null) { _host.ShowStatus(refusal, category: NotificationCategory.SettingsChanged); return; }
        _services.Db.RequestEndSession(row.Record.SessionId, _services.CurrentUserName, immediately);
        var snapshot = _services.Db.GetSessions();
        var root = _services.Cfg.RootPath();
        var keepDays = _services.Cfg.SessionKeepDays();
        var originId = _services.Db.UsageOriginId();
        _host.ShowStatus("Отправляем команду завершения в общую папку…", category: NotificationCategory.NetworkSettings);
        ReloadSessionsTab();
        try
        {
            // Узкий канал нужен сразу: полный экспорт каталога может быть выключен или занят.
            // Снимок снят в UI; внутри сетевой задачи общей SQLite нет.
            await Task.Run(async () =>
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (!ConfigSyncService.PushSessions(root, snapshot, keepDays, originId))
                            throw new IOException("Общая папка недоступна.");
                        break;
                    }
                    catch (IOException) when (attempt < 2) { await Task.Delay(100); }
                }
            });
            _host.ShowStatus($"Команда завершения для {row.UserLogin} на {row.MachineName} отправлена. " +
                "Целевая программа проверяет её каждые 10 секунд.", category: NotificationCategory.NetworkSettings);
        }
        catch (Exception ex)
        {
            _host.ShowStatus($"Команда пока не отправлена: {ex.Message} Повторим при очередном обмене сеансами.",
                category: NotificationCategory.NetworkSettings);
        }
    }

    private void RefreshFirmware_Click(object sender, RoutedEventArgs e) => LoadFirmwareTab();

    private FwVersionRecord? GetSelectedFwVersion()
    {
        if (FwGrid.SelectedItem is not FwRow row)
        {
            AppMessageBox.Show("Выберите прошивку в таблице.", "Прошивки", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        return row.Record;
    }

    /// <summary>Двойной клик ОТКРЫВАЕТ файл прошивки — как двойной клик по строке в «Параметрах
    /// ПЧ/УПП» открывает файл параметров. Раньше он открывал окно модерации, и это расходилось и с
    /// проводником, и с соседней страницей приложения: «двойной клик = открыть то, на что смотрю».
    /// Модерация осталась кнопкой «Редактировать» рядом с таблицей.</summary>
    private void FwGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataGridClickGuard.IsOverDataRow(e)) OpenSelectedFirmwareFile();
    }

    private void OpenFirmwareFile_Click(object sender, RoutedEventArgs e) => OpenSelectedFirmwareFile();

    /// <summary>Тот же выбор файла, что и у кнопки «Открыть прошивку ПЛК» на карточке поиска
    /// (PlcOpenResolver): уважает подсказку «чем открывать», предпочитает .psl у проектов Segnetics и
    /// не подсовывает файл панели вместо программы ПЛК. Папку версии на диске ищем через
    /// FirmwareDiskPresence — записанный disk_path мог устареть после переименования папки.
    /// Открывать нечего — показываем хотя бы папку, это полезнее сообщения «не найдено».</summary>
    private void OpenSelectedFirmwareFile()
    {
        // «Выберите прошивку в таблице» показывает сам GetSelectedFwVersion — второго такого же
        // сообщения здесь быть не должно.
        var v = GetSelectedFwVersion();
        if (v is null) return;

        var dir = FirmwareDiskPresence.ResolveVersionDir(v.DiskPath, v.VersionRaw);
        if (string.IsNullOrEmpty(dir))
        {
            AppMessageBox.Show($"Папка версии на диске не найдена:\n{v.DiskPath}", "Прошивки",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var folders = new[] { dir };
        var target = PlcOpenResolver.Resolve(new PlcOpenSources
        {
            CandidateFolders = folders,
            VersionFolders = folders,
            FilteredFolders = folders,
            ExecutableHint = v.ExecutableHint,
            NetworkFolder = dir,
        }) ?? dir;

        PrintableDocActions.Open(target);
        _host.ShowStatus($"Открыто: {Path.GetFileName(target.TrimEnd(Path.DirectorySeparatorChar))}",
            category: NotificationCategory.FirmwareCatalogChanged);
    }

    private void FwGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateFirmwareActionState();

    /// <summary>Доступность кнопок статуса зависит от выбранной версии — раньше они были включены
    /// всегда, и «Вернуть в активные» у активной прошивки лишь ругалось диалогом после нажатия.
    /// Теперь недоступное действие сразу серое: откатанную можно только вернуть в активные, активную —
    /// откатить или (если она не текущая) сделать текущей.</summary>
    private void UpdateFirmwareActionState()
    {
        // Видимость ставится ДО проверки выбора: без выбранной строки метод выходит раньше, и
        // кнопки оставались бы на экране. Роль здесь на тех же правах, что и у кнопок отката
        // (UpdateRollbackAccess): правка состояния прошивки — дело администратора.
        var allowed = Core.Services.AppSessions.IsAdmin(_services.Cfg.CurrentRole());
        DisableFirmwareBtn.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
        KeepOnlyFirmwareBtn.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;

        var v = FwGrid.SelectedItem is FwRow row ? row.Record : null;
        if (v is null)
        {
            SetCurrentFirmwareBtn.IsEnabled = false;
            RollbackFirmwareBtn.IsEnabled = false;
            UnrollbackFirmwareBtn.IsEnabled = false;
            DisableFirmwareBtn.IsEnabled = false;
            DisableFirmwareBtn.Content = "Выключить";
            KeepOnlyFirmwareBtn.IsEnabled = false;
            return;
        }

        var isRolledBack = FwStatus.IsRolledBack(v.Status);
        var isDisabled = FwStatus.IsDisabled(v.Status);
        var label = v.Id is int id && _fwStatusLabels.TryGetValue(id, out var l) ? l : "";
        // Любая разновидность «Текущей» — и общая, и по HW, и по исполнению (FwHistoryStatus.IsCurrent):
        // версия, уже актуальная в своей группе, повторной отметки не требует.
        var isCurrent = FwHistoryStatus.IsCurrent(label);

        RollbackFirmwareBtn.IsEnabled = !isRolledBack;
        UnrollbackFirmwareBtn.IsEnabled = isRolledBack;
        SetCurrentFirmwareBtn.IsEnabled = !isRolledBack && !isDisabled && !isCurrent;

        // Выключение и откат — разные вещи (см. FwStatus), поэтому у откатанной версии кнопка
        // выключения недоступна: её сначала возвращают в активные, а уже потом решают, выдавать её
        // или нет. Подпись переключается, чтобы одна кнопка работала в обе стороны.
        DisableFirmwareBtn.IsEnabled = !isRolledBack;
        DisableFirmwareBtn.Content = isDisabled ? "Включить" : "Выключить";
        KeepOnlyFirmwareBtn.IsEnabled = !isRolledBack;
    }

    private void EditFirmware_Click(object sender, RoutedEventArgs e)
    {
        var v = GetSelectedFwVersion();
        if (v is null) return;
        var title = $"{v.GroupName} {v.SubtypeName} {v.CtrlName} {v.DisplayVersion}";
        var dlg = new EditFirmwareDialog(_services, v, title, _host) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;

        // Изменилось что-то или нет — считаем здесь только ради случая «ничего»: обо всём остальном
        // (что именно за теги и у какой прошивки — человекопонятным именем) сообщает ReportChanges.
        bool tagsChanged = !new HashSet<string>(TagString.Parse(v.Tags), StringComparer.OrdinalIgnoreCase)
            .SetEquals(TagString.Parse(dlg.ResultTags));
        bool otherChanged = v.Description != dlg.ResultDescription ||
            !new HashSet<string>(v.LaunchTypes, StringComparer.OrdinalIgnoreCase).SetEquals(dlg.ResultLaunchTypes);

        EditFirmwareDialog.ApplyResult(dlg, _services, _host, v.Id!.Value);
        if (!tagsChanged && !otherChanged)
            _host.ShowStatus($"Без изменений: {title}", category: NotificationCategory.FirmwareCatalogChanged);
        LoadFirmwareTab();
    }

    private void DuplicateFirmware_Click(object sender, RoutedEventArgs e)
    {
        var v = GetSelectedFwVersion();
        if (v is null) return;
        var title = $"{v.GroupName} {v.SubtypeName} {v.CtrlName} {v.DisplayVersion}";
        var reply = AppMessageBox.Show($"Создать копию записи:\n{title}?", "Дублировать",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        var newId = _services.Db.DuplicateFwVersion(v.Id!.Value);
        if (newId > 0)
        {
            _host.ShowStatus($"Дублировано: {v.DisplayVersion}", category: NotificationCategory.FirmwareCatalogChanged);
            LoadFirmwareTab();
        }
    }

    private void RollbackFirmware_Click(object sender, RoutedEventArgs e)
    {
        var v = GetSelectedFwVersion();
        if (v is null) return;
        if (v.Status == "rolled_back")
        {
            AppMessageBox.Show("Эта версия уже откатана.", "Откат версии", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Пока в папку версии пишет долгая операция (сборка LFS, заливка), менять каталог
        // нельзя: на диске остался бы файл, которому в базе больше ничего не отвечает.
        if (BusySubjectGuard.Blocked(_services, v.DiskPath, "Откат версии")) return;

        var reply = AppMessageBox.Show(
            $"Откатить версию {v.DisplayVersion}?\n\nЗапись в базе будет помечена как откатанная.\nСледующая загрузка получит тот же SW-номер заново.\nФайлы на диске останутся нетронутыми.",
            "Откат версии", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        _services.Db.RollbackFwVersion(v.Id!.Value);
        // Правка состояния прошивки — такая же неотправленная правка, как правка справочника: без
        // регистрации в накопителе плашка «изменений не отправлено» молчит, и у коллег версия
        // остаётся прежней (см. UploadView, случай Success).
        _host.PushCatalogChange($"Откатана версия {v.DisplayVersion}",
            v.Id?.ToString() ?? "", NotificationCategory.FirmwareCatalogChanged);
        LoadFirmwareTab();
    }

    /// <summary>Ручной оверрайд «текущей» версии в её hw-группе (см. Database.
    /// SetFwVersionManualCurrent / FwHistoryStatus.Labels) — например, когда более новую по номеру
    /// версию на практике забраковали и вернулись к прежней, не откатывая её формально (откат убрал
    /// бы версию из истории/поиска совсем, а тут нужно лишь поменять, какая из активных версий
    /// считается текущей).</summary>
    private void SetCurrentFirmware_Click(object sender, RoutedEventArgs e)
    {
        var v = GetSelectedFwVersion();
        if (v is null) return;
        if (v.Status == "rolled_back")
        {
            AppMessageBox.Show("Откатанную версию нельзя сделать текущей — сначала верните её в активные.",
                "Сделать текущей", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var currentLabel = v.Id is int id && _fwStatusLabels.TryGetValue(id, out var label) ? label : "";
        if (FwHistoryStatus.IsCurrent(currentLabel))
        {
            AppMessageBox.Show("Эта версия уже текущая.", "Сделать текущей", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var reply = AppMessageBox.Show(
            $"Сделать версию {v.DisplayVersion} текущей для этого шкафа (HW {v.HwVersion})?\n\n" +
            "Версия с бо́льшим SW-номером в той же группе перестанет считаться текущей и будет показана " +
            "как «Заменена», хотя формально останется активной — вычисление статуса учтёт эту ручную отметку.",
            "Сделать текущей", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        _services.Db.SetFwVersionManualCurrent(v.Id!.Value);
        _host.PushCatalogChange($"Отмечена текущей версия {v.DisplayVersion}",
            v.Id?.ToString() ?? "", NotificationCategory.FirmwareCatalogChanged);
        LoadFirmwareTab();
    }

    /// <summary>Выключить версию или включить её обратно — одна кнопка в обе стороны (см.
    /// FwStatus: «во-вторых отключение, опять же залили не то случайно раздвоили прошивку»).
    /// В отличие от отката SW-номер остаётся занятым, папка на диске не переименовывается, и
    /// выключать можно любую версию по отдельности, не трогая соседние по цепочке.</summary>
    private void DisableFirmware_Click(object sender, RoutedEventArgs e)
    {
        var v = GetSelectedFwVersion();
        if (v is null) return;
        if (FwStatus.IsRolledBack(v.Status))
        {
            AppMessageBox.Show("Версия откатана. Сначала верните её в активные, потом решайте, выдавать её или нет.",
                "Выключение версии", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (FwStatus.IsDisabled(v.Status))
        {
            if (!_services.Db.EnableFwVersion(v.Id!.Value)) return;
            _host.PushCatalogChange($"Включена версия {v.DisplayVersion}",
                v.Id?.ToString() ?? "", NotificationCategory.FirmwareCatalogChanged);
            _host.InvalidateSearchResults();
            _host.ShowStatus($"Версия включена: {v.DisplayVersion}", category: NotificationCategory.FirmwareCatalogChanged);
            LoadFirmwareTab();
            return;
        }

        var reply = AppMessageBox.Show(
            $"Выключить версию {v.DisplayVersion}?\n\n" +
            "Версия перестанет показываться в поиске и выдаче, но останется в истории.\n" +
            "SW-номер за ней сохраняется, файлы и папка на диске не трогаются.\n" +
            "Включить обратно можно этой же кнопкой.",
            "Выключение версии", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        if (!_services.Db.DisableFwVersion(v.Id!.Value)) return;
        _host.PushCatalogChange($"Выключена версия {v.DisplayVersion}",
            v.Id?.ToString() ?? "", NotificationCategory.FirmwareCatalogChanged);
        _host.InvalidateSearchResults();
        _host.ShowStatus($"Версия выключена: {v.DisplayVersion}", category: NotificationCategory.FirmwareCatalogChanged);
        LoadFirmwareTab();
    }

    /// <summary>«Оставить только эту» — третий случай из заказанных: «намеренно сделали 3 копии
    /// прошивки под разные исполнения и их можно включать и выключать… включить новую версию с
    /// каким-то исполнением и оставить только её». Включает выбранную и выключает все остальные
    /// живые версии того же шкафа; откатанные не трогает (см. Database.KeepOnlyFwVersionActive).</summary>
    private void KeepOnlyFirmware_Click(object sender, RoutedEventArgs e)
    {
        var v = GetSelectedFwVersion();
        if (v is null) return;
        if (FwStatus.IsRolledBack(v.Status))
        {
            AppMessageBox.Show("Версия откатана — сначала верните её в активные.",
                "Оставить только эту", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var reply = AppMessageBox.Show(
            $"Оставить в работе только версию {v.DisplayVersion}?\n\n" +
            $"Все остальные версии шкафа «{v.SubtypeName} / {v.CtrlName}» будут выключены — включая копии " +
            "под другие исполнения и под другое железо.\nОткатанные версии не затрагиваются.\n" +
            "Любую из выключенных можно вернуть кнопкой «Включить».",
            "Оставить только эту", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        var disabled = _services.Db.KeepOnlyFwVersionActive(v.Id!.Value);
        if (disabled < 0) return;
        _host.PushCatalogChange($"Оставлена в работе версия {v.DisplayVersion}",
            v.Id?.ToString() ?? "", NotificationCategory.FirmwareCatalogChanged);
        _host.InvalidateSearchResults();
        _host.ShowStatus(disabled == 0
                ? $"Версия {v.DisplayVersion} и так была единственной выдаваемой"
                : $"Оставлена только {v.DisplayVersion}, выключено версий: {disabled}",
            category: NotificationCategory.FirmwareCatalogChanged);
        LoadFirmwareTab();
    }

    /// <summary>Обратное действие RollbackFirmware_Click — снимает отметку «Откатана» (см. Database.
    /// UnrollbackFwVersion).</summary>
    private void UnrollbackFirmware_Click(object sender, RoutedEventArgs e)
    {
        var v = GetSelectedFwVersion();
        if (v is null) return;
        if (v.Status != "rolled_back")
        {
            AppMessageBox.Show("Эта версия не откатана.", "Вернуть в активные", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var reply = AppMessageBox.Show(
            $"Вернуть версию {v.DisplayVersion} в активные?\n\n" +
            "Статус в базе снова станет обычным, версия будет учитываться при вычислении текущей/заменённой.\n" +
            "Папку на диске (переименованную при откате, с маркером «_ОТКАТАНО» в имени) это не переименует " +
            "обратно — имя придётся поправить вручную при необходимости.",
            "Вернуть в активные", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        _services.Db.UnrollbackFwVersion(v.Id!.Value);
        _host.PushCatalogChange($"Возвращена в активные версия {v.DisplayVersion}",
            v.Id?.ToString() ?? "", NotificationCategory.FirmwareCatalogChanged);
        LoadFirmwareTab();
    }

    /// <summary>Permanently removes a firmware version from view — both this machine's database row
    /// (via a deletion tombstone, see Database.TombstoneFwVersion) and its files on disk (Round 43,
    /// analogous to DeleteUser_Click above / Database.DeleteAppUser, Round 38). Unlike "Откатить",
    /// which only flips status and keeps everything, this is destructive and cannot be undone from
    /// within the app. Only the version's own folder (DiskPath) and, if it looks like it belongs to
    /// this exact version (name contains VersionRaw), its versioned HMI subfolder are removed — the
    /// shared Карта ВВ/Карта modbus/Инструкция attachment files are deliberately left alone, since
    /// those live in a folder shared across ALL versions of the same subtype/controller (see
    /// UploadView.OfferCarryOver — several versions can point at literally the same file) and deleting
    /// them here would be collateral damage unrelated to this one version.
    /// Задача 3: this used to be a bare DB DELETE, which meant the deletion never left this machine —
    /// any other machine that hadn't synced since would resurrect the "missing" row on its next
    /// export. TombstoneFwVersion instead marks the row deleted and keeps it flowing through hierarchy
    /// config sync as a tombstone, so every other machine that syncs afterwards mirrors the deletion
    /// (see the fw_versions block in ImportHierarchyDataCore) instead of bringing it back.</summary>
    private void DeleteFirmware_Click(object sender, RoutedEventArgs e)
    {
        var v = GetSelectedFwVersion();
        if (v is null) return;
        var title = $"{v.GroupName} {v.SubtypeName} {v.CtrlName} {v.DisplayVersion}";

        // Пока в папку версии пишет долгая операция (сборка LFS, заливка), менять каталог
        // нельзя: на диске остался бы файл, которому в базе больше ничего не отвечает.
        if (BusySubjectGuard.Blocked(_services, v.DiskPath, "Удаление прошивки")) return;

        // Та же прошивка может быть заведена под несколькими подтипами шкафов — файлы на диске при
        // этом ОДНИ (см. FirmwareSubtypeLinkService). Тогда это удаление ссылки, а не прошивки:
        // файлы остаются другим записям, и говорим об этом прямо, чтобы «безвозвратно» не пугало зря.
        var filesShared = v.Id is not null && _services.Db.IsDiskPathSharedByOtherVersions(v.DiskPath, v.Id.Value);

        var confirm = AppMessageBox.Show(
            $"Удалить прошивку «{title}» безвозвратно?\n\n" +
            (filesShared
                ? "Файлы на диске останутся: эта же прошивка заведена ещё под другим подтипом шкафа " +
                  "и лежит на диске одна на всех. Удалится только эта запись.\n"
                : "Будут удалены запись в базе и файлы на диске (папка версии" +
                  (string.IsNullOrEmpty(v.HmiPath) ? "" : ", включая приложенный HMI-проект") + ").\n") +
            "Это НЕЛЬЗЯ отменить из приложения (не «Откатить» — история не остаётся).\n\n" +
            "Удаление перенесётся на другие машины при следующей синхронизации конфига (Настройки → " +
            "Сетевые диски) — включая попытку убрать файлы и там. До тех пор, пока хотя бы одна другая " +
            "машина не синхронизируется, прошивка на ней ещё будет видна.",
            "Удаление прошивки", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        var warnings = new List<string>();
        try
        {
            if (!filesShared && !string.IsNullOrEmpty(v.DiskPath) && Directory.Exists(v.DiskPath))
                FileSystemHelpers.RmtreeSafe(v.DiskPath);
        }
        catch (Exception ex) { warnings.Add($"Папка версии: {ex.Message}"); }

        try
        {
            if (!filesShared && !string.IsNullOrEmpty(v.HmiPath) && v.HmiPath.Contains(v.VersionRaw, StringComparison.OrdinalIgnoreCase))
            {
                if (Directory.Exists(v.HmiPath)) FileSystemHelpers.RmtreeSafe(v.HmiPath);
                else if (File.Exists(v.HmiPath)) File.Delete(v.HmiPath);
            }
        }
        catch (Exception ex) { warnings.Add($"HMI-проект: {ex.Message}"); }

        _services.Db.TombstoneFwVersion(v.Id!.Value);
        // Удаление — такое же решение модерации, как «выпустить», и точно так же обязано доехать до
        // коллег с любой машины: узкий канал (ConfigSyncService.PushFirmwareAndModerationOnly) дописывает
        // tombstone в общий конфиг, не дожидаясь полного экспорта администратора.
        ConfigSyncService.RecordAndPushModeration(_services, v.Id!.Value, _services.CurrentUserName);
        _host.ShowStatus($"Удалено: {v.DisplayVersion}", category: NotificationCategory.FirmwareCatalogChanged);
        if (warnings.Count > 0)
            AppMessageBox.Show("Запись удалена из базы, но не все файлы удалось убрать с диска:\n" + string.Join("\n", warnings),
                "Удаление прошивки", MessageBoxButton.OK, MessageBoxImage.Warning);
        LoadFirmwareTab();
    }

    /// <summary>Экспортирует таблицу нумерации версий (типы шкафов, подтипы, контроллеры) в
    /// отдельный Excel-файл, формируя её из текущих данных БД (см. FwVersionTableExportService) —
    /// то есть ровно то, что сейчас настроено в Иерархии на этой машине.</summary>
    private void ExportVersionTable_Click(object sender, RoutedEventArgs e)
    {
        var initialDir = _services.Cfg.RootPath();
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Сохранить таблицу версий",
            Filter = "Excel файлы (*.xlsx)|*.xlsx",
            FileName = $"Antarus_версии_нумерация_{DateTime.Now:yyyyMMdd}.xlsx",
            InitialDirectory = !string.IsNullOrEmpty(initialDir) && Directory.Exists(initialDir) ? initialDir : "",
        };

        bool? shown;
        try
        {
            shown = dlg.ShowDialog();
        }
        catch (ArgumentException)
        {
            // Reproduced live: the native Save dialog's Shell API (IFileDialog) can throw
            // "Value does not fall within the expected range" resolving InitialDirectory into a
            // shell item, even when Directory.Exists() on that exact path returns true — observed
            // with a Cyrillic root_path folder (D:\...\Новая папка\тест). Without this, the button
            // silently did nothing (the exception went uncaught past this handler, past this method
            // entirely). Retry once with no InitialDirectory instead of leaving the operator with a
            // button that appears to do nothing.
            dlg.InitialDirectory = "";
            try { shown = dlg.ShowDialog(); }
            catch (Exception ex2)
            {
                AppMessageBox.Show($"Не удалось открыть диалог сохранения:\n{ex2.Message}", "Таблица версий",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        if (shown != true) return;

        try
        {
            FwVersionTableExportService.Generate(dlg.FileName, _services.Db);
            _host.ShowStatus($"Таблица версий сохранена: {Path.GetFileName(dlg.FileName)}", category: NotificationCategory.HierarchyChanged);
            Process.Start(new ProcessStartInfo(dlg.FileName) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppMessageBox.Show($"Не удалось сохранить таблицу:\n{ex.Message}", "Таблица версий",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ── Быстрый доступ ────────────────────────────────────────────────────────

    private void LoadQuickApps()
    {
        var apps = _services.Cfg.QuickApps();
        AppsGrid.ItemsSource = new ObservableCollection<AppRow>(apps.Select(a => new AppRow { Name = a.Name, Path = a.Path }));

        QuickAppsModeSidebarRadio.Checked -= QuickAppsMode_Changed;
        QuickAppsModeTopRadio.Checked -= QuickAppsMode_Changed;
        QuickAppsModeTopLabeledRadio.Checked -= QuickAppsMode_Changed;
        var mode = _services.Cfg.QuickAppsDisplayMode();
        QuickAppsModeTopRadio.IsChecked = mode == "top";
        QuickAppsModeTopLabeledRadio.IsChecked = mode == "top_labeled";
        QuickAppsModeSidebarRadio.IsChecked = mode is not ("top" or "top_labeled");
        QuickAppsModeSidebarRadio.Checked += QuickAppsMode_Changed;
        QuickAppsModeTopRadio.Checked += QuickAppsMode_Changed;
        QuickAppsModeTopLabeledRadio.Checked += QuickAppsMode_Changed;

        EnableQuickAppsDragDrop();
    }

    /// <summary>Перетаскивание в «Быстрый доступ»: порядок значков меняется мышью, а не только
    /// кнопками «Добавить»/«Удалить» и правкой в таблице. Подсказка показывается рядом — без неё о
    /// перетаскивании не догадываются.</summary>
    private void EnableQuickAppsDragDrop()
    {
        AppsGrid.AllowDrop = true;
        QuickAppsDragHint.Visibility = Visibility.Visible;
    }

    private Point _appDragStart;
    private AppRow? _appDragRow;

    /// <summary>Строка, на которой стоит курсор. Идём вверх по дереву от того, во что ткнули: клик
    /// попадает в ячейку, в текст внутри неё или в саму строку — а знать нам надо строку.</summary>
    private static DataGridRow? RowUnder(DependencyObject? source)
    {
        while (source is not null and not DataGridRow)
            source = VisualTreeHelper.GetParent(source);
        return source as DataGridRow;
    }

    private void AppsGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!AppsGrid.AllowDrop) return;
        _appDragStart = e.GetPosition(null);
        _appDragRow = RowUnder(e.OriginalSource as DependencyObject)?.Item as AppRow;
    }

    /// <summary>Перенос начинается только после заметного движения с зажатой кнопкой — иначе обычный
    /// клик по ячейке (а строки здесь ещё и правят прямо в таблице) превращался бы в перетаскивание,
    /// и отредактировать название стало бы нельзя.</summary>
    private void AppsGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!AppsGrid.AllowDrop || _appDragRow is null) return;
        if (e.LeftButton != MouseButtonState.Pressed) { _appDragRow = null; return; }

        var now = e.GetPosition(null);
        if (Math.Abs(now.X - _appDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(now.Y - _appDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        // В DataObject кладём метку, а не саму строку: WPF тащит данные через COM, и объект страницы
        // туда класть незачем — кто переносится, мы и так помним в поле.
        DragDrop.DoDragDrop(AppsGrid, new DataObject(QuickAppRowFormat, QuickAppRowFormat), DragDropEffects.Move);
    }

    private const string QuickAppRowFormat = "AntarusQuickAppRow";

    private void AppsGrid_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = !AppsGrid.AllowDrop ? DragDropEffects.None
            : e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy
            : e.Data.GetDataPresent(QuickAppRowFormat) && _appDragRow is not null ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void AppsGrid_Drop(object sender, DragEventArgs e)
    {
        if (!AppsGrid.AllowDrop) return;
        if (AppsGrid.ItemsSource is not ObservableCollection<AppRow> apps) return;

        // Перенос строки внутри списка.
        if (e.Data.GetDataPresent(QuickAppRowFormat) && _appDragRow is not null)
        {
            var target = RowUnder(e.OriginalSource as DependencyObject)?.Item as AppRow;
            var from = apps.IndexOf(_appDragRow);
            // Бросили мимо строк (ниже последней) — значит в конец: иначе перенос в самый низ
            // требовал бы попасть ровно в последнюю строку, а это неудобно именно тем, кому нужно.
            var to = target is null ? apps.Count - 1 : apps.IndexOf(target);
            _appDragRow = null;
            if (from < 0 || to < 0 || from == to) return;
            QuickAppOrder.Move(apps, from, to);
            SaveApps("Порядок быстрого доступа сохранён");
            return;
        }

        // Притащили файлы или папки из проводника.
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] dropped) return;
        var added = 0;
        foreach (var path in QuickAppOrder.Acceptable(dropped))
        {
            apps.Add(new AppRow { Name = QuickAppOrder.NameFor(path), Path = path });
            added++;
        }
        if (added == 0) return;
        SaveApps(added == 1
            ? $"Добавлено в быстрый доступ: {apps[^1].Name}"
            : $"Добавлено в быстрый доступ: {added}");
    }

    private void QuickAppsMode_Changed(object sender, RoutedEventArgs e)
    {
        var mode = QuickAppsModeTopLabeledRadio.IsChecked == true ? "top_labeled"
            : QuickAppsModeTopRadio.IsChecked == true ? "top" : "sidebar";
        _services.Cfg.SetQuickAppsDisplayMode(mode);
        _host.ReloadSidebarApps();
    }

    private void AddApp_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выбрать приложение",
            Filter = "Исполняемые файлы (*.exe;*.bat;*.lnk)|*.exe;*.bat;*.lnk|Все файлы (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        if (AppsGrid.ItemsSource is not ObservableCollection<AppRow> apps) return;

        var name = Path.GetFileNameWithoutExtension(dlg.FileName);
        apps.Add(new AppRow { Name = name, Path = dlg.FileName });
        SaveApps($"Добавлено в быстрый доступ: {name}");
    }

    /// <summary>Передвинуть выбранный ярлык на одну строку. Жалоба дословно: «порядок приложений
    /// быстрого доступа менять нельзя» — перетаскивание в таблице, которую правят прямо в ячейках,
    /// срабатывает не с первого раза, и этого достаточно, чтобы человек решил, что способа нет.
    /// Кнопки — способ, который работает всегда.</summary>
    private void MoveApp(int delta)
    {
        if (AppsGrid.ItemsSource is not ObservableCollection<AppRow> apps) return;
        if (AppsGrid.SelectedItem is not AppRow row) return;

        var from = apps.IndexOf(row);
        var to = from + delta;
        if (from < 0 || to < 0 || to >= apps.Count) return;

        QuickAppOrder.Move(apps, from, to);
        // Выделение едет за строкой: иначе второе нажатие двигало бы уже другой ярлык.
        AppsGrid.SelectedItem = row;
        AppsGrid.Focus();
        SaveApps("Порядок быстрого доступа сохранён");
    }

    private void MoveAppUp_Click(object sender, RoutedEventArgs e) => MoveApp(-1);

    private void MoveAppDown_Click(object sender, RoutedEventArgs e) => MoveApp(+1);

    private void DeleteApp_Click(object sender, RoutedEventArgs e)
    {
        if (AppsGrid.SelectedItem is not AppRow row) return;
        (AppsGrid.ItemsSource as ObservableCollection<AppRow>)?.Remove(row);
        SaveApps($"Убрано из быстрого доступа: {row.Name}");
    }

    /// <summary>Правка названия/пути прямо в таблице сохраняется по окончании строки. WPF записывает
    /// отредактированное значение в объект строки уже ПОСЛЕ этого события, поэтому сохранение
    /// откладывается на следующий проход диспетчера — иначе в конфиг ушло бы предыдущее значение
    /// (тот же приём, что в LayoutFallbackGrid_CellEditEnding выше).</summary>
    private void AppsGrid_RowEditEnding(object sender, DataGridRowEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit) return;
        Dispatcher.BeginInvoke(new Action(() => SaveApps("Быстрый доступ сохранён")),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    private void SaveApps(string statusMessage)
    {
        if (AppsGrid.ItemsSource is not ObservableCollection<AppRow> apps) return;
        var list = apps
            .Where(a => !string.IsNullOrWhiteSpace(a.Name) || !string.IsNullOrWhiteSpace(a.Path))
            .Select(a => new QuickApp { Name = a.Name, Path = a.Path })
            .ToList();
        _services.Cfg.SetQuickApps(list);
        _host.ReloadSidebarApps();
        _host.ShowStatus(statusMessage, category: NotificationCategory.SettingsChanged);
    }

    // ═════════════════════════ ПОЧТА (БЕТА) ════════════════════════

    /// <summary>МОЯ ПОЧТА и КАТЕГОРИИ — на одной вкладке с почтой.
    ///
    /// Две жалобы Ильи 16.10.2026 разом: «сделай настройку уведомлений совмещенно с почтой как-то а
    /// то не очень удобно настраивать» и «наладчик который заведен не может настроить себе рассылку
    /// и опять весь спам получает». Раньше категории жили в окне истории уведомлений, а почта — в
    /// настройках, и для одной задачи приходилось ходить в два места; настроить же себе рассылку
    /// наладчик не мог вовсе — вкладка была администраторской.</summary>
    private void LoadMyEmailSection()
    {
        MyEmailInput.Text = _services.Cfg.MyEmail();

        RefreshMyEmailHint();
    }

    private void MyEmail_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingGeneral) return;
        _services.Cfg.SetMyEmail(MyEmailInput.Text);
        RefreshMyEmailHint();
    }

    private void RefreshMyEmailHint()
    {
        var mine = _services.Cfg.MyEmail();
        if (mine.Length == 0)
        {
            MyEmailHint.Text = "Адрес не указан — письма приходят по общему списку без ограничений.";
            return;
        }

        var inRules = EmailRouting.ToSubscriptions(_services.Db.GetEmailRules())
            .Any(sub => string.Equals(sub.Recipient, mine, StringComparison.OrdinalIgnoreCase));

        // Честно говорим, если адреса нет в общем списке: личная настройка рассылку не РАСШИРЯЕТ,
        // и человек иначе ждал бы писем, которых никто ему не назначал.
        MyEmailHint.Text = inRules
            ? "Адрес есть в общем списке. Личные флажки ограничивают события, разрешённые общими правилами и почтовой отправкой."
            : "Этого адреса нет в общем списке рассылки, поэтому письма на него не идут. "
              + "Попросите администратора добавить адрес — ограничения отсюда применятся сразу.";
    }

    /// <summary>One catalog supplies every channel; no navigation or experiment dependencies.</summary>
    private void LoadNotificationCategories()
    {
        var cfg = _services.Cfg;
        cfg.MigrateNotificationEventPreferences();
        var isAdmin = Core.Services.AppSessions.IsAdmin(cfg.CurrentRole());
        NotificationCategoriesPanel.Children.Clear();
        foreach (var group in NotificationCategoryInfo.Events.GroupBy(e => e.Group))
        {
            var rows = new StackPanel();
            foreach (var item in group)
            {
                var category = item.Category;
                var row = new StackPanel { Margin = new Thickness(0, 6, 0, 10), Tag = category };
                var name = new TextBlock { Text = item.Label, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
                name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                row.Children.Add(name);
                var channels = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
                void AddChannel(string title, string channel, bool enabled, Action<bool> save)
                {
                    var box = new CheckBox
                    {
                        Content = title, Tag = channel, IsChecked = enabled,
                        Margin = new Thickness(0, 0, 16, 5),
                    };
                    System.Windows.Automation.AutomationProperties.SetName(box, item.Label + ": " + title);
                    box.Checked += (_, _) => { save(true); if (_host is MainWindowViewModel vm) vm.Notifications.Refresh(); };
                    box.Unchecked += (_, _) => { save(false); if (_host is MainWindowViewModel vm) vm.Notifications.Refresh(); };
                    channels.Children.Add(box);
                }
                AddChannel("В программе", "show", cfg.IsNotificationCategoryEnabled(category), v => cfg.SetNotificationCategoryEnabled(category, v));
                AddChannel("В счётчике", "unread", cfg.IsNotificationCategoryCountedUnread(category), v => cfg.SetNotificationCategoryCountedUnread(category, v));
                AddChannel("Мне на почту", "personal", cfg.IsPersonalEmailEventEnabled(category), v => cfg.SetPersonalEmailEventEnabled(category, v));
                if (isAdmin)
                    AddChannel("Отправлять почтой", "email", cfg.IsEmailEventEnabled(category), v =>
                    {
                        cfg.SetEmailEventEnabled(category, v);
                        DescribeEmailSchedule();
                        RefreshEmailReadiness();
                    });
                row.Children.Add(channels);
                rows.Children.Add(row);
            }
            NotificationCategoriesPanel.Children.Add(new Expander
            {
                Header = group.Key, IsExpanded = true, Content = rows, Margin = new Thickness(0, 0, 0, 8),
            });
        }
    }

    private void LoadEmailTab()
    {
        LoadMyEmailSection();
        LoadNotificationCategories();

        // Списка категорий здесь больше нет: что присылать на адрес, отмечается галочками в окне
        // рассылки (EmailSubscriptionDialog) — выпадающий список позволял выбрать ровно одно.

        EmailEnabledCheck.IsChecked = _services.Cfg.EmailEnabled();
        SmtpHostInput.Text = _services.Cfg.SmtpHost();
        SmtpPortInput.Text = _services.Cfg.SmtpPort().ToString();
        SmtpSslCheck.IsChecked = _services.Cfg.SmtpSsl();
        SmtpUserInput.Text = _services.Cfg.SmtpUser();
        SmtpFromInput.Text = _services.Cfg.SmtpFrom();
        // Пароль обратно В ПОЛЕ НЕ подставляется — и не потому, что его нельзя прочитать, а чтобы
        // сохранение без правки пароля не затирало его тем, что показалось в поле. Пустое поле при
        // сохранении означает «оставить как было» — см. SaveSmtp_Click.
        SmtpPasswordInput.Password = "";
        SmtpStatusText.Text = _services.Cfg.SmtpPassword().Length > 0 ? "Пароль сохранён." : "";

        LoadEmailSchedule();
        RenderEmailRules();
        RefreshEmailReadiness();
    }

    // ── Когда и что слать ─────────────────────────────────────────────
    //
    // Жалоба Ильи: «более обширная настройка — что, как, когда, время и т.п. отправки по почте».
    // Вся арифметика («пора или ещё нет», переход тихих часов через полночь) живёт в
    // Core.Domain.EmailSchedule и проверена тестами; здесь только поля и их сохранение.

    /// <summary>Пока идёт заполнение полей, обработчик переключателей обязан молчать. Без этого
    /// флага возврат на вкладку «Почта» (страница живёт в кэше, LoadEmailTab зовётся снова при
    /// уже IsLoaded == true) запускал бы сохранение ПОСРЕДИ заполнения: режим уже выставлен, а поля
    /// времени и флажки категорий — ещё старые/пустые, и в конфиг уехал бы пустой список категорий.
    /// То есть простой заход на вкладку молча сбрасывал бы настройку.</summary>
    private bool _loadingEmailSchedule;

    private void LoadEmailSchedule()
    {
        _loadingEmailSchedule = true;
        try { FillEmailScheduleFields(); }
        finally { _loadingEmailSchedule = false; }

        DescribeEmailSchedule();
    }

    /// <summary>Расписание заполняется отдельно от немедленно сохраняемых подписок.</summary>
    private void FillEmailScheduleFields()
    {
        var s = _services.Cfg.EmailDelivery();

        EmailModeImmediate.IsChecked = s.Mode == EmailDeliveryMode.Immediate;
        EmailModeEveryN.IsChecked = s.Mode == EmailDeliveryMode.EveryNHours;
        EmailModeDaily.IsChecked = s.Mode == EmailDeliveryMode.DailyAtTime;
        EmailDigestHoursInput.Text = s.DigestHours.ToString();
        EmailDailyAtInput.Text = EmailSchedule.FormatTime(s.DailyAt);
        EmailQuietCheck.IsChecked = s.QuietHoursEnabled;
        EmailQuietFromInput.Text = EmailSchedule.FormatTime(s.QuietFrom);
        EmailQuietToInput.Text = EmailSchedule.FormatTime(s.QuietTo);

    }

    /// <summary>Переключили режим или тихие часы — сохраняем сразу, как и галочка «дублировать».
    /// Кнопка «Сохранить» рядом нужна полям ВВОДА (часы, время): их человек дописывает по символу,
    /// и сохранять «2» из недопечатанного «22:00» нельзя.</summary>
    private void EmailSchedule_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingEmailSchedule) return;
        SaveEmailSchedule_Click(sender, e);
    }

    private void SaveEmailSchedule_Click(object sender, RoutedEventArgs e)
    {
        var mode = EmailModeDaily.IsChecked == true ? EmailDeliveryMode.DailyAtTime
            : EmailModeEveryN.IsChecked == true ? EmailDeliveryMode.EveryNHours
            : EmailDeliveryMode.Immediate;
        _services.Cfg.SetEmailMode(mode);

        var complaints = new List<string>();

        if (int.TryParse(EmailDigestHoursInput.Text.Trim(), out var hours) && hours > 0)
            _services.Cfg.SetEmailDigestHours(hours);
        else if (EmailDigestHoursInput.Text.Trim().Length > 0)
            complaints.Add("шаг сводки — целое число часов");

        // Время, которое не разобралось, НЕ сохраняется и о нём говорится вслух. Молча подставить
        // «09:00» вместо непонятого «9 утра» значит получить письма не тогда, когда просили, и
        // никакого следа почему.
        if (EmailSchedule.ParseTime(EmailDailyAtInput.Text) is { } daily) _services.Cfg.SetEmailDailyAt(daily);
        else complaints.Add("время суточной сводки — в виде 09:00");

        _services.Cfg.SetEmailQuietEnabled(EmailQuietCheck.IsChecked == true);
        if (EmailSchedule.ParseTime(EmailQuietFromInput.Text) is { } from) _services.Cfg.SetEmailQuietFrom(from);
        else complaints.Add("начало тихих часов — в виде 22:00");
        if (EmailSchedule.ParseTime(EmailQuietToInput.Text) is { } to) _services.Cfg.SetEmailQuietTo(to);
        else complaints.Add("конец тихих часов — в виде 08:00");

        DescribeEmailSchedule(complaints);
    }

    /// <summary>Одной строкой — что из этого следует на практике. Настройка расписания проверяется
    /// только ожиданием, поэтому сказать словами, когда ждать письма, здесь важнее обычного.</summary>
    private void DescribeEmailSchedule(List<string>? complaints = null)
    {
        var s = _services.Cfg.EmailDelivery();
        var parts = new List<string>
        {
            s.Mode switch
            {
                EmailDeliveryMode.EveryNHours => $"Сводка раз в {s.DigestHours} ч",
                EmailDeliveryMode.DailyAtTime => $"Сводка раз в сутки в {EmailSchedule.FormatTime(s.DailyAt)}",
                _ => "Каждое уведомление уходит сразу",
            },
        };
        if (s.QuietHoursEnabled)
            parts.Add($"тихо с {EmailSchedule.FormatTime(s.QuietFrom)} по {EmailSchedule.FormatTime(s.QuietTo)}");
        var enabledEvents = NotificationCategoryInfo.All.Count(e => s.CategoryAllowed(e.Category.ToString()));
        parts.Add(enabledEvents == 0 ? "почтовая отправка всех событий отключена"
            : $"разрешена отправка событий: {enabledEvents} из {NotificationCategoryInfo.All.Length}");

        if (s.Mode != EmailDeliveryMode.Immediate)
            parts.Add($"ближайшая отправка — не раньше {EmailSchedule.NextDue(s, DateTime.Now, DateTime.Now):dd.MM HH:mm}");

        var text = string.Join(", ", parts) + ".";
        if (complaints is { Count: > 0 })
            text += " НЕ сохранено: " + string.Join("; ", complaints) + ".";

        EmailScheduleStatusText.Text = text;
        EmailScheduleStatusText.Foreground = (System.Windows.Media.Brush)FindResource(
            complaints is { Count: > 0 } ? "WarningBrush" : "TextMutedBrush");
    }

    // ── Удалённый доступ к рабочему ПК ────────────────────────────────

    private void RefreshRemoteAccessState()
    {
        if (!Core.Services.AppSessions.IsSuperAdmin(_services.Cfg.CurrentRole())) return;

        var hasTarget = _services.Cfg.HasRemoteTarget();
        ConnectRemoteBtn.IsEnabled = hasTarget;
        var target = hasTarget
            ? $"Рабочий ПК: ID {_services.Cfg.RustDeskTargetId()}."
            : "Сначала перетащите файл с настройками.";
        var installation = RustDeskService.ResolveExe(null) is not null
            ? "RustDesk установлен."
            : "RustDesk на этом компьютере не найден. Установите его, чтобы подключаться.";
        var password = string.IsNullOrEmpty(_services.Cfg.RustDeskTargetPassword())
            ? "Пароль не сохранён."
            : "Пароль сохранён.";
        RemoteAccessStatusText.Text = $"{target}\n{installation}\n{password}";
    }

    private void RemoteAccess_Click(object sender, MouseButtonEventArgs e) => PickRemoteAccessFile();

    private void PickRemoteAccessFile_Click(object sender, RoutedEventArgs e) => PickRemoteAccessFile();

    private void RemoteAccess_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = Core.Services.AppSessions.IsSuperAdmin(_services.Cfg.CurrentRole()) &&
                    e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void RemoteAccess_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
            ApplyRemoteAccessFile(paths[0]);
        e.Handled = true;
    }

    private void PickRemoteAccessFile()
    {
        if (!Core.Services.AppSessions.IsSuperAdmin(_services.Cfg.CurrentRole())) return;

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выбрать файл с настройками удалённого доступа",
            Filter = "Все файлы (*.*)|*.*|Файлы настроек (*.txt;*.json;*.env;*.ini;*.cfg;*.csv)|*.txt;*.json;*.env;*.ini;*.cfg;*.csv",
        };
        if (dlg.ShowDialog() == true) ApplyRemoteAccessFile(dlg.FileName);
    }

    /// <summary>Ошибки чтения и применения остаются в строке состояния; содержимое файла с
    /// паролем и ключом не попадает ни в сообщения об исключениях, ни в журнал.</summary>
    private void ApplyRemoteAccessFile(string path)
    {
        if (!Core.Services.AppSessions.IsSuperAdmin(_services.Cfg.CurrentRole())) return;

        string content;
        try
        {
            if (Directory.Exists(path))
            {
                RemoteAccessStatusText.Text = "Это папка. Нужен сам файл с настройками удалённого доступа.";
                return;
            }
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                RemoteAccessStatusText.Text = "Файл не найден.";
                return;
            }
            if (info.Length > RemoteAccessConfigFile.MaxReasonableBytes)
            {
                RemoteAccessStatusText.Text = "Файл слишком большой для настроек удалённого доступа — похоже, это не он.";
                return;
            }
            content = File.ReadAllText(path);
        }
        catch (Exception)
        {
            RemoteAccessStatusText.Text = "Не удалось прочитать файл. Возможно, он занят или нет прав доступа.";
            return;
        }

        try
        {
            var parsed = RemoteAccessConfigFile.Parse(content);
            if (!parsed.Ok)
            {
                RemoteAccessStatusText.Text = parsed.Error!;
                return;
            }

            // Ручной пароль предыдущей машины не должен перекрыть пароль новой цели.
            RemoteAccessPasswordBox.Clear();
            _services.Cfg.ApplyRemoteAccessConfig(parsed);
            RefreshRemoteAccessState();
            RemoteAccessStatusText.Text = "Настройки применены.\n" + RemoteAccessStatusText.Text;
        }
        catch (Exception)
        {
            // Применение могло успеть сохранить цель до ошибки записи конфига RustDesk.
            RefreshRemoteAccessState();
            RemoteAccessStatusText.Text = "Не удалось применить настройки удалённого доступа. Проверьте файл и права доступа.\n" +
                                          RemoteAccessStatusText.Text;
        }
    }

    private void ConnectRemote_Click(object sender, RoutedEventArgs e)
    {
        if (!Core.Services.AppSessions.IsSuperAdmin(_services.Cfg.CurrentRole())) return;

        if (!_services.Cfg.HasRemoteTarget())
        {
            RemoteAccessStatusText.Text = "Сначала перетащите файл с настройками";
            return;
        }
        var exe = RustDeskService.ResolveExe(null);
        if (exe is null)
        {
            RemoteAccessStatusText.Text = "RustDesk на этом компьютере не найден. Установите его, чтобы подключаться.";
            return;
        }

        try
        {
            var id = _services.Cfg.RustDeskTargetId();
            var manualPassword = RemoteAccessPasswordBox.Password;
            var password = !string.IsNullOrEmpty(manualPassword) ? manualPassword : _services.Cfg.RustDeskTargetPassword();
            var arguments = RustDeskService.BuildConnectArguments(id, password);
            // Запоминаем ручной пароль только после проверки допустимых символов.
            if (!string.IsNullOrEmpty(manualPassword)) _services.Cfg.SetRustDeskTargetPassword(manualPassword);
            using var process = Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = true });
            if (process is null)
            {
                RemoteAccessStatusText.Text = "Не удалось запустить RustDesk.";
                return;
            }
            RemoteAccessPasswordBox.Clear();
            RefreshRemoteAccessState();
            RemoteAccessStatusText.Text = "RustDesk запущен.\n" + RemoteAccessStatusText.Text;
        }
        catch (ArgumentException)
        {
            RemoteAccessStatusText.Text = "Недопустимые символы в ID или пароле";
        }
        catch (Exception)
        {
            RemoteAccessStatusText.Text = "Не удалось запустить RustDesk.";
        }
    }

    // ── Реквизиты почты файлом ────────────────────────────────────────
    //
    // Второй путь к тому же самому, а не замена полям: просьба была «подключать как конфигом,
    // так и вручную». Файл только заполняет поля — сохранение всё равно идёт через общий путь,
    // чтобы не завестись второй способ записывать настройки, который потом разойдётся с первым.

    private void MailSecrets_Click(object sender, MouseButtonEventArgs e) => PickMailSecretsFile();

    private void MailSecrets_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void MailSecrets_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
            ApplyMailSecretsFile(paths[0]);
    }

    private void PickMailSecretsFile()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выбрать файл с реквизитами почты",
            // «Все файлы» первым фильтром — как и у ключей хранилища: имя и расширение задаём не мы.
            Filter = "Все файлы (*.*)|*.*|Файлы настроек (*.txt;*.json;*.env;*.ini;*.cfg)|*.txt;*.json;*.env;*.ini;*.cfg",
        };
        if (dlg.ShowDialog() == true) ApplyMailSecretsFile(dlg.FileName);
    }

    /// <summary>Читает файл и раскладывает его по полям. Всё, что может пойти не так (папку перетащили,
    /// файл занят, внутри не то), заканчивается понятной строкой в состоянии, а не исключением:
    /// эту настройку делает не программист.
    ///
    /// В поля кладётся только то, что В ФАЙЛЕ ДЕЙСТВИТЕЛЬНО ЕСТЬ. Половинчатый файл не должен
    /// вычищать уже заполненное: человек добавляет настройки, а не начинает с нуля.</summary>
    private void ApplyMailSecretsFile(string path)
    {
        string content;
        try
        {
            if (Directory.Exists(path))
            {
                SmtpStatusText.Text = "Это папка. Нужен сам файл с настройками почты.";
                return;
            }
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                SmtpStatusText.Text = "Файл не найден.";
                return;
            }
            if (info.Length > MailSecretsFile.MaxReasonableBytes)
            {
                SmtpStatusText.Text = "Файл слишком большой для настроек почты — похоже, это не он.";
                return;
            }
            content = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            SmtpStatusText.Text = $"Не удалось прочитать файл: {ex.Message}";
            return;
        }

        var parsed = MailSecretsFile.Parse(content);
        if (!parsed.Ok)
        {
            SmtpStatusText.Text = parsed.Error!;
            return;
        }

        var filled = new List<string>();
        SmtpHostInput.Text = parsed.Host;
        filled.Add("сервер");
        if (parsed.Port > 0) { SmtpPortInput.Text = parsed.Port.ToString(); filled.Add("порт"); }
        if (parsed.UseSsl is { } ssl) { SmtpSslCheck.IsChecked = ssl; filled.Add("SSL"); }
        if (parsed.User.Length > 0) { SmtpUserInput.Text = parsed.User; filled.Add("логин"); }
        if (parsed.From.Length > 0) { SmtpFromInput.Text = parsed.From; filled.Add("«от кого»"); }
        if (parsed.Password.Length > 0) { SmtpPasswordInput.Password = parsed.Password; filled.Add("пароль"); }

        // Сохраняем сразу и тем же путём, что и кнопка «Сохранить»: иначе человек, перетащивший
        // файл и ушедший с вкладки, остался бы без настроек и с полной уверенностью, что всё готово.
        SaveSmtp_Click(this, new RoutedEventArgs());

        SmtpStatusText.Text = $"Из файла взято: {string.Join(", ", filled)}. Сохранено.";
    }

    /// <summary>Одной строкой — уйдёт ли письмо на самом деле. См. EmailReadiness.</summary>
    private void RefreshEmailReadiness()
    {
        var rules = _services.Db.GetEmailRules();
        var smtp = _services.Cfg.Smtp();
        var anyEvents = NotificationCategoryInfo.All.Any(e => _services.Cfg.IsEmailEventEnabled(e.Category));
        EmailReadyText.Text = anyEvents ? EmailReadiness.Describe(smtp, rules)
            : "Почтовая отправка событий отключена: ни одно событие не выбрано в подписках.";
        EmailReadyText.Foreground = (System.Windows.Media.Brush)FindResource(
            anyEvents && EmailReadiness.Ready(smtp, rules) ? "SuccessBrush" : "WarningBrush");
    }

    /// <summary>Опрос почтового сервера — то же, что делают руками через консоль: открыть соединение,
    /// прочитать баннер, сказать EHLO и посмотреть, что сервер умеет.
    ///
    /// Перебирается вписанный адрес И обычные имена по домену «От кого» — см.
    /// SmtpProbe.BuildCandidates. Ровно на этом была жалоба: «нажимаю определить сервер, он находил,
    /// но автоматически не подставляет». Вписанный по памяти неверный адрес останавливал поиск на
    /// себе, и кнопка не подставляла НИЧЕГО.
    ///
    /// Пароль здесь НЕ нужен и письмо НЕ отправляется: иначе непонятно, в чём беда — в адресе,
    /// в порте или в пароле.</summary>
    private async void DetectSmtp_Click(object sender, RoutedEventArgs e)
    {
        var typed = SmtpHostInput.Text.Trim();
        var candidates = SmtpProbe.BuildCandidates(typed, SmtpFromInput.Text.Trim());

        if (candidates.Count == 0)
        {
            SmtpStatusText.Text = "Укажите адрес сервера или адрес «От кого» — по домену из него сервер можно найти самому.";
            return;
        }

        DetectSmtpBtn.IsEnabled = false;
        SmtpStatusText.Text = $"Опрашиваем {string.Join(", ", candidates)}…";

        var found = await Task.Run(() =>
        {
            var last = SmtpProbe.Probe("", 0);
            foreach (var host in candidates)
            {
                last = SmtpProbe.ProbeCommonPorts(host, 4000);
                if (last.Ok) return last;
            }
            return last;
        });

        DetectSmtpBtn.IsEnabled = true;

        if (!found.Ok)
        {
            SmtpStatusText.Text = found.Error!;
            return;
        }

        var replacedTyped = typed.Length > 0 && !string.Equals(typed, found.Host, StringComparison.OrdinalIgnoreCase);

        SmtpHostInput.Text = found.Host;
        SmtpPortInput.Text = found.Port.ToString();
        // Порт 465 — это TLS с первой секунды, 587/25 — STARTTLS поверх открытого соединения. SmtpClient
        // в обоих случаях хочет EnableSsl, если сервер шифрование умеет.
        SmtpSslCheck.IsChecked = found.StartTls || found.Port == 465;

        // Логин подставляем только в ПУСТОЕ поле и только когда сервер прямо сказал, что вход
        // нужен: у большинства серверов логин и есть адрес «От кого», и человек, которому не
        // объяснили, что требуется пароль, уходит с настройкой, которая не отправит ни одного
        // письма. Затирать уже вписанный логин догадкой нельзя — он мог отличаться от адреса
        // (DOMAIN\user на Exchange).
        var filledUser = false;
        if (found.NeedsAuth && SmtpUserInput.Text.Trim().Length == 0 && SmtpFromInput.Text.Trim().Length > 0)
        {
            SmtpUserInput.Text = SmtpFromInput.Text.Trim();
            filledUser = true;
        }

        SaveSmtp_Click(this, new RoutedEventArgs());

        var parts = new List<string>();
        if (replacedTyped)
            // Молча подменить вписанный человеком адрес нельзя: он потом будет искать, почему в поле
            // не то, что он набирал, и решит, что программа «сама переписывает настройки».
            parts.Add($"Вписанный {typed} не ответил — подставлен {found.Host}, порт {found.Port}");
        else
            parts.Add($"Нашёлся: {found.Host}, порт {found.Port}");
        parts.Add(SmtpSslCheck.IsChecked == true ? "SSL включён" : "SSL выключен");
        if (found.Banner.Length > 0) parts.Add($"сервер представился: {found.Banner}");
        if (found.NeedsAuth)
        {
            parts.Add(filledUser
                ? $"сервер ТРЕБУЕТ логин и пароль — логин подставлен ({SmtpUserInput.Text}), пароль впишите сами"
                : "сервер ТРЕБУЕТ логин и пароль");
        }
        else
        {
            parts.Add("вход не требуется");
        }
        if (found.CertificateSubject.Length > 0) parts.Add($"сертификат: {found.CertificateSubject}");
        parts.Add("всё подставленное сохранено");
        SmtpStatusText.Text = string.Join(". ", parts) + ".";

        RefreshEmailReadiness();
    }

    private void EmailEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _services.Cfg.SetEmailEnabled(EmailEnabledCheck.IsChecked == true);
        RefreshEmailReadiness();
    }

    private void SaveSmtp_Click(object sender, RoutedEventArgs e)
    {
        _services.Cfg.SetSmtpHost(SmtpHostInput.Text);
        if (int.TryParse(SmtpPortInput.Text.Trim(), out var port) && port > 0)
            _services.Cfg.SetSmtpPort(port);
        _services.Cfg.SetSmtpSsl(SmtpSslCheck.IsChecked == true);
        _services.Cfg.SetSmtpUser(SmtpUserInput.Text);
        _services.Cfg.SetSmtpFrom(SmtpFromInput.Text);
        // Пустое поле — «не трогать», а не «стереть»: иначе правка порта молча роняла бы почту
        // целиком. Чтобы убрать пароль, очищают логин.
        if (SmtpPasswordInput.Password.Length > 0)
            _services.Cfg.SetSmtpPassword(SmtpPasswordInput.Password);
        else if (SmtpUserInput.Text.Trim().Length == 0)
            _services.Cfg.SetSmtpPassword("");

        SmtpPasswordInput.Password = "";
        SmtpStatusText.Text = "Сохранено.";
    }

    private void TestEmailToInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) TestSmtp_Click(sender, e);
    }

    /// <summary>Пробное письмо — себе или по вписанному адресу. Жалоба Ильи: «не могу тестовое письмо
    /// отправить конкретному email». Пустое поле оставлено прежним поведением (письмо на «От кого»):
    /// привычная кнопка не должна вдруг начать требовать ввода.
    ///
    /// Здесь ошибка почты говорится вслух целиком; в бою о ней сообщается один раз на переходе в
    /// «не работает» (см. NotificationCenter.ReportMailResult), а не на каждое событие.</summary>
    private async void TestSmtp_Click(object sender, RoutedEventArgs e)
    {
        SaveSmtp_Click(sender, e);

        // Галочка «дублировать» здесь принудительно включена: проверка связи с сервером не должна
        // зависеть от того, включено ли дублирование, — его как раз и настраивают после проверки.
        var smtp = _services.Cfg.Smtp() with { Enabled = true };

        var target = EmailTestTarget.Resolve(TestEmailToInput.Text, smtp.From);
        if (!target.Ok)
        {
            SmtpStatusText.Text = target.Error;
            return;
        }
        var to = target.Address;

        SmtpStatusText.Text = $"Отправляем на {to}…";
        var error = await Task.Run(() => EmailNotifier.Send(smtp, new[] { to },
            "Antarus ПО Finder: проверка почты",
            $"Это пробное письмо из настроек Antarus ПО Finder, отправлено на {to}. "
            + "Если оно пришло — почтовый сервер настроен верно."));

        if (error.Length > 0)
        {
            SmtpStatusText.Text = $"Письмо на {to} НЕ отправлено. {error}";
            return;
        }

        // Главное здесь — НЕ сказать «всё работает». Пробное письмо идёт в ОБХОД и галочки
        // дублирования, и списка получателей — оно проверяет только связь с сервером. Именно на этом
        // и обожглись: «тестовое письмо дошло, опубликовал прошивку — и письмо не отправилось».
        var rules = _services.Db.GetEmailRules();
        var problems = EmailReadiness.Problems(_services.Cfg.Smtp(), rules);
        var where = target.ToSelf ? $"на {to} (адрес «От кого»)" : $"на {to}";
        SmtpStatusText.Text = problems.Count == 0
            ? $"Письмо отправлено {where}. Дублирование настроено и работает."
            : $"Письмо отправлено {where} — значит, сервер доступен. НО уведомления по-прежнему НЕ будут дублироваться: "
              + string.Join("; ", problems) + ".";

        RefreshEmailReadiness();
    }


    /// <summary>Список рассылок — ПО СТРОКЕ НА АДРЕС, а не по строке на «категория+адрес».
    ///
    /// Жалобы Ильи 15.10.2026: «надо сделать чтобы выбор что получать на почту не выпадающим списком
    /// было где можно что-то одно выбрать, а что-то конкретное» и «нужно добавить для почт что
    /// заведены редакт рассылки что получать и почты в целом».
    ///
    /// В хранилище правила так и остаются по одной категории на строку (они ездят в общем конфиге, и
    /// менять формат ради экрана нельзя) — свернуть их в подписки умеет EmailRouting.</summary>
    private void RenderEmailRules()
    {
        EmailRulesPanel.Children.Clear();
        var subscriptions = EmailRouting.ToSubscriptions(_services.Db.GetEmailRules());
        EmailRulesEmptyText.Visibility = subscriptions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var sub in subscriptions)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var who = new TextBlock { Text = sub.Recipient, VerticalAlignment = VerticalAlignment.Center };
            // Группа AD подписана явно: строка без собачки легко читается как опечатка, а она
            // намеренная — и раскрывает её почтовый сервер, а не мы.
            if (!EmailRouting.LooksLikeMailbox(sub.Recipient)) who.Text += "  — группа AD";

            var what = new TextBlock
            {
                Text = sub.Everything
                    ? "всё подряд"
                    : string.Join(", ", sub.Categories.Select(LabelForCategoryId)),
                Style = (Style)FindResource("MutedText"),
                TextWrapping = TextWrapping.Wrap,
            };

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(who);
            text.Children.Add(what);
            Grid.SetColumn(text, 0);

            var edit = new Button
            {
                Content = "Изменить",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(10, 2, 10, 2),
                Margin = new Thickness(8, 0, 6, 0),
                ToolTip = "Поправить адрес и то, что на него присылать",
            };
            var captured = sub;
            edit.Click += (_, _) => EditSubscription(captured);
            Grid.SetColumn(edit, 1);

            var del = new Button
            {
                Content = "×",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(10, 2, 10, 2),
                ToolTip = "Убрать адрес из рассылки целиком",
            };
            del.Click += (_, _) =>
            {
                if (AppMessageBox.Show($"Убрать «{captured.Recipient}» из рассылки?", "Почта",
                        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                    return;
                ReplaceSubscription(captured.Recipient, null);
            };
            Grid.SetColumn(del, 2);

            row.Children.Add(text);
            row.Children.Add(edit);
            row.Children.Add(del);
            EmailRulesPanel.Children.Add(row);
        }
    }

    private void AddEmailRule_Click(object sender, RoutedEventArgs e) => EditSubscription(null);

    private void EditSubscription(EmailRouting.EmailSubscription? existing)
    {
        var next = EmailSubscriptionDialog.Edit(Window.GetWindow(this), existing);
        if (next is null) return;
        ReplaceSubscription(existing?.Recipient, next);
    }

    /// <summary>Заменить всё, что заведено на адрес, новым набором. Сначала сносим старые строки
    /// этого адреса, потом пишем новые: иначе снятая галочка осталась бы в хранилище и человек
    /// продолжал бы получать то, от чего отписался.
    ///
    /// <paramref name="next"/> = null — адрес убирают целиком.</summary>
    private void ReplaceSubscription(string? oldRecipient, EmailRouting.EmailSubscription? next)
    {
        var rules = _services.Db.GetEmailRules();
        if (!string.IsNullOrWhiteSpace(oldRecipient))
            foreach (var r in rules.Where(r => string.Equals(r.Recipient, oldRecipient, StringComparison.OrdinalIgnoreCase)))
                _services.Db.DeleteEmailRule(r.Id);

        if (next is not null)
        {
            if (next.Everything) _services.Db.AddEmailRule("", next.Recipient);
            else foreach (var category in next.Categories) _services.Db.AddEmailRule(category, next.Recipient);
        }

        RenderEmailRules();
        RefreshEmailReadiness();
        _host.ShowStatus(next is null
            ? $"Адрес убран из рассылки: {oldRecipient}"
            : $"Рассылка сохранена: {next.Recipient}", category: NotificationCategory.SettingsChanged);
    }

    private static string LabelForCategoryId(string id) =>
        Enum.TryParse<NotificationCategory>(id, out var parsed)
            ? NotificationCategoryInfo.Label(parsed)
            // Неизвестная категория — это правило из более новой версии программы, приехавшее
            // синхронизацией. Показываем как есть и НЕ удаляем: чужая настройка не наше дело.
            : id;
}
