using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Threading.Tasks;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Core.Services.RemoteAssist;

namespace AntarusPoFinder.App.Views;

public partial class SearchView : UserControl
{
    private readonly AppServices _services;
    private readonly IAppHost _host;
    private Dictionary<int, EquipmentSubType> _subtypesById = new();

    /// <summary>Exact query text (+ mode/exact-word) the layout-fallback question was already
    /// resolved for during this page instance's lifetime — see ConfirmLayoutFallback. Without this,
    /// every silent re-run of the SAME unchanged query (RefreshIfActive on tab switch, background
    /// config-sync ticks via MainWindowViewModel.RefreshSearchIfActive, closing an edit-tags dialog
    /// which calls PerformSearch() again) re-asked "это точно оно?" from scratch AND recorded a
    /// fresh yes/no vote each time — burning through LayoutFallbackDecisionThreshold's vote margin
    /// on repeated re-searches of text the operator never touched again, not genuinely new searches.
    /// Real bug report: answered "да" once, then just switching tabs asked again for the same typed
    /// text. Cleared whenever the actual query text changes (a new/different query is always asked
    /// fresh, exactly as before) — see PerformSearch.</summary>
    private string? _lastLayoutFallbackResolvedKey;
    private bool _lastLayoutFallbackResolvedYes;

    // Расширения панели жили здесь своим списком («KincoHmiExts») — и разошлись с тем, по которому
    // проект панели реально ОТКРЫВАЕТСЯ: .fsprj добавили в PlcOpenResolver.HmiExtensions, а сюда нет.
    // Версия с проектом FStudio в папке версии получалась «без HMI» на карточке, хотя кнопка «Открыть
    // HMI проект» этот же файл нашла бы. Теперь список один — см. PlcOpenResolver.IsHmiProjectFile.

    /// <summary>Exposes specific named controls to OnboardingOverlay (MainWindow.ShowOnboarding) —
    /// x:Name fields are private to this partial class by default, so the tour can't reach them
    /// directly. Returns null for an unknown key rather than throwing, so a tour step silently
    /// skips instead of crashing if this ever falls out of sync with the tour's step list.</summary>
    public FrameworkElement? OnboardingTarget(string key) => key switch
    {
        "input" => SearchInput,
        "mode" => ModeSelectorPanel,
        _ => null,
    };

    public SearchView(AppServices services, IAppHost host)
    {
        InitializeComponent();
        _services = services;
        _host = host;
        _services.FirmwareTestProfileChanged += (_, _) =>
        {
            // Сразу убрать старые карточки: после переключения они ведут в другой профиль.
            _searchGeneration++;
            ResultsPanel.Children.Clear();
            ClearSchemaResults();
            StatusLabel.Text = _services.FirmwareTestIndex is null ? "Обычная папка прошивок" : "Тестовая папка прошивок";
            if (_services.FirmwareTestIndex is not null && FwModeRadio.IsChecked == true) PerformSearch();
        };
        // Галочка «показывать все версии» запоминается на этой машине: её включают под свою работу
        // (модерация — «видеть, что есть и что надо подгрузить»), а не на один запрос. Ставится
        // ПОСЛЕ присваивания _services: обработчик Checked тут же попробует сохранить значение.
        ShowAllVersionsCheck.IsChecked = _services.Cfg.SearchShowAllVersions();
        ShowRolledBackCheck.IsChecked = _services.Cfg.SearchShowRolledBack();
        UpdateFiltersButton();
        RefreshAllVersionsBanner();
        HideParamFilesMode();
    }

    /// <summary>Где живут «Точный поиск» и «Показывать все версии»: в бете — внутри панели фильтров,
    /// в рабочей версии — там же, где и были, в строке переключателя режимов.
    ///
    /// Переделки вида едут только бетой — таков уговор: в основной версии меняются баги, а не
    /// привычки. Код при этом общий (бета и рабочая отличаются одной константой сборки), поэтому
    /// развилка нужна здесь, а не двумя ветками репозитория, которые неизбежно разъедутся.
    ///
    /// Элементы именно ПЕРЕНОСЯТСЯ, а не дублируются: две копии галочки — это два состояния, из
    /// которых код читает одно, и расхождение проявилось бы уже у пользователя.</summary>
    /// <summary>Убрать пилюлю «Параметры ПЧ/УПП» из переключателя режимов.
    ///
    /// Режимов было два на одно и то же: «Параметры ПЧ/УПП» искали .par-файлы — проприетарные
    /// выгрузки конфигуратора, которые открывают программой вендора, — а «Таблицы параметров»
    /// ищут задание на настройку, которое читают глазами и по которому работают на объекте.
    /// Илья: «у нас же теперь только таблица». Пилюля, за которой нет работы, в ряду из четырёх
    /// кнопок стоит дороже, чем кажется: по ней промахиваются и получают пустую выдачу.
    ///
    /// Режим НЕ удалён из кода, спрятана только кнопка: поиск по файлам параметров остаётся рабочим
    /// (его зовёт переход из карточки), и выкидывать его вместе с разбором, тестами и данными
    /// означало бы ломать то, что ещё лежит у людей на дисках. Исчезает ручка, а не механизм.
    ///
    /// Кодом, а не Visibility="Collapsed" в разметке: прятать пилюлю и возвращать выбранный режим
    /// на место — одно решение, и разносить его на два файла нельзя.</summary>
    private void HideParamFilesMode()
    {
        ParamsModeRadio.Visibility = Visibility.Collapsed;
        // Режим мог остаться выбранным с прошлого запуска — тогда человек увидел бы выдачу режима,
        // кнопки которого на экране нет.
        if (ParamsModeRadio.IsChecked == true) FwModeRadio.IsChecked = true;
    }

    // ── Search ────────────────────────────────────────────────────────────

    private void SearchInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        // Enter — «искать прямо сейчас»: отменяем отложенный запуск, чтобы он не повторил тот же
        // поиск ещё раз через долю секунды.
        _liveSearchTimer?.Stop();
        PerformSearch();
    }

    // ── Поиск по мере ввода ───────────────────────────────────────────────
    // Кнопка «Найти» осталась (немедленный запуск), но ждать её больше не нужно: выдача
    // перезапускается сама через паузу после последнего нажатия клавиши. Устаревшие результаты
    // отбрасываются уже существующим механизмом поколений (_searchGeneration) — поздний ответ
    // прошлого запроса не перетирает свежий.

    private DispatcherTimer? _liveSearchTimer;

    /// <summary>Запрос, по которому последний раз реально запускался поиск — чтобы правка, не
    /// меняющая сути (например, добавленный в конце пробел), не гоняла поиск и обход диска заново.</summary>
    private string _lastLiveQuery = "";

    /// <summary>true, пока идёт поиск, запущенный НЕ кнопкой/Enter'ом, а паузой в наборе. Гасит
    /// подсказку про раскладку клавиатуры (см. LayoutFallbackAllowed): модальный вопрос «вы имели в
    /// виду вот это?» посреди набора текста — ровно то, чего в живом поиске быть не должно. По Enter
    /// и по кнопке «Найти» вопрос задаётся как раньше.</summary>
    private bool _liveSearchPass;

    private void SearchInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!SearchLiveQuery.AutoSearchApplies(CurrentMode == SearchMode.Schemas)) return;
        if (!SearchLiveQuery.QueryChanged(SearchInput.Text, _lastLiveQuery)) return;

        _liveSearchTimer ??= CreateLiveSearchTimer();
        // Перезапуск таймера с нуля на каждое нажатие — это и есть debounce: поиск уйдёт один раз,
        // когда оператор перестанет печатать, а не на каждую букву.
        _liveSearchTimer.Stop();
        _liveSearchTimer.Start();
    }

    private DispatcherTimer CreateLiveSearchTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SearchLiveQuery.DebounceMs) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            RunLiveSearch();
        };
        return timer;
    }

    private void RunLiveSearch()
    {
        if (!SearchLiveQuery.AutoSearchApplies(CurrentMode == SearchMode.Schemas)) return;
        if (!SearchLiveQuery.QueryChanged(SearchInput.Text, _lastLiveQuery)) return;

        // Стёрли запрос и фильтров нет — на экране не должна оставаться выдача по тексту, которого
        // в поле уже нет. Тот же вид, что после «Сбросить поиск».
        if (!SearchLiveQuery.HasSomethingToSearch(SearchInput.Text, !ActiveFilters().IsEmpty))
        {
            _lastLiveQuery = "";
            ClearResultsView();
            return;
        }

        _liveSearchPass = true;
        try { PerformSearch(); }
        finally { _liveSearchPass = false; }
    }

    /// <summary>Пустой экран выдачи — общий для «Сбросить поиск» и для стёртого до конца запроса.</summary>
    private void ClearResultsView()
    {
        _searchGeneration++;
        ResultsPanel.Children.Clear();
        ClearSchemaResults();
        StatusLabel.Text = "";
        EmptyLabel.Text = "Введите запрос — выдача обновится сама";
        EmptyLabel.Visibility = Visibility.Visible;
    }

    /// <summary>Клик по строке поиска выделяет весь запрос целиком — чтобы новый запрос вставлялся
    /// одним Ctrl+V поверх старого, без предварительной чистки поля. Оба обработчика нужны вместе:
    /// GotKeyboardFocus выделяет при переходе фокуса (Tab, программный Focus), а PreviewMouseLeft-
    /// ButtonDown перехватывает клик мышью — иначе WPF сразу после выделения поставил бы каретку в
    /// точку клика и снял его.
    ///
    /// Важно, что выделяет и клик по УЖЕ активному полю: после набора запроса фокус остаётся в
    /// строке, и «выделять только при получении фокуса» означало бы, что в самом частом случае
    /// (посмотрел выдачу — вставляю следующий запрос) клик даёт каретку, а не выделение. Повторный
    /// клик, когда всё уже выделено, пропускается — так остаётся возможность поставить каретку и
    /// поправить запрос руками.</summary>
    private void SearchInput_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => SearchInput.SelectAll();

    private void SearchInput_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (SearchInput.IsKeyboardFocusWithin
            && SearchInput.Text.Length > 0
            && SearchInput.SelectionLength == SearchInput.Text.Length)
            return;

        e.Handled = true;
        SearchInput.Focus();
        SearchInput.SelectAll();
    }

    // ── Фильтры ───────────────────────────────────────────────────────────
    // Отдельной кнопкой и свёрнуты по умолчанию: в строке поиска и так три кнопки, а фильтры нужны
    // не каждый раз. Списки наполняются при первом раскрытии и при каждом последующем — справочники
    // и теги меняются (загрузили прошивку, приехала синхронизация), и показывать вчерашний набор
    // значений хуже, чем лишний раз спросить БД: это локальные быстрые запросы, не поход на диск.

    /// <summary>internal (не private) — только чтобы DedupeFilterOptions/SubtypeFilterLabel ниже
    /// можно было проверить тестом напрямую, без поднятия самого WPF-контрола (см. AssemblyInfo.cs,
    /// InternalsVisibleTo("AntarusPoFinder.Tests") — уже используется так же для AppUpdateService).</summary>
    /// <param name="Order">Место в справочнике (sort_order), по которому список и выстраивается.
    /// Дословно: «не в алфавитном порядке в выпадающем списке выдавать, а по фактическому номеру
    /// типа подтипа: 1 ПЖ, 2 его. И также с подтипами». Алфавит ставит «ВЗУ» перед «ПЖ», хотя в
    /// справочнике, на диске и в голове у людей порядок другой. null — порядка нет (расширения и
    /// прочее), такие варианты сортируются по подписи и идут после упорядоченных.</param>
    internal sealed record FilterOption(string Label, int? Id = null, string? Text = null, int? Order = null);

    /// <summary>Варианты фильтра «Сборки под шкаф». Текст варианта и есть его значение: Id у них
    /// нет, сравнивать больше не по чему (см. FillFilter).</summary>
    private const string OpcFilterAll = "Показывать";
    private const string OpcFilterOnly = "opc-only";
    private const string OpcFilterWithout = "opc-none";

    private enum SearchMode { Firmware, Params, ParamTables, Schemas }

    /// <summary>Что сейчас выбрано в переключателе режимов. Через null-условные обращения:
    /// FwModeRadio.IsChecked="True" в XAML поднимает Checked ещё до того, как соседним радиокнопкам
    /// присвоены поля x:Name (см. AnimateModeThumb).</summary>
    private SearchMode CurrentMode =>
        SchemasModeRadio?.IsChecked == true ? SearchMode.Schemas :
        ParamTablesModeRadio?.IsChecked == true ? SearchMode.ParamTables :
        ParamsModeRadio?.IsChecked == true ? SearchMode.Params : SearchMode.Firmware;

    private bool FiltersVisible => FiltersPanel.Visibility == Visibility.Visible;

    private void ToggleFilters_Click(object sender, RoutedEventArgs e)
    {
        if (FiltersVisible)
        {
            FiltersPanel.Visibility = Visibility.Collapsed;
            UpdateFiltersButton();
            return;
        }

        ReloadFilterOptions();
        FiltersPanel.Visibility = Visibility.Visible;
        UpdateFiltersButton();
    }

    private void ReloadFilterOptions()
    {
        var groups = _services.Db.GetAllEquipmentGroups();
        var controllers = _services.Db.GetAllControllerModels();

        FillFilter(FilterGroupCombo, "Тип шкафа: любой",
            groups.Where(g => g.Id is not null).Select(g => new FilterOption(g.Name, g.Id, Order: g.SortOrder)));
        ReloadSubtypeFilter();
        // Контроллеры подписываются производителем и идут его группами: «Segnetics · SMH4»,
        // «ОВЕН · ПЛК210», «ОВЕН · ПЛК110-60 v2». Это ответ на жалобу 25.12.2026 — ОВЕНы стояли
        // в списке вразнобой, а «ПЛК110-60 v2» вообще в стороне от своих, и понять, что это один
        // производитель, было неоткуда. Иерархия при этом не меняется: модели остаются разными,
        // ровно как SMH4 и SMH5 внутри Segnetics (см. ControllerVendor).
        FillFilter(FilterControllerCombo, "Контроллер: любой",
            controllers.Where(c => c.Id is not null).Select(c => new FilterOption(
                ControllerLabel(c.Name), c.Id, Order: VendorOrder(c.Name) * 1000 + c.SortOrder)));
        // Типы пуска порядка в справочнике не имеют, но сам список ConfigService.LaunchTypes
        // перечислен осмысленно — его и сохраняем, вместо алфавита.
        FillFilter(FilterLaunchCombo, "Тип пуска: любой",
            ConfigService.LaunchTypes.Select((lt, i) => new FilterOption(lt, null, lt, i)));
        // Список постоянный, но заполняется здесь же, чтобы восстановление выбора и сброс работали
        // ровно так же, как у остальных четырёх, — отдельная ветка под один фильтр разъехалась бы.
        FillFilter(FilterOpcCombo, OpcFilterAll, new[]
        {
            new FilterOption("Только под шкаф", null, OpcFilterOnly, 0),
            new FilterOption("Без них", null, OpcFilterWithout, 1),
        });
        BuildSchemaExtensionChecks();
        ApplyModeToFilters();
    }

    /// <summary>Подтипы — только выбранного типа шкафа. Раньше список был общий на всю базу, и при
    /// выбранном «ПЖ» в нём предлагались подтипы НГР и всех остальных типов: выбрать такую пару значило
    /// гарантированно получить пустую выдачу (запись не может одновременно принадлежать типу ПЖ и
    /// подтипу из НГР). Тип не выбран — показываем все подтипы, как и раньше.
    ///
    /// Когда тип не выбран, имя подтипа перестаёт быть уникальным ключом — «2.0» есть и у ПЖ, и у НГР
    /// (см. HierarchyDefaultsData: у обоих типов подтип с таким именем и prefix=0, но РАЗНЫЕ Id). Раньше
    /// FillFilter схлопывал одноимённые варианты в один пункт списка по имени (см. её комментарий про
    /// GroupBy) — второй «2.0» пропадал из выпадающего списка целиком, а тот, что оставался, был
    /// привязан к произвольному (первому попавшемуся при чтении из БД) Id: выбор подтипа «2.0» в
    /// фильтре превращался в лотерею между ПЖ и НГР, невидимую для оператора. Подписываем каждый
    /// вариант его типом шкафа (SubtypeFilterLabel) — и подписи перестают совпадать, и оператор видит,
    /// какой именно «2.0» выбирает.</summary>
    private void ReloadSubtypeFilter()
    {
        var groupId = (FilterGroupCombo.SelectedItem as FilterOption)?.Id;
        List<EquipmentSubType> subtypes;
        IReadOnlyDictionary<int, string>? groupNames = null;
        // Когда тип не выбран, в списке перемешаны подтипы всех типов, и один sort_order подтипа их
        // уже не выстраивает: у «2.0» из ПЖ и у «2.0» из НГР он одинаковый. Ключ составной — сначала
        // порядок типа шкафа, потом порядок подтипа внутри него, то есть ровно то, как эти подтипы
        // перечислены в справочнике и разложены на диске.
        IReadOnlyDictionary<int, int>? groupOrder = null;
        if (groupId is null)
        {
            subtypes = _services.Db.GetAllEquipmentSubtypes();
            var groups = _services.Db.GetAllEquipmentGroups().Where(g => g.Id is not null).ToList();
            groupNames = groups.ToDictionary(g => g.Id!.Value, g => g.Name);
            groupOrder = groups.ToDictionary(g => g.Id!.Value, g => g.SortOrder);
        }
        else
        {
            subtypes = _services.Db.GetSubtypesForGroup(groupId.Value);
        }

        int OrderOf(EquipmentSubType s) => groupOrder is null
            ? s.SortOrder
            : (groupOrder.TryGetValue(s.GroupId, out var g) ? g : int.MaxValue / 2000) * 1000 + s.SortOrder;

        FillFilter(FilterSubtypeCombo, "Подтип: любой",
            subtypes.Where(s => s.Id is not null && s.Name != "—")
                .Select(s => new FilterOption(SubtypeFilterLabel(s, groupNames), s.Id, Order: OrderOf(s))));
    }

    /// <summary>Подпись подтипа для панели фильтров: пока список охватывает только один тип шкафа
    /// (groupNamesById не задан) — голое имя, как и раньше. Как только список объединяет несколько
    /// типов (Тип шкафа: «любой») — имя подтипа дополняется его типом в скобках («2.0 (ПЖ)»,
    /// «2.0 (НГР)»), тем же приёмом, что уже показывает тип у подтипа в «Параметрах ПЧ/УПП» (см.
    /// SubtypeMultiSelect.RebuildItemsCore) — только формат чуть компактнее (без отдельного "/").
    /// internal static — чистая функция от данных, без обращения к контролам, проверяется тестом
    /// напрямую (см. SearchFilterLogicTests).</summary>
    internal static string SubtypeFilterLabel(EquipmentSubType subtype, IReadOnlyDictionary<int, string>? groupNamesById) =>
        groupNamesById is not null && groupNamesById.TryGetValue(subtype.GroupId, out var groupName) && !string.IsNullOrEmpty(groupName)
            ? $"{subtype.Name} ({groupName})"
            : subtype.Name;

    // ── Фильтр по расширению (только «Схемы») ─────────────────────────────
    // Рядом со схемой в PDF на диске лежит её же исходник в DWG и десяток фотографий шкафа — без
    // этого фильтра половина выдачи по шкафу состоит не из того, что нужно прямо сейчас.

    private readonly List<(CheckBox Check, string[] Extensions)> _schemaExtChecks = new();

    /// <summary>Одна галочка на каждое расширение из настроенного списка (Настройки → Иерархия →
    /// «Расширения поиска схем», Database.GetAllowedExtensionsSchematic) — раньше был фиксированный
    /// SchemaExtensionOptions с семью захардкоженными группами (в т.ч. пары «JPG» на .jpg+.jpeg,
    /// «TIFF» на .tif+.tiff); список стал настраиваемым, и группировка синонимичных расширений под
    /// одной подписью ушла вместе с хардкодом — теперь у каждого настроенного расширения своя
    /// галочка, зато любое добавленное в Настройках (.xlsx, .doc и т.п.) появляется здесь само.</summary>
    private void BuildSchemaExtensionChecks()
    {
        if (_schemaExtChecks.Count > 0) return; // набор расширений строится один раз за сессию страницы
        foreach (var ext in _services.Db.GetAllowedExtensionsSchematic())
        {
            var extLower = "." + ext.Trim().ToLowerInvariant().TrimStart('.');
            var cb = new CheckBox { Content = ext.ToUpperInvariant(), Margin = new Thickness(0, 0, 14, 6) };
            cb.Checked += SchemaExtension_Changed;
            cb.Unchecked += SchemaExtension_Changed;
            _schemaExtChecks.Add((cb, new[] { extLower }));
            SchemaExtPanel.Children.Add(cb);
        }
    }

    /// <summary>Полный настроенный список — то, что обход второго диска вообще считает схемой (весь
    /// «универсум» файлов, из которого галочки выше выбирают показываемое подмножество). Читается из
    /// БД при каждом поиске (не кэшируется на странице), поэтому изменение списка в Настройках
    /// подхватывается следующим же «Найти» без перезапуска программы — в отличие от самих галочек
    /// фильтра (BuildSchemaExtensionChecks), которые строятся один раз за сессию страницы.</summary>
    private HashSet<string> ActiveSchemaScanExtensions() =>
        _services.Db.GetAllowedExtensionsSchematic()
            .Select(e => "." + e.Trim().ToLowerInvariant().TrimStart('.'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private void SchemaExtension_Changed(object sender, RoutedEventArgs e)
    {
        if (_fillingFilters) return;
        UpdateFiltersButton();
        if (CurrentMode == SearchMode.Schemas) PerformSearch();
    }

    /// <summary>Отмеченные расширения. Пустой набор — фильтр не задан, подходит любое расширение
    /// (см. SchematicService.HitMatchesExtension).</summary>
    private HashSet<string> ActiveSchemaExtensions() =>
        _schemaExtChecks.Where(c => c.Check.IsChecked == true)
            .SelectMany(c => c.Extensions)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private const string FirmwareFiltersHint =
        "С пустым запросом покажет всё, что подходит под фильтры. Поиск по тегу — прямо в строке поиска (с «Точным поиском» найдёт ровно нужный шкаф).";
    private const string SchemaFiltersHint =
        "Показывать только файлы выбранных форматов. Ничего не отмечено — показываются все.";
    // В параметрах и таблицах справочных фильтров нет, но «Точный поиск» работает и там — ради него
    // панель теперь открывается во всех режимах, и подсказка обязана объяснить, почему она почти пустая.
    private const string ParamsFiltersHint =
        "В этом режиме фильтров по справочникам нет — отбор идёт по запросу. «Точный поиск» работает и здесь.";

    /// <summary>У каждого режима поиска свой набор фильтров: у прошивок — справочники, у схем —
    /// расширение файла, у параметров фильтров нет вовсе (и кнопка «Фильтры» там не показывается, а
    /// не висит, ничего не делая — на это и была жалоба).</summary>
    private void ApplyModeToFilters()
    {
        if (FiltersToggle is null) return;
        var mode = CurrentMode;
        FirmwareFiltersPanel.Visibility = mode == SearchMode.Firmware ? Visibility.Visible : Visibility.Collapsed;
        SchemaFiltersPanel.Visibility = mode == SearchMode.Schemas ? Visibility.Visible : Visibility.Collapsed;
        // Схлопывать по шкафам нечего нигде, кроме прошивок: в остальных режимах галочку прячем, а
        // не оставляем висеть галочкой, которая ничего не делает.
        ShowRolledBackCheck.Visibility = ShowAllVersionsCheck.Visibility = mode == SearchMode.Firmware ? Visibility.Visible : Visibility.Collapsed;
        FiltersHint.Text = mode switch
        {
            SearchMode.Schemas => SchemaFiltersHint,
            SearchMode.Params or SearchMode.ParamTables => ParamsFiltersHint,
            _ => FirmwareFiltersHint,
        };
        UpdateFiltersButton();
    }

    /// <summary>Наполнение идёт под флагом _fillingFilters: смена ItemsSource/SelectedIndex поднимает
    /// SelectionChanged, и без флага перезаполнение подтипов после смены типа шкафа запускало бы
    /// поиск ещё раз (а по схемам — ещё один обход диска).</summary>
    /// <summary>Подпись контроллера в фильтре: производитель, затем модель. Имя самого
    /// контроллера при этом не трогается — оно совпадает с именем папки на диске, и менять его
    /// значило бы переносить файлы.</summary>
    private static string ControllerLabel(string name)
    {
        var vendor = ControllerVendor.Of(name);
        return vendor == ControllerVendor.Unknown ? name : vendor + " · " + ControllerVendor.ShortName(name);
    }

    private static int VendorOrder(string name)
    {
        var index = Array.IndexOf(ControllerVendor.Order, ControllerVendor.Of(name));
        return index < 0 ? ControllerVendor.Order.Length : index;
    }

    private void FillFilter(ComboBox combo, string anyLabel, IEnumerable<FilterOption> options)
    {
        var previous = combo.SelectedItem as FilterOption;
        var items = new List<FilterOption> { new(anyLabel) };
        items.AddRange(DedupeFilterOptions(options));

        var wasFilling = _fillingFilters;
        _fillingFilters = true;
        try
        {
            combo.ItemsSource = items;
            // Пока у варианта есть Id — восстанавливаем выбор ПО ID, не по подписи: подпись подтипа
            // умеет меняться между перезаполнениями (см. SubtypeFilterLabel — суффикс типа появляется/
            // пропадает вместе с тем, сужен ли список одним типом шкафа), а сам подтип остаётся тем же.
            // У вариантов без Id (LaunchType, сама заглушка "любой") сравниваем по подписи/тексту —
            // им сравнивать больше не по чему.
            var restored = previous is null ? -1
                : previous.Id is int prevId ? items.FindIndex(o => o.Id == prevId)
                : items.FindIndex(o => o.Label == previous.Label && o.Text == previous.Text);
            combo.SelectedIndex = restored < 0 ? 0 : restored;
        }
        finally { _fillingFilters = wasFilling; }
    }

    /// <summary>Убирает настоящие дубликаты варианта фильтра: тот же Id (для группы/подтипа/
    /// контроллера), а для вариантов без Id (тип пуска) — тот же текст. НЕ схлопывает разные записи с
    /// одинаковой ПОДПИСЬЮ — прежняя версия дедупила именно по Label (см. историю правки), и это было
    /// ошибкой: у справочника бывают одноимённые, но РАЗНЫЕ записи (подтип «2.0» и у ПЖ, и у НГР — два
    /// разных Id). Дедуп по подписи одну из них тихо прятал из списка целиком, а оставшаяся получала
    /// произвольный (первый попавшийся при чтении из БД) Id — фильтр «Подтип: 2.0» реально мог отфильтровать
    /// не тот тип шкафа, который выбирал оператор. internal static — чистая функция, проверяется тестом
    /// напрямую (см. SearchFilterLogicTests).</summary>
    internal static List<FilterOption> DedupeFilterOptions(IEnumerable<FilterOption> options) =>
        options.Where(o => !string.IsNullOrWhiteSpace(o.Label))
            .GroupBy(o => o.Id?.ToString() ?? o.Label, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => g.First())
            .OrderBy(o => o.Order ?? int.MaxValue)
            .ThenBy(o => o.Label, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    /// <summary>true, пока списки фильтров наполняются кодом — SelectionChanged, который при этом
    /// поднимает сам ComboBox, не должен ни перезапускать поиск, ни пересобирать соседний список.</summary>
    private bool _fillingFilters;

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingFilters) return;
        // Сменили тип шкафа — список подтипов обязан сузиться до подтипов этого типа.
        if (ReferenceEquals(sender, FilterGroupCombo)) ReloadSubtypeFilter();
        PerformSearch();
    }

    private void ResetFilters_Click(object sender, RoutedEventArgs e)
    {
        ResetFilterCombos();
        UpdateFiltersButton();
        PerformSearch();
    }

    private void ResetFilterCombos()
    {
        _fillingFilters = true;
        try
        {
            foreach (var combo in new[] { FilterGroupCombo, FilterSubtypeCombo, FilterControllerCombo, FilterLaunchCombo, FilterOpcCombo })
                if (combo.Items.Count > 0) combo.SelectedIndex = 0;
            foreach (var (check, _) in _schemaExtChecks) check.IsChecked = false;
            // «Точный поиск» теперь живёт в этой же панели, значит «Сбросить» обязан снимать и его:
            // кнопка, которая убирает не всё, что человек видит рядом с ней, хуже отсутствующей.
            ExactWordCheck.IsChecked = false;
            // А вот «Показывать все версии» тут НЕ трогаем: она запоминается на машине и включается
            // насовсем, под свою работу (модерация), а не на один запрос. Выключать её есть чем —
            // кнопкой на самой полосе-предупреждении, которая и так висит, пока режим включён.
        }
        finally { _fillingFilters = false; }
        ReloadSubtypeFilter();
    }

    /// <summary>Что выбрано в панели фильтров прямо сейчас. Свёрнутая панель фильтры НЕ отменяет —
    /// они продолжают действовать, поэтому на кнопке «Фильтры» и стоит точка, когда что-то выбрано.</summary>
    private FirmwareSearchFilters ActiveFilters()
    {
        if (FilterGroupCombo is null) return FirmwareSearchFilters.None; // до InitializeComponent
        return new FirmwareSearchFilters
        {
            ShowRolledBack = ShowRolledBackCheck.IsChecked == true,
            GroupId = (FilterGroupCombo.SelectedItem as FilterOption)?.Id,
            SubtypeId = (FilterSubtypeCombo.SelectedItem as FilterOption)?.Id,
            ControllerId = (FilterControllerCombo.SelectedItem as FilterOption)?.Id,
            LaunchType = (FilterLaunchCombo.SelectedItem as FilterOption)?.Text,
            Opc = (FilterOpcCombo.SelectedItem as FilterOption)?.Text switch
            {
                OpcFilterOnly => true,
                OpcFilterWithout => false,
                _ => null,
            },
        };
    }

    /// <summary>Кнопка показывает состояние фильтров ТОГО режима, который сейчас выбран.
    ///
    /// Раньше в «Параметрах» она пряталась: фильтров по справочникам там нет, а кнопка, открывающая
    /// пустую панель, — ровно то, на что жаловался оператор («фильтры в схемах же не работают»).
    /// Теперь в панели живут ещё и «Точный поиск» с «Показывать все версии», и точный поиск работает
    /// во всех режимах, — прятать кнопку стало нельзя, иначе в параметрах галочку было бы не достать.
    ///
    /// Точка «●» считается и по галочкам тоже: настройка, убранная под кнопку, обязана быть видна
    /// снаружи. Без этого «Показывать все версии» однажды уже осталась включённой незаметно, и выдача
    /// месяцами показывала заменённые версии — ради того случая и появилась полоса-предупреждение.</summary>
    private void UpdateFiltersButton()
    {
        if (FiltersToggle is null) return;
        var mode = CurrentMode;
        // Кнопка видна во всех режимах: с тех пор как «Точный поиск» живёт под ней
        // (PlaceSearchHowChecks), в «Параметрах» за ней уже не пусто.
        FiltersToggle.Visibility = Visibility.Visible;
        var how = ExactWordCheck.IsChecked == true
            || (mode == SearchMode.Firmware && (ShowAllVersionsCheck.IsChecked == true || ShowRolledBackCheck.IsChecked == true));
        var active = how || mode switch
        {
            SearchMode.Schemas => _schemaExtChecks.Any(c => c.Check.IsChecked == true),
            SearchMode.Params or SearchMode.ParamTables => false,
            _ => !ActiveFilters().IsEmpty,
        };
        FiltersToggle.Content = FiltersVisible ? "Фильтры ▴" : active ? "Фильтры ▾ ●" : "Фильтры ▾";
    }

    private void Search_Click(object sender, RoutedEventArgs e) => PerformSearch();

    /// <summary>Показанная выдача устарела — при следующем заходе на вкладку (или прямо сейчас, если
    /// вкладка активна) её нужно перезапустить. false — выдача на экране актуальна, обычный возврат на
    /// вкладку её не трогает. Изначально true: показывать ещё нечего, первый заход и так не ищет.</summary>
    private bool _resultsDirty = true;

    /// <summary>Пометить выдачу устаревшей. Вызывается ТОЛЬКО на реальных изменениях данных (см.
    /// MainWindowViewModel.RefreshSearchIfActive — применён общий конфиг/обновление прошивок — и
    /// IAppHost.InvalidateSearchResults — загрузка/откат прошивки). Локальные правки внутри самой
    /// страницы (EditTags, DownloadFirmware) перезапускают поиск напрямую и в пометке не нуждаются.</summary>
    public void MarkResultsDirty() => _resultsDirty = true;

    /// <summary>Re-runs the last query so results (rollback status, tags, etc.) don't go stale — the
    /// page instance is cached across navigation. Но перезапуск теперь только когда выдачу реально
    /// пометили устаревшей (MarkResultsDirty): обычный возврат на вкладку (глянул Настройки/Схемы и
    /// вернулся) НЕ гоняет поиск и диск заново — сохраняются карточки, прокрутка, не «улетает»
    /// повторный запрос (жалоба пользователя), и второй диск на 400 ГБ не обходится по новой.</summary>
    public void RefreshIfActive()
    {
        // Выдача бывает и без запроса — одними фильтрами.
        if (string.IsNullOrWhiteSpace(SearchInput.Text) && ActiveFilters().IsEmpty) return;
        if (!_resultsDirty) return;
        PerformSearch();
    }

    private void ResetSearch_Click(object sender, RoutedEventArgs e)
    {
        // Отложенный запуск по мере ввода отменяем до очистки поля — иначе он сработал бы уже после
        // сброса и нарисовал выдачу по только что стёртому запросу.
        _liveSearchTimer?.Stop();
        _lastLiveQuery = "";
        SearchInput.Text = "";
        // Фильтры сбрасываются вместе с запросом: иначе «сбросил поиск, а всё равно ничего не
        // находит» — забытый фильтр в свёрнутой панели не виден.
        ResetFilterCombos();
        UpdateFiltersButton();
        ClearResultsView();
        SearchInput.Focus();
    }

    /// <summary>Re-runs the current query in the new mode as soon as the user flips Прошивки/
    /// Параметры/Схемы or the exact-word checkbox — matches the immediate feedback of a live
    /// filter instead of requiring another click on «Найти».</summary>
    private void SearchMode_Changed(object sender, RoutedEventArgs e)
    {
        AnimateModeThumb();
        // Ушли в «Схемы» — отложенный запуск по мере ввода там не работает (обход второго диска, см.
        // SearchLiveQuery.AutoSearchApplies); заодно гасим уже заведённый таймер, чтобы он не запустил
        // обход диска через долю секунды после переключения.
        _liveSearchTimer?.Stop();
        // Набор фильтров у каждого режима свой — переставляем его до поиска, чтобы тот уже читал
        // фильтры нового режима.
        ApplyModeToFilters();
        if (!string.IsNullOrWhiteSpace(SearchInput.Text)) PerformSearch();
    }

    /// <summary>Галочка «показывать все версии» — состояние запоминается сразу, а выдача
    /// пересчитывается тем же путём, что и смена режима поиска: включённая галочка обязана показать
    /// результат немедленно, иначе неотличима от неработающей.</summary>
    private void ShowRolledBack_Click(object sender, RoutedEventArgs e)
    {
        _services.Cfg.SetSearchShowRolledBack(ShowRolledBackCheck.IsChecked == true);
        PerformSearch();
    }

    private void ShowAllVersions_Changed(object sender, RoutedEventArgs e)
    {
        // Обработчик срабатывает и во время InitializeComponent/восстановления состояния в
        // конструкторе, когда _services ещё не присвоен, — ранний выход вместо падения страницы.
        if (_services is null) return;
        _services.Cfg.SetSearchShowAllVersions(ShowAllVersionsCheck.IsChecked == true);
        RefreshAllVersionsBanner();
        if (!string.IsNullOrWhiteSpace(SearchInput.Text)) PerformSearch();
    }

    /// <summary>Полоса «показаны все версии» видна ровно пока режим включён.
    ///
    /// Галочка запоминается между запусками, и включённая однажды меняет выдачу навсегда — и молча.
    /// Именно так родилась жалоба «после загрузки ОПЦ вываливаются все версии, даже заменённые»:
    /// галочку включили раньше, при разборе совсем другого, и забыли. Загрузка ОПЦ просто была
    /// поводом посмотреть в выдачу внимательно.
    ///
    /// Режим, меняющий то, что человек видит, обязан сообщать о себе сам — иначе он неотличим от поломки.</summary>
    private void RefreshAllVersionsBanner() =>
        AllVersionsBanner.Visibility = ShowAllVersionsCheck.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void ShowOnlyCurrent_Click(object sender, RoutedEventArgs e) =>
        ShowAllVersionsCheck.IsChecked = false;

    /// <summary>Ширина одного сегмента переключателя Прошивки/Параметры/Таблицы/Схемы — обязана
    /// совпадать с Width у каждой RadioButton и у ModeThumb в SearchView.xaml.</summary>
    private const double ModeSegmentWidth = 150;

    /// <summary>Glides ModeThumb under whichever segment is now checked instead of each segment
    /// flipping its own background — a real sliding toggle, not three independently-styled pills.
    /// Guarded with null-conditionals: FwModeRadio's IsChecked="True" in XAML fires its Checked
    /// event the moment InitializeComponent parses that element, which is BEFORE ParamsModeRadio/
    /// SchemasModeRadio (declared later in the same XAML) get their x:Name fields connected —
    /// reading them unconditionally here crashed the app on every startup.</summary>
    private void AnimateModeThumb()
    {
        if (ModeThumbTransform is null) return;
        // Считаем по ВИДИМЫМ сегментам, а не по жёстким номерам: в бете пилюля «Параметры ПЧ/УПП»
        // спрятана (см. HideParamFilesMode), и подложка с номером «2» уехала бы на место, где
        // ничего нет.
        var segments = new[] { FwModeRadio, ParamsModeRadio, ParamTablesModeRadio, SchemasModeRadio }
            .Where(r => r is not null && r.Visibility == Visibility.Visible)
            .ToList();
        var index = segments.FindIndex(r => r.IsChecked == true);
        if (index < 0) index = 0;
        ModeThumbTransform.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(index * ModeSegmentWidth, TimeSpan.FromSeconds(0.15)));
    }

    private void PerformSearch()
    {
        var query = SearchInput.Text.Trim();
        // Что реально ушло в поиск — по этому значению поиск по мере ввода понимает, изменился ли
        // запрос с прошлого раза (см. SearchInput_TextChanged).
        _lastLiveQuery = query;
        UpdateFiltersButton();
        // Пустой запрос сам по себе ничего не ищет, но с заданными фильтрами — это осмысленное
        // «покажи всё такое» (все прошивки НГР на SMH5, все с типом пуска ПЧ и т.п.). Только для
        // прошивок: у параметров и схем фильтров нет.
        var filtersOnly = string.IsNullOrEmpty(query) && FwModeRadio.IsChecked == true && !ActiveFilters().IsEmpty;
        if (string.IsNullOrEmpty(query) && !filtersOnly &&
            !(_services.FirmwareTestIndex is not null && FwModeRadio.IsChecked == true)) return;

        // Новая выдача — карточки прошлой сейчас будут выброшены, значит незавершённая
        // автосинхронизация по ним больше не актуальна (см. AutoSyncMissingAsync).
        _searchGeneration++;
        // Сейчас перерисуем — то, что окажется на экране, актуально; дальнейшие возвраты на вкладку
        // не будут перезапускать поиск, пока данные снова не пометят устаревшими (MarkResultsDirty).
        _resultsDirty = false;
        StatusLabel.Text = "Поиск…";
        ResultsPanel.Children.Clear();
        ClearSchemaResults();
        EmptyLabel.Visibility = Visibility.Collapsed;

        if (SchemasModeRadio.IsChecked == true)
            PerformSchemasSearch(query);
        else if (ParamTablesModeRadio.IsChecked == true)
            PerformParamTablesSearch(query);
        else if (ParamsModeRadio.IsChecked == true)
            PerformParamsSearch(query);
        else
            PerformFirmwareSearch(query);
    }

    private const string NoResultsHint = "Ничего не найдено — попробуйте другой запрос или снимите «Точное совпадение слова»";
    private const string NoResultsFilteredHint = "Ничего не найдено — возможно, слишком узкие фильтры: «Фильтры» → «Сбросить фильтры»";

    /// <summary>Нормализованный запрос последней выдачи — под ним и записывается выбор версии
    /// (Database.RecordFwUsage). Пустой, если выдача получена без запроса, одними фильтрами:
    /// «по такому запросу обычно ставят вот эту» без запроса не имеет смысла.</summary>
    private string _lastUsageKey = "";

    /// <summary>Оператор выбрал эту версию из выдачи — открыл проект/файл, залил в контроллер или
    /// скачал. Это и есть тот факт, который потом поднимает её выше среди одинаково подходящих
    /// (см. Database.FwUsage.cs). Просмотр карт/инструкций/истории сюда не считается: это чтение
    /// сопутствующего, а не «взял эту прошивку».</summary>
    private void RecordUsage(HierarchyResult result)
    {
        if (string.IsNullOrEmpty(_lastUsageKey) || result.FwVersionId <= 0) return;
        if (!_services.Cfg.UsageConfirmEnabled()) return;
        if (!ConfirmThisWasTheOne(result)) return;

        try { _services.Db.RecordFwUsage(_lastUsageKey, result.FwVersionId); }
        catch { /* статистика — вспомогательная вещь, ронять из-за неё действие оператора нельзя */ }
    }

    /// <summary>Ответы на «та ли это прошивка» в пределах жизни страницы — повторное нажатие по той
    /// же версии того же запроса (открыл проект, потом ещё раз) не переспрашивает и не добавляет
    /// второй голос в обучение.</summary>
    private readonly Dictionary<(string Query, int Version), bool> _usageAnswers = new();

    /// <summary>Открыть карточку можно и промахнувшись — а засчитанный промах поднимает чужую версию
    /// в выдаче по этому запросу. Поэтому перед записью спрашиваем, та ли это прошивка, и учимся на
    /// ответах ровно как подсказка про раскладку (Database.RecordFwUsageConfirmFeedback): несколько
    /// одинаковых ответов подряд — и вопрос больше не задаётся, а выбор либо засчитывается молча,
    /// либо не засчитывается вовсе.</summary>
    private bool ConfirmThisWasTheOne(HierarchyResult result)
    {
        var decision = _services.Db.GetFwUsageConfirmDecision();
        if (decision == UsageConfirmDecision.Never) return false;
        if (decision == UsageConfirmDecision.Always) return true;

        var key = (_lastUsageKey, result.FwVersionId);
        if (_usageAnswers.TryGetValue(key, out var earlier)) return earlier;

        var name = string.IsNullOrEmpty(result.VersionRaw) ? result.Name : $"{result.Name} — {result.DisplayVersion}";
        var reply = AppMessageBox.Show(
            $"{name}\n\nЭто та прошивка, которую вы искали?\n\n" +
            "Ответ идёт в подсказку «по такому запросу обычно ставят эту версию» — она поднимает нужную " +
            "версию выше среди одинаково подходящих. Несколько одинаковых ответов подряд — и программа " +
            "перестанет спрашивать (Настройки → Общие).",
            "Та ли это прошивка?", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);

        var confirmed = reply == MessageBoxResult.Yes;
        _usageAnswers[key] = confirmed;
        try { _services.Db.RecordFwUsageConfirmFeedback(confirmed, _services.Cfg.UsageConfirmThreshold()); }
        catch { /* см. выше — обучение не важнее самого действия оператора */ }
        return confirmed;
    }

    private void AddSandboxWarnings()
    {
        if (Services.FirmwareSandboxGuard.Active)
        {
            ResultsPanel.Children.Add(new TextBlock { Text = "Тестовая копия: загрузка в ПЛК отключена, так как статус версии может измениться после создания снимка.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
            var report = Path.Combine(ConfigService.AppData, "sandbox-unverified.txt");
            if (File.Exists(report) && new FileInfo(report).Length > 0)
            {
                var button = new Button { Content = "Показать непроверенные версии локальной копии",
                    HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10), Padding = new Thickness(10, 4, 10, 4) };
                button.Click += (_, _) =>
                {
                    try
                    {
                        var viewer = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Text = File.ReadAllText(report) };
                        new Window { Title = "Непроверенные версии локальной копии", Width = 800, Height = 600,
                            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Window.GetWindow(this), Content = viewer }.ShowDialog();
                    }
                    catch (Exception ex) { AppMessageBox.Show(ex.Message, "Непроверенные версии", MessageBoxButton.OK, MessageBoxImage.Warning); }
                };
                ResultsPanel.Children.Add(button);
            }
        }
    }

    private IReadOnlyList<FirmwareSandboxUnverified> FindSandboxUnverified(string query, bool exact, bool hasFilters)
    {
        if (!Services.FirmwareSandboxGuard.Active) return Array.Empty<FirmwareSandboxUnverified>();
        try
        {
            var path = Path.Combine(ConfigService.AppData, "sandbox-unverified.json");
            var items = System.Text.Json.JsonSerializer.Deserialize<FirmwareSandboxUnverified[]>(File.ReadAllText(path))
                ?? Array.Empty<FirmwareSandboxUnverified>();
            return FirmwareSandboxUnverified.Search(items, query, exact, hasFilters);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            AppMessageBox.Show($"Не удалось прочитать список непроверенных версий: {ex.Message}",
                "Локальная тестовая копия", MessageBoxButton.OK, MessageBoxImage.Warning);
            return Array.Empty<FirmwareSandboxUnverified>();
        }
    }

    private static string TestVersion(string raw, bool isOpc, string folder, string filename)
    {
        if (!isOpc) return raw;
        var (request, serial) = FirmwareTestGrouping.OpcDetails(folder, filename);
        return FirmwareNaming.CopyableVersionName(raw, true, request, serial);
    }

    private void AddSandboxUnverifiedCards(IReadOnlyList<FirmwareSandboxUnverified> items)
    {
        if (items.Count == 0) return;
        ResultsPanel.Children.Add(new TextBlock { Text = $"Версии для обзора: {items.Count}. Загрузка и изменение отключены до проверки текущего состояния.",
            FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) });
        var groups = FirmwareTestGrouping.Create(items, x => x.Group, x => x.Subtype, x => x.Controller, x => x.IsOpc,
            x => FirmwareTestGrouping.OpcIdentity(x.Folder, x.Filename));
        foreach (var group in groups.Take(300))
        {
            var versions = new StackPanel();
            foreach (var item in group.Versions)
            {
            var panel = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var summary = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            summary.Children.Add(new TextBlock { Text = TestVersion(item.Version, item.IsOpc, item.Folder, item.Filename), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(item.Filename))
                summary.Children.Add(new TextBlock { Text = item.Filename, TextWrapping = TextWrapping.Wrap });
            summary.Children.Add(new TextBlock { Text = item.DisabledCurrent ? "Другая выключенная версия — текущая" : item.DisplayOnly ? "Текущая версия не определена" : "Статус не подтверждён", ToolTip = item.Reason,
                TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(summary);
            if (!item.DisplayOnly)
            {
            var open = new Button { Content = "Открыть папку", VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(10, 4, 10, 4), ToolTip = "Открыть папку этой версии в локальной копии" };
            open.Click += (_, _) =>
            {
                var root = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SOURCE") ?? "";
                var folder = FirmwareTestPath.ExistingPath(root, item.Folder);
                if (folder is null || !Directory.Exists(folder))
                {
                    AppMessageBox.Show("Локальная папка недоступна или содержит ссылку.", "Тестовая копия", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                try { Services.ShellOpen.Folder(folder, "Открыть папку"); }
                catch (Exception ex) { AppMessageBox.Show(ex.Message, "Тестовая копия", MessageBoxButton.OK, MessageBoxImage.Warning); }
            };
            var actions = new StackPanel();
            Grid.SetColumn(actions, 1);
            actions.Children.Add(open);
            var report = new Button { Content = "🐞 Сообщить о баге", HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 4, 0, 0), Padding = new Thickness(10, 4, 10, 4),
                ToolTip = "Откроется форма настоящего тикета; тестовая версия будет помечена как неподтверждённая." };
            report.Click += (_, _) =>
            {
                var name = string.Join(" / ", new[] { group.Equipment, group.Subtype, group.Controller }.Where(x => !string.IsNullOrWhiteSpace(x)));
                if (group.IsOpc) name += " · ОПЦ";
                try { SandboxTicketBridge.Launch(FwBugLabel.Build(name, TestVersion(item.Version, item.IsOpc, item.Folder, item.Filename), "")); }
                catch (Exception ex) { AppMessageBox.Show(ex.Message, "Настоящий тикет", MessageBoxButton.OK, MessageBoxImage.Warning); }
            };
            actions.Children.Add(report);
            panel.Children.Add(actions);
            }
            versions.Children.Add(panel);
            }
            var first = group.Versions[0];
            ResultsPanel.Children.Add(CreateTestGroupCard(group.Equipment, group.Subtype, group.Controller, group.IsOpc, group.Versions.Count, versions, first.Folder, first.Filename));
        }
        if (groups.Count > 300) ResultsPanel.Children.Add(new TextBlock { Text = "Показаны первые 300 групп. Уточните запрос.", TextWrapping = TextWrapping.Wrap });
    }

    private FirmwareCard CreateTestGroupCard(string equipment, string subtype, string controller, bool isOpc, int count, StackPanel versions, string folder, string filename)
    {
        var title = string.Join(" / ", new[] { equipment, subtype, controller }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var (request, serial) = isOpc ? FirmwareTestGrouping.OpcDetails(folder, filename) : ("", "");
        var card = new FirmwareCard(_services.Cfg);
        card.ConfigureTestPreview(new HierarchyResult { Name = title, EquipmentType = equipment,
            SubtypeName = subtype, Controller = controller, IsOpc = isOpc, RequestNum = request, CabinetSn = serial }, $"Версии ({count})", () =>
        {
            var scroll = new ScrollViewer { Content = versions, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var dialog = new Window { Title = $"Версии — {title}", Width = 760, Height = 560,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Window.GetWindow(this), Content = scroll };
            dialog.ShowDialog();
            scroll.Content = null;
        });
        ((Button)((Panel)card.FindName("ActionsPanel")).Children[0]).Tag = versions;
        return card;
    }

    private void PerformFirmwareSearch(string query)
    {
        AddSandboxWarnings();
        if (_services.FirmwareTestIndex is { } testIndex)
        {
            PerformTestFirmwareSearch(testIndex, query);
            return;
        }
        var exact = ExactWordCheck.IsChecked == true;
        var filters = ActiveFilters();
        // Просьба «покажи и спрятанное словом» действует на ОДИН поиск — тот, который она же и
        // запустила. Иначе человек, однажды нажавший подсказку, до конца дня искал бы с
        // выключенным правилом и не понимал, почему выдача шире обычной.
        var reveal = _revealOnDemandWords;
        _revealOnDemandWords = false;
        var results = SearchService.Search(_services.Db, query, exact,
            LayoutFallbackAllowed(query), out var usedFallback, out var convertedQuery, filters,
            _services.Cfg.FwUsageThreshold(), _services.Cfg.FwUsageMultiplier(), _services.Cfg.RootPath(),
            ShowAllVersionsCheck.IsChecked == true, reveal);

        // Разбор только что выполненного поиска: на каком шаге и почему строки выпали
        // (см. Core/Domain/SearchTrace.cs). Нужен обеим половинам видимости — честной подсказке в
        // выдаче и тихой записи в диагностику.
        var trace = _services.Db.LastSearchTrace;
        ReportSearchTrace(trace);
        var unverified = FindSandboxUnverified(query, exact, !filters.IsEmpty);
        var hiddenUnverified = Services.FirmwareSandboxGuard.Active && (exact || !filters.IsEmpty);
        if (hiddenUnverified) ShowUnverifiedFilterWarning();

        if (results.Count == 0)
        {
            if (unverified.Count > 0)
            {
                ResultsPanel.Children.Clear();
                AddSandboxWarnings();
                AddSandboxUnverifiedCards(unverified);
                _foundCount = FirmwareTestGrouping.Create(unverified, x => x.Group, x => x.Subtype, x => x.Controller, x => x.IsOpc).Count;
                _foundFiltered = !filters.IsEmpty;
                UpdateFoundLabel();
                return;
            }
            ShowNoResults(query, filters.IsEmpty ? NoResultsHint : NoResultsFilteredHint);
            AddSandboxWarnings();
            if (hiddenUnverified) ShowUnverifiedFilterWarning();
            // Пустая выдача — САМЫЙ нужный случай для подсказки: именно здесь человек и решает,
            // что прошивки на диске нет. Добавляется после ShowNoResults — та чистит панель.
            AddOnDemandHiddenHint(trace, reveal);
            AddManualCurrentHint(trace);
            return;
        }

        AddOnDemandHiddenHint(trace, reveal);
        AddManualCurrentHint(trace);
        AddSandboxUnverifiedCards(unverified);

        // Что именно искали — нужно, чтобы записать выбор оператора по этому запросу
        // (см. RecordUsage): выбор осмыслен только в паре с запросом, который его показал.
        _lastUsageKey = SearchService.UsageKey(query);

        // Обычный поиск находит «широко» — по любому ОДНОМУ совпавшему слову. Чтобы одно общее слово
        // («SMH») не тащило в выдачу чужие прошивки, у которых нет остальных слов запроса, показываем
        // сразу только карточки, совпавшие по МАКСИМУМУ введённых слов, а менее точные прячем под
        // «Показать ещё» (строятся по клику). В точном поиске и в пустом запросе с фильтрами число
        // совпавших слов у всех строк одинаково — там weak пуст, сворачивать нечего.
        var maxMatched = results.Max(r => r.MatchedTokens);
        var strong = results.Where(r => r.MatchedTokens >= maxMatched).ToList();
        var weak = results.Where(r => r.MatchedTokens < maxMatched).ToList();

        // «Найдено: N» показывает СНАЧАЛА только число точных (strong) совпадений — «сколько найдено
        // именно точных». Менее точные (weak) прибавятся к счётчику лишь когда оператор раскроет их
        // кнопкой «Показать ещё» (см. AddWeakMatchesFold): пока они спрятаны — они и не в счёте.
        _foundCount = strong.Count + FirmwareTestGrouping.Create(unverified, x => x.Group, x => x.Subtype, x => x.Controller, x => x.IsOpc).Count;
        _foundFiltered = !filters.IsEmpty;
        UpdateFoundLabel();
        _subtypesById = _services.Db.GetAllEquipmentSubtypes().Where(s => s.Id is not null).ToDictionary(s => s.Id!.Value);
        var canEditTags = Core.Services.AppSessions.IsAdmin(_services.Cfg.CurrentRole());
        var autoSync = _services.Cfg.SearchAutoSync();
        // Доступность Automation-компонента считаем один раз на выдачу. Саму кнопку не скрываем при
        // его отсутствии: по нажатию оператор получит точную причину, а не молчаливое исчезновение.
        var loaderConnected = FirmwareLoaderFactory.Create(_services.Cfg.LoaderExePath()).IsAvailable;
        // Прошивки, чьи правки (теги/описание) ещё лежат в накопителе и не уехали на диск — карточка
        // покажет «правки этой прошивки ещё не на диске» (см. FirmwareCardFlags.TagsPending). Читаем
        // один раз на всю выдачу; на не-администраторских машинах набор обычно пуст (правят только они).
        var pendingSubjects = _services.Db.GetPendingSubjectKeys();
        // Параметры отбираются так же, как в CardParamsDialog: и файлы, и отдельные таблицы.
        // Снимок читается один раз на выдачу, без запросов на каждую карточку.
        var subtypeParams = SubtypeParams.Load(_services.Db);
        var attachmentCounts = _services.Db.GetFwAttachmentCounts();
        // Режим подключения и подсказка о нём одинаковы для всех карточек — читаются из настроек
        // (а это тоже запросы в SQLite) один раз, а не по три на карточку.
        var connectionMode = _services.Cfg.LoaderConnectionMode();
        var connectionHint = ConnectionHintText();
        // У каких версий уже посчитан QR (таблица fw_qr_codes, см. FirmwareQrCodes). Один запрос
        // на всю выдачу — ровно по той же причине, что и наборы выше. Благодаря этому набору
        // кнопка наклейки остаётся на карточке и когда диск отвалился: код уже сохранён.
        var qrCovered = _services.Db.GetFwQrCoveredIds();
        // Исполнения шкафов — один запрос на всю выдачу, по той же причине, что и наборы выше.
        // В рабочей версии не читаем вовсе: карточка всё равно список не покажет (бета).
        var executionsBySubtype = AppIdentity.IsBeta
            ? _services.Db.GetSubtypeExecutionRows()
                .GroupBy(r => r.SubtypeId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(r => r.Name).ToList())
            : new Dictionary<int, IReadOnlyList<string>>();
        var pending = new List<(FirmwareCard Card, HierarchyResult Result, FirmwareCardFlags Flags)>();
        var generation = _searchGeneration;

        (FirmwareCard Card, HierarchyResult Result, FirmwareCardFlags Flags) BuildCard(HierarchyResult result)
        {
            // Только дешёвые признаки: локальный кэш (свой диск) и запрос в SQLite. Всё, что требует
            // обхода папки версии — она обычно на сетевом диске — считается потом, в фоне
            // (ScanDiskFlagsAsync): раньше это делалось прямо здесь, синхронно, на КАЖДЫЙ результат,
            // и «Найти» на десяти результатах вешало окно на секунды — ровно жалоба «нажимаю кнопку,
            // ничего не происходит, тыкаю несколько раз — тогда находит» (клики копились в очереди).
            var flags = new FirmwareCardFlags
            {
                HasLocal = HasLocal(result),
                HasAnyLocal = HasAnyLocal(result),
                HasParams = !subtypeParams.For(result.SubtypeId).Empty,
                // Доп. материалы — записи в БД, а не файлы «где-то рядом»: считаются заранее, одним
                // запросом на выдачу, и не ждут фонового обхода папки версии.
                ExtraFilesCount = attachmentCounts.GetValueOrDefault(result.FwVersionId),
                CanEditTags = canEditTags,
                // Право на замену файла на сервере — шире, чем на правку тегов: его имеет тот, кто
                // модерирует (наладчик и администратор), см. FirmwareFileReplace.CanReplace.
                // Роль известна сразу, обхода диска не требует.
                CanReplaceFirmware = FirmwareFileReplace.CanReplace(_services.Cfg.CurrentRole()),
                // ОПЦ-сборки автоматически НЕ тянем никогда, даже при включённой автосинхронизации
                // (просьба Павлова Н., 30.12.2026: «безумный поток загрузки в файндере»). Сборка под
                // шкаф делается по конкретной заявке, нужна она ровно одному человеку ровно один раз
                // — при установке, — и держать её копию на машине каждого, кто просто искал что-то
                // рядом, незачем. Их стало большинство каталога (на 30.12.2026 — 580 версий из 936),
                // поэтому почти любая выдача упиралась в потолок AutoSyncMaxPerSearch и качала
                // десяток чужих сборок вместо нужной прошивки.
                //
                // Это не отнимает ничего: по требованию файлы приносятся как и раньше — при попытке
                // открыть проект, залить в ПЛК или через «Ещё» → «Обновить локальную копию с диска»
                // (см. OfferDownload).
                AutoSync = autoSync && !result.IsOpc,
                OpcOnDemand = result.IsOpc,
                LoaderConnected = loaderConnected,
                TagsPending = pendingSubjects.Contains(result.FwVersionId.ToString()),
                HasStoredQr = qrCovered.Contains(result.FwVersionId),
                QrInstructionIconOnly = _services.Cfg.QrInstructionIconOnly(),
                PreferInteractiveInstructions = _services.Cfg.InteractiveInstructions(),
                DiskScanPending = true,
                // По контроллеру/подсказке файла — до обхода диска; после обхода уточняется тем, что
                // реально нашлось рядом (см. ScanDiskFlagsAsync).
                IsSegnetics = SegneticsProject.IsRelevant(result.Controller, result.ExecutableHint),
                // Заливается ли контроллер через Segnetics Loader (SMH) или грузится проектом .psl в
                // SMLogix (Pixel). По имени контроллера — обхода диска не требует, поэтому ставится
                // сразу и переносится в baseFlags при досмотре диска ниже.
                SupportsLoader = ControllerLoadMethod.SupportsLoader(result.Controller),
                ConnectionMode = connectionMode,
                ConnectionHint = connectionHint,
                // Справочник исполнений шкафа — из БД, обход диска про него ничего не знает.
                // Что из них СОБРАНО в этой версии, дорисует фоновый обход (ScanVersionFolder).
                Executions = executionsBySubtype.GetValueOrDefault(result.SubtypeId, Array.Empty<string>()),
            };

            var card = new FirmwareCard(_services.Cfg);
            card.Configure(result, flags);
            // Выбор версии засчитывается на действиях «взял эту прошивку» — открыл проект/файл,
            // залил в контроллер, скачал локально (см. RecordUsage).
            card.OpenFolderRequested += (s, _) => OpenFirmwareFolder(((FirmwareCard)s!).Result);
            card.OpenServerFolderRequested += (s, _) => OpenServerFolder(((FirmwareCard)s!).Result);
            card.OpenSourceFolderRequested += (s, _) => OpenSourceFolder(((FirmwareCard)s!).Result);
            card.OpenPlcRequested += (s, _) => { RecordUsage(((FirmwareCard)s!).Result); OpenPlc((FirmwareCard)s!); };
            card.OpenHmiRequested += (s, _) => { RecordUsage(((FirmwareCard)s!).Result); OpenHmi(((FirmwareCard)s!).Result); };
            card.OpenLfsRequested += (s, _) =>
            {
                RecordUsage(((FirmwareCard)s!).Result);
                OpenLoaderFile((FirmwareCard)s!, LoaderFiles.LfsExtension, "LFS");
            };
            card.OpenPslRequested += (s, _) =>
            {
                RecordUsage(((FirmwareCard)s!).Result);
                OpenLoaderFile((FirmwareCard)s!, LoaderFiles.PslExtension, "PSL");
            };
            card.LoaderRequested += (s, _) => { RecordUsage(((FirmwareCard)s!).Result); OpenLoader((FirmwareCard)s!); };
            card.PlcLinkCheckRequested += async (_, _) =>
            {
                card.ShowPlcLinkCheck("Проверяем связь…", running: true);
                var message = "Не удалось выполнить проверку связи.";
                try
                {
                    message = await PlcLinkDiagnostics.CheckAsync(_services.Cfg, _services.Operations);
                }
                catch (Exception ex)
                {
                    message = $"Не удалось выполнить проверку связи: {ex.Message}. Повторите проверку.";
                }
                finally
                {
                    // При перерисовке Configure создаёт новую кнопку, состояние хранится в карточке.
                    card.ShowPlcLinkCheck(message, running: false);
                }
            };
            card.ConnectionModeChangeRequested += (_, mode) => SaveConnectionMode(mode);
            card.DownloadRequested += (s, e) => { RecordUsage(((FirmwareCard)s!).Result); _ = DownloadFirmwareAsync(((FirmwareCard)s!).Result); };
            card.MapRequested += (s, _) => OpenMap(((FirmwareCard)s!).Result);
            card.ModbusMapRequested += (s, _) => OpenModbusMap(((FirmwareCard)s!).Result);
            card.ParamsRequested += (s, _) => OpenParams(((FirmwareCard)s!).Result);
            card.InstructionsRequested += (s, _) => OpenInstructions(((FirmwareCard)s!).Result);
            card.InstructionLabelRequested += (s, _) => ShowInstructionLabel(((FirmwareCard)s!).Result);
            card.PrintInstructionLabelRequested += (s, _) =>
            {
                var resultToPrint = ((FirmwareCard)s!).Result;
                Dispatcher.BeginInvoke(new Action(() => ShowInstructionLabel(resultToPrint, printDirect: true)),
                    System.Windows.Threading.DispatcherPriority.Background);
            };
            card.ExtraFilesRequested += (s, _) => OpenExtraFiles(((FirmwareCard)s!).Result);
            card.HistoryRequested += (s, _) => ShowHistory(((FirmwareCard)s!).Result);
            card.CurrentVersionRequested += (_, version) =>
            {
                SearchInput.Text = version;
                PerformSearch();
            };
            card.CopyNameRequested += (s, _) => CopyName(((FirmwareCard)s!).Result);
            card.TagsEditRequested += (s, _) => EditFwTags(((FirmwareCard)s!).Result);
            card.ModerationRequested += (s, _) => EditTags(((FirmwareCard)s!).Result);
            card.ExecutionBuildRequested += (s, _) => PlaceExecutionBuild((FirmwareCard)s!);
            card.ReplaceFirmwareRequested += (s, e) => { _ = ReplaceFirmwareFileAsync((FirmwareCard)s!); };
            card.FwBugRequested += (s, e) => { _ = ReportFwBugAsync(((FirmwareCard)s!).Result, false); };
            ResultsPanel.Children.Add(card);

            return (card, result, flags);
        }

        foreach (var result in strong)
        {
            var item = BuildCard(result);
            // Скрытую из выдачи версию нельзя автоматически скачивать при поиске по номеру.
            if (result.NumberMatch is not { ReferenceOnly: true }) pending.Add(item);
        }

        if (weak.Count > 0) AddWeakMatchesFold(weak, BuildCard, generation);

        if (!ConfirmLayoutFallback(query, usedFallback, convertedQuery))
        {
            ShowNoResults(query, NoResultsHint);
            return;
        }

        _ = ScanDiskFlagsAsync(pending, generation);
    }

    private void ShowUnverifiedFilterWarning() => ResultsPanel.Children.Add(new TextBlock
    {
        Text = "Неподтверждённые версии скрыты: для них точный поиск и фильтры пока недоступны. Снимите фильтры для просмотра.",
        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
    });

    private void PerformTestFirmwareSearch(FirmwareTestIndex index, string query)
    {
        var matches = index.Search(query);
        var groups = FirmwareTestGrouping.Create(matches, x => x.Group, x => x.Subtype, x => x.Controller, x => x.IsOpc,
            x => FirmwareTestGrouping.OpcIdentity(x.Folder, x.Filename));
        _foundCount = groups.Count;
        _foundFiltered = false;
        UpdateFoundLabel();
        ResultsPanel.Children.Add(new TextBlock
        {
            Text = $"{(index.IsPartial ? "НЕПОЛНЫЙ ПРОСМОТР: ссылки и затронутые версии пропущены; открытие файлов и папок отключено. " : "")}Тестовый просмотр: {index.Folder}. Статусы не определены; загрузка в ПЛК и правка базы отключены. " +
                   $"В индексе {index.Count}, замечаний к дереву: {index.UnrecognizedCount}.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
        });
        if (index.Issues.Count > 0)
        {
            ResultsPanel.Children.Add(new TextBlock { Text = "Внимание: нераспознанные папки и файлы не входят в поиск. Проверьте список, прежде чем оценивать полноту переноса.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 5) });
            var issuesButton = new Button { Content = $"Показать замечания ({index.Issues.Count})", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10), Padding = new Thickness(10, 4, 10, 4) };
            issuesButton.Click += (_, _) =>
            {
                var viewer = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Text = string.Join(Environment.NewLine + Environment.NewLine, index.Issues.Select(i => $"{i.Reason}: {i.Path}")) };
                var window = new Window { Title = "Замечания к тестовой папке", Width = 800, Height = 600,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Window.GetWindow(this), Content = viewer };
                window.ShowDialog();
            };
            ResultsPanel.Children.Add(issuesButton);
        }
        if (!ActiveFilters().IsEmpty || ExactWordCheck.IsChecked == true)
        {
            ResultsPanel.Children.Add(new TextBlock { Text = "Тестовый просмотр пока не поддерживает фильтры и точное совпадение. Снимите их и повторите поиск.", TextWrapping = TextWrapping.Wrap });
            StatusLabel.Text = "Тестовый поиск: снимите фильтры";
            return;
        }
        if (matches.Count == 0)
        {
            ResultsPanel.Children.Add(new TextBlock { Text = "В тестовом индексе ничего не найдено." });
            return;
        }
        foreach (var group in groups.Take(300))
        {
            var versions = new StackPanel();
            foreach (var row in group.Versions)
            {
            var panel = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var summary = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            summary.Children.Add(new TextBlock { Text = TestVersion(row.Version, row.IsOpc, row.Folder, row.Filename), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(row.Filename))
                summary.Children.Add(new TextBlock { Text = row.Filename, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(row.Description))
                summary.Children.Add(new TextBlock { Text = row.Description, TextWrapping = TextWrapping.Wrap, MaxHeight = 75 });
            panel.Children.Add(summary);
            var actions = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var open = new Button { Content = "Открыть папку", Padding = new Thickness(10, 4, 10, 4) };
            open.Click += (_, _) =>
            {
                var folder = index.ExistingFolder(row);
                if (folder is null)
                {
                    AppMessageBox.Show("Тестовая папка недоступна или содержит ссылку.", "Тестовая папка", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                try
                {
                    var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
                    start.ArgumentList.Add(folder);
                    Process.Start(start);
                }
                catch (Exception ex) { AppMessageBox.Show(ex.Message, "Тестовая папка", MessageBoxButton.OK, MessageBoxImage.Warning); }
            };
            open.IsEnabled = !index.IsPartial;
            actions.Children.Add(open);
            if (!string.IsNullOrWhiteSpace(row.Filename))
            {
                var openFile = new Button { Content = "Открыть локальную копию", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 4, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
                openFile.Click += async (_, _) =>
                {
                    openFile.IsEnabled = false;
                    var oldLabel = openFile.Content;
                    openFile.Content = "Копирование…";
                    try
                    {
                        var cacheRoot = Path.Combine(ConfigService.AppData, "test-firmware-cache");
                        var copy = await Task.Run(() => FirmwareTestCache.Create(index, row, cacheRoot));
                        Services.ShellOpen.File(copy.SelectedFile, "Тестовая папка");
                    }
                    catch (Exception ex) { AppMessageBox.Show(ex.Message, "Тестовая папка", MessageBoxButton.OK, MessageBoxImage.Warning); }
                    finally { openFile.Content = oldLabel; openFile.IsEnabled = true; }
                };
                openFile.IsEnabled = !index.IsPartial;
                actions.Children.Add(openFile);
            }
            Grid.SetColumn(actions, 1);
            panel.Children.Add(actions);
            versions.Children.Add(panel);
            }
            var first = group.Versions[0];
            ResultsPanel.Children.Add(CreateTestGroupCard(group.Equipment, group.Subtype, group.Controller, group.IsOpc, group.Versions.Count, versions, first.Folder, first.Filename));
        }
        if (groups.Count > 300)
            ResultsPanel.Children.Add(new TextBlock { Text = "Показаны первые 300 групп. Уточните запрос.", TextWrapping = TextWrapping.Wrap });
    }

    /// <summary>Кнопка «Показать ещё» под точными совпадениями обычного поиска: менее точные карточки
    /// (совпало меньше слов запроса) строятся и досматриваются на диске только по клику, чтобы широкий
    /// запрос не рисовал и не обходил десятки чужих прошивок зря. Поколение (<paramref name="generation"/>)
    /// сверяется на клике — если оператор успел искать заново, кнопка от старой выдачи ничего не делает.</summary>
    private void AddWeakMatchesFold(List<HierarchyResult> weak,
        Func<HierarchyResult, (FirmwareCard Card, HierarchyResult Result, FirmwareCardFlags Flags)> buildCard,
        int generation)
    {
        var button = new Button
        {
            Content = $"Показать ещё {weak.Count} — менее точные совпадения",
            Style = (Style)FindResource("SecondaryButton"),
            Margin = new Thickness(0, 8, 0, 8),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        button.Click += (_, _) =>
        {
            if (generation != _searchGeneration) return;
            ResultsPanel.Children.Remove(button);
            // Теперь менее точные совпадения на экране — они входят и в счёт «Найдено».
            _foundCount += weak.Count;
            UpdateFoundLabel();
            var revealed = weak.Select(buildCard).ToList();
            _ = ScanDiskFlagsAsync(revealed, generation);
        };
        ResultsPanel.Children.Add(button);
    }

    private int _foundCount;
    private bool _foundFiltered;

    /// <summary>Строка «Найдено: N». _foundCount — число ТОЧНЫХ совпадений (strong), растёт при
    /// раскрытии «Показать ещё» (менее точные weak). Версии, которых не нашли на диске, больше НЕ
    /// вычитаются: их не прячут, а показывают с пометкой (см. ScanDiskFlagsAsync), поэтому в счёте
    /// они по-прежнему есть — иначе «найдено 0» при видимых на экране карточках вводило в ступор.</summary>
    private void UpdateFoundLabel()
    {
        StatusLabel.Text = _foundFiltered ? $"Найдено: {_foundCount} (с фильтрами)" : $"Найдено: {_foundCount}";
    }

    // ── Что лежит рядом с версией на диске ────────────────────────────────
    // Обход папки версии (LFS/PSL/HMI/карта ВВ) — единственная по-настоящему медленная часть выдачи:
    // папка живёт на сетевом диске компании, который регулярно отвечает через раз. Поэтому карточки
    // рисуются сразу, а этот обход идёт следом в фоне и дорисовывает их по мере готовности.

    private readonly record struct DiskScan(bool HasLfs, bool HasPsl, bool HasPlcFile, bool HasHmi,
        bool HasIoMap, bool HasInstructions, bool HasInstructionDocx, bool HasInstructionPrintable,
        bool HasInstructionStub, bool HasInstructionHtml, bool HasModbus,
        string? PlcOpenExtension, string? HmiOpenExtension, bool NetworkAlive, bool DiskMissing,
        IReadOnlyList<string> BuiltExecutions,
        // «Кто и когда вручную заменил файл прошивки» — читается из CHANGELOG.md папки версии тем
        // же обходом, что и всё остальное: это ещё одно обращение к сетевой шаре, и делать его в
        // отрисовке нельзя.
        string ReplacementNote,
        // Та папка версии на диске, которую обход РЕАЛЬНО смотрел (см. ResolvedNetworkDir — она не
        // обязана совпадать с disk_path из базы). Отдаётся наружу, чтобы след «почему нет HMI» писал
        // про то же самое место, а не вычислял его заново: каждый такой расчёт — поход на шару.
        string NetDir);

    /// <summary>Фактические файлы проверяет FirmwareCardFiles теми же резолверами, которыми они
    /// открываются. Только папки САМОЙ версии (VersionFolders): признак «есть LFS» должен относиться
    /// к той версии, на карточке которой он написан. Обе копии проверяются до конца: один PSL
    /// локально не доказывает отсутствия LFS на сервере этой же версии.
    ///
    /// Реальная папка версии на сетевом диске (<c>net</c>) считается ЗДЕСЬ ОДИН РАЗ и передаётся во
    /// все проверки ниже. Раньше её вычисляла каждая из них сама — ResolvedNetworkDir звался по
    /// десятку раз на карточку, а он на каждый вызов ходит на шару (Directory.Exists, а при
    /// переименованной папке ещё и перебор соседей с рекурсивным перечислением файлов в каждом).
    /// На сетевом диске компании это и есть та самая «программа задумалась, когда что-то делает в
    /// фоне»: цена одного обращения там на порядки выше локальной.</summary>
    private static DiskScan ScanVersionFolder(HierarchyResult result, string root, bool netReachable, bool hasLocal,
        IReadOnlyList<string> executionCatalog)
    {
        var net = ResolvedNetworkDir(result);

        var files = FirmwareCardFiles.Scan(PlcSources(result, net), HmiSources(result, net));
        var networkAlive = VersionLayout.FirmwareFolders(net).Any(dir =>
        {
            try { return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any(); }
            catch (Exception) { return false; }
        });
        // Карта ВВ / инструкция / карта Modbus — есть, только если реально найден файл (путь версии,
        // указывающий на существующий файл, ЛИБО непустая общая папка документа), а не просто
        // заполненное поле в БД. Тот же резолвер потом открывает самый свежий файл (см. OpenMap и др.).
        var hasIoMap = ResolveDocFile(result, net, result.IoMapPath, "Карта ВВ") is not null;
        // Инструкция разбирается детальнее прочих документов: у неё различаются исходный docx (для правки)
        // и pdf (для печати), от чего зависят разные пункты меню карточки (см. FirmwareCard.AddInstructionItems).
        var instructionFolder = InstructionFolder(result, net);
        var instr = InstructionDocResolver.Resolve(result.InstructionsPath, instructionFolder,
            versionRaw: result.VersionRaw);
        var hasInstructions = instr.HasAny;
        var hasInstrDocx = instr.Docx is not null;
        var hasInstrPrintable = instr.CanPrint;
        // Заглушка «Инструкция в разработке» документом не считается, но путь у неё тот же, по
        // которому ляжет настоящий документ, — от этого зависит только кнопка «QR инструкции»
        // (см. FirmwareCardFlags.HasInstructionStub). Ищем, лишь когда документа нет: иначе это
        // лишний обход папки на сетевом диске у каждой карточки.
        var hasInstrStub = !hasInstructions && InstructionStub.ExistingIn(instructionFolder) is not null;
        // Интерактивная инструкция рядом с PDF — именно ОНА включает отдельный пункт меню. Без этого
        // признака карточка не отличала бы «переключатель включён, html есть» от «переключатель
        // включён, html нет», и во втором случае пункт «Открыть инструкцию» молча открывал бы PDF —
        // ровно та жалоба, с которой переключатель и вернулся: «галочку поставил, всё равно pdf».
        var hasInstrHtml = instr.Html is not null;
        var hasModbus = ResolveDocFile(result, net, result.ModbusMapPath, "Карта Modbus") is not null;
        // Наличие и расширения уже посчитаны Core теми же резолверами, которыми открываются файлы.

        // Проверка «прошивку удалили с диска» — тоже здесь, в фоне: она рекурсивно перечисляет папку
        // версии (и, если ту переименовали, соседей), а раньше делалась на потоке интерфейса сразу
        // после await, на каждую карточку. Условия и их порядок — ровно те же, что были там, включая
        // короткое замыкание: дорогой VersionPresentOnDisk не вызывается, пока не сошлись дешёвые.
        // «Удалили с диска» — ТОЛЬКО когда присутствие опровергнуто (Absent). Недоступную папку
        // (нет прав, отвалилась шара) за отсутствие не считаем: это ровно жалоба «не все актуальные
        // файлы находятся локально» — файлы есть, просто прочитать их не удалось, и прятать карточку
        // в этом случае нельзя. Пока недоступно — показываем как есть.
        var diskMissing = netReachable && !hasLocal && !networkAlive
            && FirmwareDiskPresence.VersionPresentOnDisk(result.FirmwareDir, result.VersionRaw)
                == FirmwareDiskPresence.VersionDiskState.Absent
            && PathCheckableHere(result, root);

        // Какие исполнения в этой версии реально собраны. Считается здесь, в фоне, и только когда у
        // шкафа исполнения вообще заведены: это перечисление подпапок «Прошивка\» на сетевом диске,
        // и делать его у каждой карточки «на всякий случай» значило бы вернуть ровно ту задумчивость,
        // ради ухода от которой весь этот обход и вынесен из отрисовки.
        var builtExecutions = executionCatalog.Count == 0
            ? Array.Empty<string>()
            : VersionFolders(result, net)
                .SelectMany(dir => VersionLayout.BuiltExecutions(dir, executionCatalog))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        // Запись о ручной замене живёт в папке версии НА СЕТЕВОМ ДИСКЕ: она про то, что видят
        // коллеги. В локальной копии она тоже окажется после следующей синхронизации, но источником
        // истины остаётся диск — поэтому спрашиваем сначала его.
        var replacements = FirmwareFileReplace.History(net);
        if (replacements.Count == 0)
            replacements = FirmwareFileReplace.History(
                Path.Combine(ConfigService.LocalFw, SanitizeName(result.Name), result.VersionRaw));
        var replacement = FirmwareFileReplace.LastReplacementNote(replacements);

        return new DiskScan(files.HasLfs, files.HasPsl, files.HasPlcFile, files.HasHmi, hasIoMap, hasInstructions, hasInstrDocx, hasInstrPrintable,
            hasInstrStub, hasInstrHtml, hasModbus, files.PlcOpenExtension, files.HmiOpenExtension, networkAlive, diskMissing, builtExecutions,
            replacement, net);
    }

    /// <summary>Папки, по которым PlcOpenResolver ищет файл проекта ПЛК — см. его комментарий про
    /// разницу между наборами. <paramref name="net"/> — уже вычисленная папка версии на сетевом диске
    /// (см. ResolvedNetworkDir): в фоновом обходе она считается один раз на карточку.</summary>
    private static PlcOpenSources PlcSources(HierarchyResult result, string net)
    {
        // Раскладку вычисляем один раз: проверка «есть ли Прошивка» тоже обращается к сетевому диску.
        var folders = VersionLayout.FirmwareFolders(VersionFolders(result, net));
        return new()
        {
            CandidateFolders = folders,
            VersionFolders = folders,
            FilteredFolders = folders,
            ExecutableHint = result.ExecutableHint,
            NetworkFolder = net,
            VersionRaw = result.VersionRaw,
        };
    }

    private static PlcOpenSources PlcSources(HierarchyResult result) => PlcSources(result, ResolvedNetworkDir(result));

    /// <summary>Источники файла панели для HmiOpenResolver — зеркально PlcSources.
    /// Ходит на диск (FindSiblingFolder) — вызывать из фонового обхода или по клику, не в отрисовке.</summary>
    private static HmiOpenSources HmiSources(HierarchyResult result, string net) => new()
    {
        HmiPath = result.HmiPath,
        SiblingHmiFolder = FindSiblingFolder(result, net, "HMI"),
        ExecutableHint = result.HmiExecutableHint,
        CandidateFolders = VersionLayout.FirmwareFolders(VersionFolders(result, net)),
        // HMI может лежать отдельно от «Прошивка», но искать его по всему кэшу подтипа нельзя:
        // так карточка одной версии открывала бы панель соседней версии.
        FilteredFolders = VersionFolders(result, net).ToList(),
    };

    private static HmiOpenSources HmiSources(HierarchyResult result) => HmiSources(result, ResolvedNetworkDir(result));

    /// <summary>Самый свежий актуальный файл документа (карта ВВ / инструкция / карта Modbus) —
    /// общая папка документа рядом с папкой контроллера, см. DocFileResolver.
    /// Ходит на диск — вызывать из фонового потока (ScanVersionFolder) или по клику, не в отрисовке.</summary>
    private static string? ResolveDocFile(HierarchyResult result, string net, string? storedPath, string sharedFolderName) =>
        DocFileResolver.Resolve(storedPath, FindSiblingFolder(result, net, sharedFolderName));

    /// <summary>Папка, из которой читается инструкция: общая папка «Инструкция» рядом с папкой
    /// контроллера на первом диске.</summary>
    private static string? InstructionFolder(HierarchyResult result, string net) =>
        FindSiblingFolder(result, net, "Инструкция");

    /// <summary>docx/pdf инструкции этой версии (см. InstructionDocResolver). Ходит на диск — из
    /// фонового обхода или по клику, не в отрисовке.</summary>
    private static InstructionDoc ResolveInstruction(HierarchyResult result,
        string? excludeSubfolder = InstructionStorage.PreviousFolderName) =>
        InstructionDocResolver.Resolve(result.InstructionsPath,
            InstructionFolder(result, ResolvedNetworkDir(result)), excludeSubfolder, result.VersionRaw);

    /// <summary>Дорисовывает карточки признаками с диска, потом запускает автосинхронизацию тех, у
    /// кого нет локальной копии. Последовательно и с проверкой поколения выдачи — по тем же причинам,
    /// что и AutoSyncMissingAsync.</summary>
    private async Task ScanDiskFlagsAsync(List<(FirmwareCard Card, HierarchyResult Result, FirmwareCardFlags Flags)> cards, int generation)
    {
        var pendingSync = new List<(FirmwareCard Card, HierarchyResult Result)>();

        // Сколько следов «почему нет HMI» эта выдача вправе написать. Каждый из них — ещё один
        // рекурсивный обход папки версии на сетевом диске, и широкий запрос («найдено 40») не должен
        // превращаться в сорок таких обходов подряд. Три — это «случай не потеряется»: он всё равно
        // повторится при следующем поиске, а отсечка по дню держит записи от размножения.
        var hmiTracesLeft = 3;

        // Сетевой диск доступен? Только тогда «папки версии на диске нет» означает «прошивку удалили»,
        // а не «сеть сейчас отвалилась». При недоступном диске ничего не прячем — иначе при обрыве сети
        // выдача схлопнулась бы в ноль (см. #12: «прошивка есть локально, а на диске её нет»).
        var root = _services.Cfg.RootPath();
        var netReachable = !string.IsNullOrEmpty(root) && Directory.Exists(root);

        foreach (var (card, result, baseFlags) in cards)
        {
            if (generation != _searchGeneration) return;

            var hasLocal = baseFlags.HasLocal;
            var scan = await Task.Run(() => ScanVersionFolder(result, root, netReachable, hasLocal, baseFlags.Executions));
            if (generation != _searchGeneration) return;

            // Версия, которой нет ни в локальном кэше, ни в папке на доступном сетевом диске — это
            // «мёртвая» ссылка (прошивку удалили с диска): открыть её нечем, и в выдаче ей не место.
            // Запись в БД не трогаем (удаление не должно уехать на другие машины как тумбстоун, см.
            // ConfigExchange) — просто убираем карточку из показанной выдачи; вернутся файлы — вернётся
            // и карточка при следующем поиске.
            //
            // НО «папку не нашли» ≠ «прошивку удалили»: если путь версии вообще не удалось разложить на
            // ЭТОТ диск (сохранён у коллеги как «Z:\Software\…», а у нас диск смонтирован как
            // «\\ant_srv\Software\…», и FirmwarePathLocalizer не смог заякориться на «ПО»/«Параметры»),
            // то result.FirmwareDir так и остался чужим — он НЕ под нашим корнем, и «Directory.Exists
            // вернул false» не значит, что прошивки нет, значит только «мы не туда посмотрели». Прятать
            // такую версию — ровно жалоба «прошивка есть, теги совпадают, а поиск её не находит».
            // Прячем, только когда искали в правильном месте: путь пуст или лежит под нашим корнем.
            //
            // И «папки по точному пути нет» ≠ «прошивку удалили»: папку версии могли ПЕРЕИМЕНОВАТЬ на
            // диске (откат дописал «_ОТКАТАНО», правку hw переписали номер в середине имени, перезалив
            // сменил дату), а disk_path в базе остался прежним. Файлы лежат в той же папке контроллера
            // под соседним именем той же сборки — FirmwareDiskPresence опознаёт её по номеру ИЛИ по
            // метке даты-времени сборки.
            //
            // РАНЬШЕ здесь карточку убирали с экрана и считали «скрыто отсутствующих на диске». Это
            // давало регулярную жалобу «выбрал фильтр — найдено 0, скрыто отсутствующих, хотя прошивка
            // на диске ЕСТЬ»: любой промах определения присутствия (переименовали hw без метки сборки,
            // нестандартное имя папки Pixel, иначе смонтированный диск) молча прятал живой результат, и
            // человек не понимал, куда делась прошивка. Теперь ничего не прячем — карточку показываем с
            // явной пометкой «на диске не найдена» (FirmwareCardFlags.DiskMissing) и не тянем её
            // автосинхронизацией (тянуть нечего). Спрятать реальную прошивку хуже, чем показать её с
            // предупреждением: если файлов правда нет — карточка честно об этом и скажет, а решение
            // открыть/поискать вручную остаётся за оператором.
            //
            // Сама проверка считается в фоновом обходе (ScanVersionFolder.DiskMissing) — она рекурсивно
            // перечисляет папку версии на сетевом диске, и делать это здесь, уже вернувшись на поток
            // интерфейса, значило подвешивать окно на каждой карточке.
            if (scan.DiskMissing)
            {
                var missingFlags = baseFlags with { DiskScanPending = false, DiskMissing = true };
                card.Configure(result, missingFlags);
                // Пере-показать статус явно: первая отрисовка показала «синхронизируем…», а Configure
                // второй раз статус не трогает (_syncStatusShown) — без этого «обновляем…» висело бы,
                // хотя на диске версии нет и синхронизировать нечего.
                card.RefreshSyncStatus(missingFlags);
                continue;
            }

            card.Configure(result, baseFlags with
            {
                HasLfs = scan.HasLfs,
                HasPsl = scan.HasPsl,
                HasPlcFile = scan.HasPlcFile,
                HasHmi = scan.HasHmi,
                HasIoMap = scan.HasIoMap,
                HasInstructions = scan.HasInstructions,
                HasInstructionDocx = scan.HasInstructionDocx,
                HasInstructionPrintable = scan.HasInstructionPrintable,
                HasInstructionStub = scan.HasInstructionStub,
                HasInstructionHtml = scan.HasInstructionHtml,
                HasModbus = scan.HasModbus,
                // HasStoredQr не трогаем: он из базы, обход диска про него ничего не знает, и
                // `baseFlags with { … }` сохраняет его сам — строка оставлена комментарием, чтобы
                // следующий, кто будет переписывать этот блок, не «дополнил» его обнулением.

                PlcOpenExtension = scan.PlcOpenExtension,
                HmiOpenExtension = scan.HmiOpenExtension,
                // Что из справочника исполнений в этой версии собрано — до конца обхода список пуст,
                // и карточка честно пишет «конфигурации нет»; обход договорит.
                BuiltExecutions = scan.BuiltExecutions,
                ReplacementNote = scan.ReplacementNote,
                DiskScanPending = false,
                IsSegnetics = SegneticsProject.IsRelevant(result.Controller, result.ExecutableHint, scan.HasLfs, scan.HasPsl),
            });

            // «Панели у этой версии нет» — ровно то решение, из-за которого пришла жалоба Киселёва
            // («не обнаружил файл HMI»), и единственное место, где оно принимается. Воспроизвести
            // случай нечем, поэтому оставляем след: какие папки смотрели, что в них лежало, в каком
            // режиме читалась версия и какое правило сработало (см. HmiLookupDiagnosticsReporter).
            //
            // Только отрицательный ответ и только у версии, которая на диске есть: у «на диске не
            // найдена» объяснять нечего — там нет вообще ничего, и это отдельная, уже видимая беда.
            // Отсечка «одна версия — одна запись в день с этой машины» живёт в самом докладчике.
            if (!scan.HasHmi && hmiTracesLeft-- > 0)
                await Services.HmiLookupDiagnosticsReporter.ReportMissingAsync(_services, result,
                    Path.Combine(ConfigService.LocalFw, SanitizeName(result.Name), result.VersionRaw),
                    scan.NetDir, () => FindSiblingFolder(result, scan.NetDir, "HMI"));

            if (baseFlags.AutoSync && !baseFlags.HasLocal) pendingSync.Add((card, result));
        }

        if (pendingSync.Count > 0) await AutoSyncMissingAsync(pendingSync, generation);
    }

    /// <summary>Смогли ли мы вообще проверить, есть ли эта версия на диске — то есть искали ли в
    /// правильном месте. True, когда сетевой путь версии пуст (проверять нечего — решение принимается
    /// по локальному кэшу) или лежит под корнем ЭТОГО диска (значит FirmwarePathLocalizer разложил
    /// путь на нашу машину, и «папки нет» действительно означает «прошивку удалили»). False, когда
    /// путь остался чужим (не под нашим корнем) — его не удалось разложить на этот диск, и отсутствие
    /// папки ничего не доказывает: прятать версию по такому «нет» нельзя, иначе прошивка коллеги с
    /// иначе смонтированным диском молча пропадает из выдачи, хотя реально существует.</summary>
    private static bool PathCheckableHere(HierarchyResult result, string root)
    {
        var dir = result.FirmwareDir ?? "";
        if (dir.Length == 0) return true;
        if (string.IsNullOrEmpty(root)) return false;
        return dir.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    // ── Автосинхронизация локальных копий ─────────────────────────────────
    // Раньше на каждой карточке без локальной копии была кнопка «Синхронизировать»/«Обновить», и
    // наладчик жал её вручную по одной. Теперь найденное подтягивается само, а кнопка осталась
    // только в меню «Ещё» — как запасной вариант (автосинхронизация выключена / упала с ошибкой).

    /// <summary>Сколько версий тянуть автоматически за одну выдачу. Потолок нужен: широкий запрос
    /// может найти десятки версий, и качать их все с сетевого диска — не то, чего оператор просил,
    /// нажав «Найти». Что не влезло — видно в статусе, молча не отбрасывается.</summary>
    private const int AutoSyncMaxPerSearch = 10;

    /// <summary>Номер текущей выдачи. Автосинхронизация асинхронная и может пережить сам поиск
    /// (переключили режим, ввели другой запрос, фоновый тик синхронизации перерисовал результаты) —
    /// карточки к этому моменту уже другие, поэтому устаревший прогон просто прекращается.</summary>
    private int _searchGeneration;

    private async Task AutoSyncMissingAsync(List<(FirmwareCard Card, HierarchyResult Result)> pending, int generation)
    {
        var skipped = pending.Count - AutoSyncMaxPerSearch;
        if (skipped > 0)
        {
            foreach (var (card, _) in pending.Skip(AutoSyncMaxPerSearch))
                card.SetSyncStatus("Локальной копии нет. Автосинхронизация за раз тянет не больше " +
                    $"{AutoSyncMaxPerSearch} версий — «Ещё» → «Обновить локальную копию с диска».", "WarningBrush");
            StatusLabel.Text += $"  ·  автосинхронизация: {AutoSyncMaxPerSearch} из {pending.Count}, остальные — вручную";
            pending = pending.Take(AutoSyncMaxPerSearch).ToList();
        }

        // Последовательно, а не параллельно: сетевой диск компании и так регулярно отваливается
        // (см. NetworkPathHelper), десяток одновременных копирований делу не поможет.
        //
        // Ход виден дважды: подробно на самой карточке и общей строкой внизу окна — карточка может
        // быть уже прокручена за экран, а «программа не отвечает» пользователь замечает как раз
        // тогда, когда не на что посмотреть.
        using var busy = _host.BeginBusy("Синхронизация локальных копий…");
        for (int i = 0; i < pending.Count; i++)
        {
            var (card, result) = pending[i];
            if (generation != _searchGeneration) return;

            busy.Text = $"Синхронизация: {result.Name} {result.DisplayVersion}".Trim();
            busy.Report(i, pending.Count);

            if (string.IsNullOrEmpty(result.FirmwareDir))
            {
                card.SetSyncStatus("Папка версии на диске не указана", "WarningBrush");
                continue;
            }

            card.SetSyncStatus("Синхронизация с диском…");
            try
            {
                // Проверка существования — тоже поход на сетевой диск, поэтому вместе с копированием
                // уходит в фоновый поток: на отвалившейся шаре она сама по себе висит секундами.
                // Ищем РЕАЛЬНУЮ папку сборки (точную или однозначно переименованную ту же версию), а не
                // слепо точный disk_path — иначе синхра падала «папки нет» на живой прошивке, и
                // «локальная копия устарела, обновляем» висела вечно (см. FirmwareDiskPresence).
                var dst = await Task.Run(() =>
                    FirmwareDiskPresence.ResolveVersionDir(result.FirmwareDir, result.VersionRaw, requireExactVersion: true) is not null
                        ? FirmwareSync.CopyToLocal(result) : null);
                if (generation != _searchGeneration) return;
                card.SetSyncStatus(dst is null
                    ? $"Папка версии не найдена на диске: {result.FirmwareDir}"
                    : $"✓ Локальная копия обновлена: {dst}", dst is null ? "WarningBrush" : "SuccessBrush");
            }
            catch (Exception ex)
            {
                if (generation != _searchGeneration) return;
                card.SetSyncStatus($"Не удалось синхронизировать: {ex.Message}. " +
                    "Повторить — «Ещё» → «Обновить локальную копию с диска».", "ErrorBrush");
            }
        }
    }

    private void PerformParamsSearch(string query)
    {
        var exact = ExactWordCheck.IsChecked == true;
        var files = SearchService.SearchWithLayoutFallback(query, exact, (q, ex) =>
        {
            var tokens = SearchService.Normalize(q).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return _services.Db.SearchParamFilesByTokens(tokens, ex);
        }, LayoutFallbackAllowed(query), out var usedFallback, out var convertedQuery);
        if (files.Count == 0)
        {
            ShowNoResults(query, NoResultsHint);
            return;
        }

        StatusLabel.Text = $"Найдено: {files.Count}";
        var canEditTags = Core.Services.AppSessions.IsAdmin(_services.Cfg.CurrentRole());
        foreach (var file in files)
            ResultsPanel.Children.Add(MakeParamFileCard(file, canEditTags));

        if (!ConfirmLayoutFallback(query, usedFallback, convertedQuery))
            ShowNoResults(query, NoResultsHint);
    }

    private Border MakeParamFileCard(ParamFile file, bool canEditTags)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = $"{file.Filename} [{file.Manufacturer}]",
            Style = (Style)FindResource("SubtitleText"),
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = string.Join(" / ", new[] { file.GroupName, file.SubtypeName }.Where(s => !string.IsNullOrEmpty(s))),
            Style = (Style)FindResource("MutedText"),
            Margin = new Thickness(0, 2, 0, 0),
        });
        if (!string.IsNullOrEmpty(file.Description))
            panel.Children.Add(new TextBlock { Text = file.Description, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });

        var tags = TagString.Parse(file.Tags);
        if (tags.Count > 0)
        {
            var tagsView = new TagBubbleEditor { Margin = new Thickness(0, 4, 0, 0) };
            tagsView.Configure(tags, null, readOnly: true);
            panel.Children.Add(tagsView);
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var openBtn = new Button { Content = "Открыть", Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 8, 0) };
        openBtn.Click += (_, _) => OpenParamFile(file);
        var openFolderBtn = new Button { Content = "Открыть папку с файлом", Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 8, 0) };
        openFolderBtn.Click += (_, _) => OpenParamFileFolder(file);
        actions.Children.Add(openBtn);
        actions.Children.Add(openFolderBtn);
        if (canEditTags)
        {
            var tagsBtn = new Button { Content = "Теги", Style = (Style)FindResource("SecondaryButton") };
            tagsBtn.Click += (_, _) => EditParamTags(file);
            actions.Children.Add(tagsBtn);
        }
        panel.Children.Add(actions);

        return new Border { Style = (Style)FindResource("CardBorder"), Margin = new Thickness(0, 0, 0, 10), Child = panel };
    }

    // ── Поиск по документам-таблицам параметров ──────────────────────────────
    //
    // Отдельный режим от файлов параметров, потому что это разные вещи: файл — проприетарная
    // выгрузка конфигуратора вендора, документ — задание на настройку, которое читают глазами.
    // Наладчик на объекте ищет второе и ищет его по КОДУ настройки («P0-10») или по названию
    // параметра — до этого таблицы не находились поиском вовсе.

    private void PerformParamTablesSearch(string query)
    {
        if (Services.FirmwareSandboxGuard.Active &&
            !Directory.Exists(Path.Combine(_services.Cfg.RootPath(), "Параметры")))
        {
            ShowNoResults(query, "В локальной тестовой копии отсутствует папка new/Параметры. Рабочие таблицы скрыты; добавьте копию папки Параметры рядом с ПО и подготовьте профиль заново.");
            return;
        }
        var exact = ExactWordCheck.IsChecked == true;
        var hits = SearchService.SearchWithLayoutFallback(query, exact, (q, ex) =>
        {
            var tokens = SearchService.Normalize(q).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return _services.Db.SearchParamTablesByTokens(tokens, ex);
        }, LayoutFallbackAllowed(query), out var usedFallback, out var convertedQuery);

        if (hits.Count == 0)
        {
            ShowNoResults(query, NoResultsHint);
            return;
        }

        StatusLabel.Text = $"Найдено: {hits.Count}";
        foreach (var hit in hits.Take(SearchResultCap.MaxCards))
            ResultsPanel.Children.Add(MakeParamTableCard(hit));
        if (hits.Count > SearchResultCap.MaxCards)
            StatusLabel.Text = SearchResultCap.Describe(hits.Count, SearchResultCap.MaxCards);

        if (!ConfirmLayoutFallback(query, usedFallback, convertedQuery))
            ShowNoResults(query, NoResultsHint);
    }

    /// <summary>Карточка найденного документа. Главное в ней — СТРОКИ, из-за которых он нашёлся:
    /// ответ «нашёлся документ „Задание Modbus“» без строки заставляет открывать его и искать
    /// глазами заново, то есть отменяет весь смысл поиска.</summary>
    private Border MakeParamTableCard(Database.ParamTableHit hit)
    {
        var table = hit.Table;
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = table.Manufacturer.Length > 0 ? $"{table.Name} [{table.Manufacturer}]" : table.Name,
            Style = (Style)FindResource("SubtitleText"),
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            // Тип и подтип шкафа — то, чего в документе не хватало и в самом окне («в таблице
            // теряется привязка к типам подтипам»). В выдаче он тем более обязателен: одинаковых по
            // названию «Заданий Modbus» на разные шкафы бывает несколько.
            Text = string.Join(" · ", new[]
            {
                hit.Subtypes.Length > 0 ? hit.Subtypes : "подтип не задан",
                "файл: " + table.Filename,
            }),
            Style = (Style)FindResource("MutedText"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        });

        var tags = TagString.Parse(table.Tags);
        if (tags.Count > 0)
        {
            var tagsView = new TagBubbleEditor { Margin = new Thickness(0, 4, 0, 0) };
            tagsView.Configure(tags, null, readOnly: true);
            panel.Children.Add(tagsView);
        }

        // Показываем несколько совпавших строк, а не все: у общего слова их бывают десятки, и
        // карточка выросла бы в целую таблицу.
        const int shownRows = 3;
        foreach (var row in hit.Rows.Take(shownRows))
            panel.Children.Add(new TextBlock
            {
                Text = string.Join("  ", new[]
                {
                    row.Code.Length > 0 ? row.Code : "•",
                    row.Title,
                    row.ValueDisplay.Length > 0 ? "= " + row.ValueDisplay : "",
                }.Where(s => s.Length > 0)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
            });
        if (hit.Rows.Count > shownRows)
            panel.Children.Add(new TextBlock
            {
                Text = $"…и ещё строк: {hit.Rows.Count - shownRows}",
                Style = (Style)FindResource("MutedText"),
                Margin = new Thickness(0, 4, 0, 0),
            });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var openBtn = new Button { Content = "Открыть таблицу", Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 8, 0) };
        // Подматываем к строке, из-за которой документ нашёлся: иначе человек, искавший «P0-10»,
        // получает полсотни строк и ищет нужную глазами заново.
        openBtn.Click += (_, _) => OpenParamTable(hit);
        actions.Children.Add(openBtn);

        // «Открыть папку с файлом» — ТОЛЬКО у документа, который и правда привязан к файлу.
        //
        // Параметры от файлов отвязаны («только таблицы, файлы создаются временно для переноса в
        // папку», см. ParamTableExport): у новых таблиц disk_path/filename пусты, папки у них нет
        // в принципе, и кнопка там — обещание, которое выполнить нечем. Файл по требованию
        // собирает «Выгрузить в папку…» на странице параметров.
        //
        // У накопленных таблиц, ещё привязанных к файлу, кнопка остаётся: папка у них настоящая.
        // Проверка обоих полей обязательна — у СВОБОДНОЙ таблицы (её мог отвязать от файла сам
        // оператор, Database.DetachParamTableFromFile) нажатие вело только к окну
        // «папка недоступна: » с пустым путём.
        if (table.DiskPath.Length > 0 && table.Filename.Length > 0)
        {
            var openFolderBtn = new Button { Content = "Открыть папку с файлом", Style = (Style)FindResource("SecondaryButton") };
            openFolderBtn.ToolTip = "Открыть папку файла параметров — с выделенным файлом";
            openFolderBtn.Click += (_, _) => OpenParamTableFolder(table);
            actions.Children.Add(openFolderBtn);
        }
        panel.Children.Add(actions);

        return new Border { Style = (Style)FindResource("CardBorder"), Margin = new Thickness(0, 0, 0, 10), Child = panel };
    }

    private void OpenParamTable(Database.ParamTableHit hit)
    {
        var window = new ParamTableWindow(_services, _host, hit.Table.DiskPath, hit.Table.Filename,
            hit.Table.Filename, hit.Table.Id, hit.Rows.FirstOrDefault()?.Code)
        {
            Owner = Window.GetWindow(this),
        };
        window.ShowDialog();
        // Документ могли поправить прямо из окна — выдача о нём уже устарела.
        MarkResultsDirty();
    }

    /// <summary>Папка ИМЕННО ЭТОГО документа — с выделенным в ней файлом параметров.
    ///
    /// Жалоба была «везде одна и та же открывается», и это не замыкание: файлы параметров лежат
    /// ПО ПАПКЕ НА ПОДТИП (HierarchyService: Параметры\&lt;группа&gt;\&lt;подтип&gt;), а документов на один
    /// файл бывает несколько. Прежний код открывал голый table.DiskPath, то есть у всех документов
    /// одного подтипа — буквально одну и ту же папку с десятком .par внутри, и который из них «тот
    /// самый», человек определить не мог. Выделяем файл через /select (как у схем и доп. материалов).
    ///
    /// Путь перед этим приводится к СВОЕЙ машине: в базе он лежит с корнем той машины, что заводила
    /// документ (у коллеги Z:\, у нас \\ant_srv\) — без FirmwarePathLocalizer чужой путь просто не
    /// существует, и кнопка отвечала бы «папка недоступна» на живой папке.</summary>
    private void OpenParamTableFolder(ParamTable table)
    {
        var folder = FirmwarePathLocalizer.Localize(table.DiskPath, _services.Cfg.RootPath());
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            AppMessageBox.Show("Папка файла параметров недоступна: " + folder, "Таблица параметров",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var file = table.Filename.Length > 0 ? Path.Combine(folder, table.Filename) : folder;
        PrintableDocActions.Reveal(File.Exists(file) ? file : folder);
    }

    /// <summary>Обход второго диска, идущий прямо сейчас — null, когда ничего не идёт. Обход всегда
    /// РОВНО ОДИН: он не привязан к запросу (просто читает диск), поэтому повторное «Найти» его не
    /// дублирует, а только переставляет фильтр выдачи (см. PerformSchemasSearchAsync). Именно на
    /// дубликатах и росла очередь фоновых операций у оператора: каждое нажатие вешало свой обход и
    /// свой индикатор занятости, пять нажатий — пять обходов одной и той же сетевой шары.</summary>
    private SchemasScan? _schemasScan;

    /// <summary>Больше этого числа карточек за один поиск по схемам не рисуем: обход диска сыплет
    /// совпадения по ходу дела, и на слишком общем запросе («а») их набралось бы столько, что окно
    /// встало бы на отрисовке — ровно та беда, от которой этот поиск и уводили в фон. Счётчик
    /// найденного при этом продолжает считать всё (см. SchemasScan.Matched), оператор видит, что
    /// показано не всё. Тот же потолок действует и на выдачу из прогретого кэша — см.
    /// SearchResultCap.</summary>
    private const int MaxSchemaCardsShown = SearchResultCap.MaxCards;

    /// <summary>Состояние одного обхода второго диска: что уже найдено на диске (Found — все файлы
    /// схем, независимо от запроса) и по какому запросу это сейчас фильтруется. Found пополняется на
    /// фоновом потоке обхода, а перечитывается на потоке интерфейса при смене запроса — отсюда Sync.
    /// Tokens/ExactWord/Generation, наоборот, пишет только поток интерфейса, а читает фоновый: под тем
    /// же замком, чтобы обход не отфильтровал пачку по половине нового запроса.</summary>
    private sealed class SchemasScan
    {
        public required string DiskPath { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public object Sync { get; } = new();

        /// <summary>Весь настроенный список расширений схем (Настройки → Иерархия), с которым этот
        /// обход был начат — в отличие от Extensions ниже (какие из уже НАЙДЕННЫХ файлов сейчас
        /// показывать) не меняется при RetargetSchemasScan: список того, что вообще считается схемой,
        /// не зависит от текста запроса.</summary>
        public HashSet<string>? ScanExtensions { get; init; }

        /// <summary>Все файлы схем, которые обход уже нашёл — по ним выдача перерисовывается
        /// мгновенно, когда оператор меняет запрос, не дожидаясь конца обхода.</summary>
        public List<SchematicHit> Found { get; } = new();

        /// <summary>Совпадения, найденные обходом, но ещё не доехавшие до экрана. Обход отдаёт файлы
        /// пачками по несколько тысяч в секунду, и отдельная отправка КАЖДОГО совпадения на поток
        /// интерфейса (Dispatcher.BeginInvoke) заваливала очередь этого потока настолько, что окно
        /// переставало отвечать — то есть потоковая выдача добивалась ровно обратного тому, ради
        /// чего делалась. Теперь совпадения копятся здесь, а на поток интерфейса уходит ОДНА заявка
        /// на отрисовку всего накопленного (см. FlushQueued/FlushSchemaCards).
        ///
        /// Всё, что здесь лежит, всегда подходит под ТЕКУЩИЙ запрос: совпадение проверяется под тем
        /// же замком, что и смена запроса, а сама смена (RetargetSchemasScan) очередь очищает.</summary>
        public List<SchematicHit> Pending { get; } = new();

        /// <summary>Заявка на отрисовку уже стоит в очереди потока интерфейса — вторую ставить не
        /// нужно, она заберёт и то, что добавится до её выполнения.</summary>
        public bool FlushQueued { get; set; }

        public string[] Tokens { get; set; } = Array.Empty<string>();
        public bool ExactWord { get; set; }
        public string Query { get; set; } = "";

        /// <summary>Фильтр по расширению файла (пустой — любое). Как и Tokens, читается фоновым
        /// обходом под замком: обход не должен отфильтровать пачку по половине нового фильтра.</summary>
        public HashSet<string> Extensions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Поколение поиска, для которого сейчас рисуется выдача — см. _searchGeneration.</summary>
        public int Generation { get; set; }
    }

    // ── Выдача по схемам: что совпало, что нарисовано, «Показать ещё» ──────
    // Совпадений на широком запросе десятки тысяч, а карточки лежат в невиртуализованном StackPanel,
    // поэтому рисуется пачка в MaxSchemaCardsShown штук. Раньше на этом всё и заканчивалось: «показаны
    // первые 300», а как посмотреть остальные — никак. Теперь весь список совпадений остаётся в
    // памяти, и кнопка внизу дорисовывает следующую пачку.

    private readonly List<SchematicHit> _schemaMatched = new();
    private int _schemaShown;
    private Button? _schemaMoreButton;

    private void ClearSchemaResults()
    {
        _schemaMatched.Clear();
        _schemaShown = 0;
        _schemaMoreButton = null;
    }

    /// <summary>Кнопка «Показать ещё» всегда последняя в списке и всегда отражает актуальный остаток:
    /// во время обхода диска совпадения продолжают прибывать, и остаток растёт прямо под ней.</summary>
    private void SyncSchemaMoreButton()
    {
        if (_schemaMoreButton is not null)
        {
            ResultsPanel.Children.Remove(_schemaMoreButton);
            _schemaMoreButton = null;
        }
        var rest = _schemaMatched.Count - _schemaShown;
        if (rest <= 0) return;

        var next = Math.Min(rest, MaxSchemaCardsShown);
        _schemaMoreButton = new Button
        {
            Content = $"Показать ещё {next} (не показано: {rest})",
            Style = (Style)FindResource("SecondaryButton"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 16),
        };
        _schemaMoreButton.Click += (_, _) => ShowMoreSchemaCards();
        ResultsPanel.Children.Add(_schemaMoreButton);
    }

    private void ShowMoreSchemaCards()
    {
        var upTo = Math.Min(_schemaMatched.Count, _schemaShown + MaxSchemaCardsShown);
        for (; _schemaShown < upTo; _schemaShown++)
            ResultsPanel.Children.Insert(_schemaShown, MakeSchematicCard(_schemaMatched[_schemaShown]));
        SyncSchemaMoreButton();
    }

    private void PerformSchemasSearch(string query) => _ = PerformSchemasSearchAsync(query, _searchGeneration);

    /// <summary>Кнопка «Остановить» — прерывает идущий обход второго диска. Уже показанные карточки
    /// остаются на экране: оператор жмёт её именно тогда, когда нужное уже нашлось.</summary>
    private void StopSearch_Click(object sender, RoutedEventArgs e)
    {
        var scan = _schemasScan;
        if (scan is null) return;
        try { scan.Cts.Cancel(); } catch (ObjectDisposedException) { /* обход уже завершился сам */ }
        StopSearchButton.IsEnabled = false;
    }

    private void UpdateStopButton()
    {
        var running = _schemasScan is not null;
        StopSearchButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        StopSearchButton.IsEnabled = running;
    }

    /// <summary>Асинхронная версия поиска по Схемам. Единственная по-настоящему медленная часть —
    /// обход второго диска в SchematicService: сетевая шара бывает под 400 ГБ, и Directory.
    /// EnumerateFiles по всем подпапкам раньше шёл прямо здесь, синхронно, на потоке интерфейса —
    /// первый поиск за сессию (и первый после смены пути второго диска, пока не наполнился кэш
    /// SchematicService) намертво вешал окно на всё время обхода.
    ///
    /// Обход уходит в Task.Run под тем же индикатором занятости внизу окна, что и остальные фоновые
    /// операции (см. AutoSyncMissingAsync, DownloadFirmware) — окно остаётся отзывчивым, оператор
    /// может уйти на другую вкладку. Только сам обход (EnsureScanned) идёт в фоне: подбор совпадений
    /// по конкретному запросу (Matches) — это уже дешёвая фильтрация прогретого кэша в памяти, и её
    /// нарочно оставляем синхронной на потоке интерфейса, потому что у неё out-параметры (usedFallback/
    /// convertedQuery для проверки раскладки клавиатуры) — через await/Task их не передать, а вызывать
    /// после await, как здесь, можно.
    ///
    /// generation — тот же приём, что и в ScanDiskFlagsAsync/AutoSyncMissingAsync: если за время обхода
    /// стартовал новый поиск (другой запрос, режим или фильтр), устаревшая выдача просто не рисуется —
    /// новая уже отрисована собственным запуском этого же метода.
    ///
    /// Три вещи, которых здесь раньше не было и по которым пришли жалобы:
    /// 1. Обход РОВНО ОДИН на диск. Раньше повторное «Найти» дожидалось той же задачи, но заводило свой
    ///    индикатор занятости — у оператора «росла очередь» ровно из этих ожиданий. Теперь второе
    ///    нажатие вообще не начинает новую операцию: обход к запросу не привязан, ему просто
    ///    переставляют фильтр.
    /// 2. Выдача появляется ПО ХОДУ обхода (onFound), а не после него — 400 ГБ шара читается минутами,
    ///    и всё это время экран был пуст.
    /// 3. Обход прерывается кнопкой «Остановить» — увидел нужное, дальше читать диск незачем.</summary>
    private async Task PerformSchemasSearchAsync(string query, int generation)
    {
        var diskPath = _services.Cfg.SecondDiskPath();
        if (string.IsNullOrEmpty(diskPath))
        {
            StatusLabel.Text = "Путь ко второму диску не задан";
            EmptyLabel.Text = "Второй диск не настроен — укажите его в разделе «Настройки»";
            EmptyLabel.Visibility = Visibility.Visible;
            return;
        }

        var exact = ExactWordCheck.IsChecked == true;
        var tokens = SchematicService.QueryTokens(query);
        var extensions = ActiveSchemaExtensions();
        // Весь настроенный список (Настройки → Иерархия → «Расширения поиска схем») — что вообще
        // считается схемой при обходе диска, независимо от того, какие галочки сейчас отмечены.
        var scanExtensions = ActiveSchemaScanExtensions();

        // Обход этого же диска уже идёт — новый не запускаем (см. п.1 в комментарии выше), а
        // перенацеливаем текущий на новый запрос: то, что диск успел отдать, перерисовывается сразу,
        // остальное дорисуется по мере обхода.
        if (_schemasScan is { } running && running.DiskPath == diskPath)
        {
            RetargetSchemasScan(running, query, tokens, exact, extensions, generation);
            return;
        }

        // Диск уже обойден в этой сессии (обычный случай для второго и следующих поисков) — фильтруем
        // готовый список в памяти, без фона, индикатора занятости и кнопки «Остановить».
        if (_services.Schematics.IsScanned(diskPath, scanExtensions))
        {
            ShowSchemasFromCache(diskPath, query, exact, extensions, scanExtensions);
            return;
        }

        var scan = new SchemasScan
        {
            DiskPath = diskPath,
            Cts = new CancellationTokenSource(),
            ScanExtensions = scanExtensions,
            Tokens = tokens,
            ExactWord = exact,
            Extensions = extensions,
            Query = query,
            Generation = generation,
        };
        _schemasScan = scan;
        UpdateStopButton();
        StatusLabel.Text = "Чтение второго диска… найдено: 0";

        var cancelled = false;
        using (_host.BeginBusy("Чтение второго диска…"))
        {
            try
            {
                await Task.Run(() => _services.Schematics.EnsureScanned(diskPath, scan.Cts.Token,
                    hit => OnSchemaFileFound(scan, hit), scanExtensions));
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            finally
            {
                if (ReferenceEquals(_schemasScan, scan)) _schemasScan = null;
                scan.Cts.Dispose();
                UpdateStopButton();
            }
        }

        // Выдача уже устарела — поверх этого поиска запустился другой (сменили режим/запрос так, что
        // обход стал не нужен). Рисовать итог нечего: экраном владеет тот, другой поиск.
        if (scan.Generation != _searchGeneration) return;

        if (cancelled)
        {
            // Последняя пачка совпадений могла не успеть доехать до потока интерфейса: заявка на
            // отрисовку ставится с фоновым приоритетом, а обход к этому моменту уже закончился и
            // обнулил _schemasScan — FlushSchemaCards такую пачку отбрасывает как чужую. Прерванный
            // обход кэша не пишет, перерисовать выдачу неоткуда, поэтому дочерпываем пачку сами.
            DrainPendingSchemaCards(scan);
            StatusLabel.Text = _schemaMatched.Count > 0
                ? $"Поиск остановлен — найдено: {ShownOf()}"
                : "Поиск остановлен — диск прочитан не полностью";
            if (_schemaMatched.Count == 0)
            {
                EmptyLabel.Text = "Поиск остановлен до того, как что-то нашлось — нажмите «Найти», чтобы прочитать диск заново";
                EmptyLabel.Visibility = Visibility.Visible;
            }
            return;
        }

        FinishSchemasScan(scan);
    }

    private const string SchemaNotFoundHint = "Схема не найдена — проверьте название шкафа или второй диск";
    private const string SchemaNotFoundFilteredHint = "Схема не найдена — возможно, дело в фильтре по расширению: «Фильтры» → «Сбросить фильтры»";

    /// <summary>Сколько найдено и сколько из этого показано — вторая часть появляется, только если
    /// упёрлись в потолок отрисовки.</summary>
    private string ShownOf() => SearchResultCap.Describe(_schemaMatched.Count, _schemaShown);

    /// <summary>Оператор нажал «Найти» с другим запросом, пока диск ещё читается. Обход общий и
    /// продолжается, меняется только то, что из него показывать.</summary>
    private void RetargetSchemasScan(SchemasScan scan, string query, string[] tokens, bool exact,
        HashSet<string> extensions, int generation)
    {
        List<SchematicHit> alreadyFound;
        lock (scan.Sync)
        {
            scan.Tokens = tokens;
            scan.ExactWord = exact;
            scan.Extensions = extensions;
            scan.Query = query;
            scan.Generation = generation;
            // Накопленное по СТАРОМУ запросу выбрасываем прямо здесь, под тем же замком, под которым
            // меняется сам запрос: иначе пачка, найденная секунду назад, дорисовалась бы поверх
            // выдачи нового запроса. Всё, что подходит под новый, ниже перерисовывается из Found.
            scan.Pending.Clear();
            alreadyFound = new List<SchematicHit>(scan.Found);
        }

        ResultsPanel.Children.Clear();
        ClearSchemaResults();
        foreach (var hit in alreadyFound)
        {
            if (!SchematicService.HitMatches(hit, tokens, exact)) continue;
            if (!SchematicService.HitMatchesExtension(hit, extensions)) continue;
            AddSchemaCard(hit);
        }
        SyncSchemaMoreButton();
        StatusLabel.Text = $"Чтение второго диска… найдено: {ShownOf()}";
        EmptyLabel.Visibility = _schemaShown > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_schemaShown == 0) EmptyLabel.Text = "Диск ещё читается — совпадений пока нет";
    }

    /// <summary>Диск уже обойден: выдача целиком, сразу и в привычном порядке (по названию шкафа).
    /// Здесь же — вопрос про раскладку клавиатуры: он имеет смысл только когда точно известно, что по
    /// набранному не нашлось ничего, а на середине обхода это ещё не известно.</summary>
    private void ShowSchemasFromCache(string diskPath, string query, bool exact, HashSet<string> extensions,
        HashSet<string>? scanExtensions = null)
    {
        var hits = _services.Schematics.Matches(diskPath, query, exact,
            LayoutFallbackAllowed(query), out var usedFallback, out var convertedQuery, extensions,
            scanExtensions ?? ActiveSchemaScanExtensions());
        if (hits.Count == 0)
        {
            ShowNoResults(query, extensions.Count > 0 ? SchemaNotFoundFilteredHint : SchemaNotFoundHint);
            return;
        }

        // Потолок отрисовки тот же, что и у потоковой выдачи: этот путь рисовал ВСЁ, что нашлось на
        // диске, и на широком запросе («1» по домашней папке — 23 446 совпадений в живом прогоне)
        // вешал окно на минуты. Остальное дорисовывается кнопкой «Показать ещё».
        ResultsPanel.Children.Clear();
        ClearSchemaResults();
        foreach (var hit in hits) AddSchemaCard(hit);
        SyncSchemaMoreButton();
        StatusLabel.Text = $"Найдено: {ShownOf()}";

        if (!ConfirmLayoutFallback(query, usedFallback, convertedQuery))
            ShowNoResults(query, SchemaNotFoundHint);
    }

    /// <summary>Обход дошёл до конца — выдача перерисовывается из прогретого кэша целиком.
    ///
    /// Раньше здесь только переписывался текст статуса поверх того, что успела нарисовать потоковая
    /// выдача, и этому нельзя было верить по двум причинам. Во-первых, пачка, найденная в самом конце
    /// обхода, до потока интерфейса не доезжала (заявка фонового приоритета против уже обнулённого
    /// _schemasScan) — живой прогон показал 108 карточек и «Найдено: 108» там, где на диске лежали 352
    /// подходящих файла. Во-вторых, потоковая выдача идёт в порядке обхода папок, а не по названию
    /// шкафа, как везде в программе. Перерисовка стоит копейки: кэш уже в памяти, а карточек всё
    /// равно не больше потолка отрисовки.
    ///
    /// Заодно только теперь точно известно, что по набранному не нашлось ничего, — и можно предложить
    /// ту же выдачу в другой раскладке клавиатуры.</summary>
    private void FinishSchemasScan(SchemasScan scan) =>
        ShowSchemasFromCache(scan.DiskPath, scan.Query, scan.ExactWord, scan.Extensions, scan.ScanExtensions);

    /// <summary>Дорисовать пачку совпадений, которую обход накопил, но не успел отдать интерфейсу.
    /// В отличие от FlushSchemaCards не сверяется с _schemasScan: вызывается уже ПОСЛЕ того, как обход
    /// снял себя с этого поля, и пачка всё ещё наша.</summary>
    private void DrainPendingSchemaCards(SchemasScan scan)
    {
        List<SchematicHit> batch;
        lock (scan.Sync)
        {
            scan.FlushQueued = false;
            if (scan.Pending.Count == 0) return;
            batch = new List<SchematicHit>(scan.Pending);
            scan.Pending.Clear();
        }
        if (scan.Generation != _searchGeneration) return;

        foreach (var hit in batch) AddSchemaCard(hit);
        SyncSchemaMoreButton();
    }

    /// <summary>Обход нашёл очередной файл схемы — вызывается на ФОНОВОМ потоке. Фильтр применяется
    /// здесь же, под замком (запрос мог смениться прямо сейчас), и на поток интерфейса уходят только
    /// совпадения: их единицы-десятки, а файлов на диске — сотни тысяч.</summary>
    private void OnSchemaFileFound(SchemasScan scan, SchematicHit hit)
    {
        bool needFlush;
        lock (scan.Sync)
        {
            scan.Found.Add(hit);
            if (!SchematicService.HitMatches(hit, scan.Tokens, scan.ExactWord)) return;
            if (!SchematicService.HitMatchesExtension(hit, scan.Extensions)) return;
            scan.Pending.Add(hit);
            needFlush = !scan.FlushQueued;
            scan.FlushQueued = true;
        }
        // Заявка ставится на фоновом приоритете и только одна на пачку: интерфейс сам решит, когда
        // ему удобно нарисовать накопленное, и не захлебнётся на широком запросе.
        if (needFlush)
            Dispatcher.BeginInvoke(new Action(() => FlushSchemaCards(scan)), DispatcherPriority.Background);
    }

    /// <summary>Нарисовать всё, что обход нашёл с прошлого раза. На потоке интерфейса.</summary>
    private void FlushSchemaCards(SchemasScan scan)
    {
        List<SchematicHit> batch;
        lock (scan.Sync)
        {
            scan.FlushQueued = false;
            if (scan.Pending.Count == 0) return;
            batch = new List<SchematicHit>(scan.Pending);
            scan.Pending.Clear();
        }
        // Пока пачка ехала на поток интерфейса, поиск мог смениться — тогда она уже не наша.
        if (!ReferenceEquals(_schemasScan, scan) || scan.Generation != _searchGeneration) return;

        foreach (var hit in batch) AddSchemaCard(hit);
        SyncSchemaMoreButton();
        StatusLabel.Text = $"Чтение второго диска… найдено: {ShownOf()}";
    }

    /// <summary>Совпадение попадает в общий список ВСЕГДА, а карточка рисуется, только пока не упёрлись
    /// в потолок — остальное дорисует «Показать ещё» (см. SyncSchemaMoreButton, её вызывает тот, кто
    /// добавил пачку целиком). Карточка вставляется перед кнопкой, а не в конец списка.</summary>
    private void AddSchemaCard(SchematicHit hit)
    {
        _schemaMatched.Add(hit);
        if (_schemaShown >= MaxSchemaCardsShown) return;
        EmptyLabel.Visibility = Visibility.Collapsed;
        ResultsPanel.Children.Insert(_schemaShown, MakeSchematicCard(hit));
        _schemaShown++;
    }

    // ── Keyboard-layout fallback prompt / learning ──────────────────────────
    // See SearchService.SearchWithLayoutFallback and Database.LayoutFallback — a search that found
    // nothing as typed but did find something after remapping the query to the other keyboard layout
    // asks the operator once whether that guess was right, and remembers the answer per exact query
    // string so a consistent answer eventually stops (or permanently skips) the prompt.

    private static string LayoutFallbackKey(string query) => query.Trim().ToUpperInvariant();

    private bool LayoutFallbackAllowed(string query) =>
        !_liveSearchPass &&
        _services.Cfg.LayoutFallbackEnabled() &&
        _services.Db.GetLayoutFallbackDecision(LayoutFallbackKey(query)) != LayoutFallbackDecision.Never;

    /// <summary>Call after rendering results. Returns false when the operator rejected the converted
    /// query — the caller should then discard the just-rendered results and show "not found" instead,
    /// since they weren't what was actually searched for.</summary>
    private bool ConfirmLayoutFallback(string originalQuery, bool usedFallback, string convertedQuery)
    {
        if (!usedFallback) return true;

        var key = LayoutFallbackKey(originalQuery);
        if (_services.Db.GetLayoutFallbackDecision(key) == LayoutFallbackDecision.Always) return true;

        // Already asked (and answered) this exact question earlier in this page instance's life —
        // a silent re-search of the SAME unchanged text (tab switch, background sync tick, closing
        // an edit dialog) reuses that answer instead of prompting again and recording a second vote.
        if (_lastLayoutFallbackResolvedKey == key) return _lastLayoutFallbackResolvedYes;

        var reply = AppMessageBox.Show(
            $"По запросу «{originalQuery}» ничего не найдено. Похоже, была включена не та раскладка " +
            $"клавиатуры — показаны результаты по «{convertedQuery}».\n\nЭто то, что вы искали?",
            "Проверка раскладки клавиатуры", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);

        _services.Db.RecordLayoutFallbackFeedback(key, reply == MessageBoxResult.Yes, _services.Cfg.LayoutFallbackThreshold());
        _lastLayoutFallbackResolvedKey = key;
        _lastLayoutFallbackResolvedYes = reply == MessageBoxResult.Yes;
        return _lastLayoutFallbackResolvedYes;
    }

    /// <summary>Человек попросил показать то, что спрятало правило «слова по запросу». Живёт один
    /// поиск — см. PerformFirmwareSearch.</summary>
    private bool _revealOnDemandWords;

    /// <summary>ЧТОБЫ ЧЕЛОВЕК УВИДЕЛ ЭТО САМ, не дожидаясь разбора.
    ///
    /// Правило «слова по запросу» прячет прошивку молча, и со стороны это неотличимо от «её нет на
    /// диске». Отсюда и тянется беда, на которую жалуются месяцами: залили версию — не находится,
    /// помогает только залить дубликатом. Поэтому если поиск что-то спрятал — он обязан это
    /// сказать и дать показать: «Скрыто 2 версии по слову „Рх“ — показать».
    ///
    /// Нажатие НЕ правит запрос и НЕ трогает список слов: оно повторяет ровно тот же поиск с
    /// выключенным правилом. Подменять набранное или молча удалять слово из общего списка —
    /// значит сделать за человека то, о чём он не просил, да ещё и на всех машинах сразу.</summary>
    private void AddOnDemandHiddenHint(SearchTrace? trace, bool revealed)
    {
        if (trace is null || trace.HiddenByWordCount == 0) return;

        var count = trace.HiddenByWordCount;
        var words = string.Join("», «", trace.HidingWords);
        if (words.Length == 0) return;

        if (revealed)
        {
            // Спрятанное уже показано — подсказка остаётся, но объясняет, ПОЧЕМУ выдача шире
            // обычной. Без неё человек увидел бы лишние строки и не понял, откуда они.
            ResultsPanel.Children.Insert(0, new TextBlock
            {
                Text = $"Показано {count} {VersionsPlural(count)}, обычно скрытых по слову «{words}» " +
                       "(Настройки → Поиск → слова по запросу)",
                Style = (Style)FindResource("MutedText"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8),
            });
            return;
        }

        var button = new Button
        {
            Content = $"Скрыто {count} {VersionsPlural(count)} по слову «{words}» — показать",
            Style = (Style)FindResource("SecondaryButton"),
            Margin = new Thickness(0, 0, 0, 8),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        button.Click += (_, _) =>
        {
            _revealOnDemandWords = true;
            PerformSearch();
        };
        ResultsPanel.Children.Insert(0, button);
    }

    /// <summary>ПОЧЕМУ ПОКАЗАНА НЕ САМАЯ СВЕЖАЯ ВЕРСИЯ.
    ///
    /// Ручная отметка «текущая» — законный способ придержать выдачу на проверенной версии, когда
    /// более новую забраковали, а откатывать формально не стали. Беда в том, что отметка ставится
    /// один раз, а действует вечно и молча: 28.12.2026 выяснилось, что ПЖ 2.0 SMH4 месяц показывала
    /// версию 0002, хотя 0003…0007 давно залиты, — и со стороны это выглядело как «прошивка
    /// пропала». Поэтому выдача обязана сказать об отметке сама.
    ///
    /// Кнопки «показать» здесь НЕТ намеренно, в отличие от подсказки про слова-исключения: снять
    /// отметку — решение о том, какую версию считать рабочей для всей компании, а не настройка
    /// своего экрана. Галочка «показывать все версии» рядом и так покажет спрятанное.</summary>
    private void AddManualCurrentHint(SearchTrace? trace)
    {
        if (trace?.ManualCurrentVersion is not { Length: > 0 } version) return;
        if (ShowAllVersionsCheck.IsChecked == true) return;

        ResultsPanel.Children.Insert(0, new TextBlock
        {
            Text = $"Показана не самая свежая версия: на {version} стоит отметка «текущая». " +
                   "Снять её можно в Настройках → Прошивки.",
            Style = (Style)FindResource("MutedText"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        });
    }

    /// <summary>1 версия, 2 версии, 5 версий.</summary>
    private static string VersionsPlural(int n)
    {
        var tens = n % 100;
        if (tens is >= 11 and <= 14) return "версий";
        return (n % 10) switch { 1 => "версия", 2 or 3 or 4 => "версии", _ => "версий" };
    }

    /// <summary>Разбор поиска — в тихий канал диагностики (см. Core/Services/SearchTraceDrop.cs).
    /// Здесь только «можно ли и стоит ли»; что именно считается интересным и как часто это
    /// разрешено — решает сам SearchTraceDrop, потому что это правило, а не свойство экрана.
    ///
    /// Отправка — фоновой задачей и без ожидания: человек ждёт выдачу, а не сеть. Любой срыв
    /// гасится здесь же — диагностика не имеет права уронить поиск.</summary>
    private void ReportSearchTrace(SearchTrace? trace)
    {
        try
        {
            if (!SearchTraceDrop.Interesting(trace)) return;
            if (!_services.Cfg.AutoDiagnosticsEnabled()) return;
            if (!TraceLedger.Allow(trace, DateTime.UtcNow)) return;

            var url = _services.Cfg.DiagnosticsDropUrl();
            var code = _services.Cfg.DiagnosticsDropCode();
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(code)) return;

            var machine = Environment.MachineName;
            var takenAt = DateTime.UtcNow;
            var json = trace!.ToJson(machine, AppUpdateService.CurrentVersionText, takenAt);
            _ = Task.Run(async () =>
            {
                var result = await SearchTraceDrop.SendAsync(json, machine, takenAt, url, code);
                if (!result.Ok) AppLog.Warn(AppLog.AreaSearch, $"разбор поиска не отправлен: {result.Error}");
            });
        }
        catch (Exception ex)
        {
            AppLog.Error(AppLog.AreaSearch, "разбор поиска не отправлен", ex);
        }
    }

    /// <summary>Память «что уже присылали» — одна на всю программу, а не на экран: страница поиска
    /// пересоздаётся при переключении вкладок, и вместе с ней обнулялся бы и счёт за сутки.</summary>
    private static readonly SearchTraceLedger TraceLedger = new();

    private void ShowNoResults(string query, string hint)
    {
        ResultsPanel.Children.Clear();
        ClearSchemaResults();
        StatusLabel.Text = $"По запросу «{query}» ничего не найдено";
        EmptyLabel.Text = hint;
        EmptyLabel.Visibility = Visibility.Visible;
    }

    private Border MakeSchematicCard(SchematicHit hit)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = hit.CabinetName,
            Style = (Style)FindResource("SubtitleText"),
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = hit.Path,
            Style = (Style)FindResource("MutedText"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var openBtn = new Button { Content = "Открыть", Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 8, 0) };
        openBtn.Click += (_, _) => OpenSchematic(hit);
        actions.Children.Add(openBtn);
        // Рядом со схемой в папке шкафа обычно лежит остальное по нему же (исходник DWG, фотографии,
        // спецификация) — открыть папку целиком нужно не реже, чем сам файл.
        var folderBtn = new Button { Content = "Открыть папку", Style = (Style)FindResource("SecondaryButton") };
        folderBtn.ToolTip = "Открыть папку, в которой лежит этот файл — с выделенным файлом";
        folderBtn.Click += (_, _) => OpenSchematicFolder(hit);
        actions.Children.Add(folderBtn);
        panel.Children.Add(actions);

        return new Border { Style = (Style)FindResource("CardBorder"), Margin = new Thickness(0, 0, 0, 10), Child = panel };
    }

    private void OpenSchematic(SchematicHit hit)
    {
        if (!File.Exists(hit.Path))
        {
            AppMessageBox.Show($"Файл схемы не найден:\n{hit.Path}", "Схема", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        TryOpen(hit.Path);
    }

    /// <summary>Проводник с выделенным файлом (/select), а не просто открытая папка: в папке шкафа
    /// лежит десяток файлов, и найденный в ней ещё надо отыскать глазами. Файла уже нет (диск успел
    /// измениться с момента обхода) — открываем хотя бы саму папку.</summary>
    private static void OpenSchematicFolder(SchematicHit hit)
    {
        if (File.Exists(hit.Path))
        {
            try
            {
                Services.ShellOpen.Select(hit.Path, "Показать файл");
                return;
            }
            catch (Exception) { /* ниже — обычное открытие папки */ }
        }

        var folder = Path.GetDirectoryName(hit.Path);
        if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder)) TryOpen(folder);
        else AppMessageBox.Show($"Папка не найдена:\n{folder}", "Схема", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void EditParamTags(ParamFile file)
    {
        var title = $"{file.Filename} [{file.Manufacturer}]";
        var dlg = new EditParamTagsDialog(_services.Db, file.Tags, title) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;

        _services.Db.UpdateParamFileTags(file.Id!.Value, dlg.ResultTags);
        _host.ShowStatus($"Теги обновлены: {file.Filename}", category: NotificationCategory.FirmwareCatalogChanged);
        PerformSearch();
    }

    private static void OpenParamFile(ParamFile file)
    {
        var full = Path.Combine(file.DiskPath, file.Filename);
        if (File.Exists(full)) TryOpen(full);
        else if (Directory.Exists(file.DiskPath)) TryOpen(file.DiskPath);
        else AppMessageBox.Show($"Файл не найден:\n{full}", "Параметры", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static void OpenParamFileFolder(ParamFile file)
    {
        if (Directory.Exists(file.DiskPath)) TryOpen(file.DiskPath);
        else AppMessageBox.Show($"Папка не найдена:\n{file.DiskPath}", "Параметры", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>Кнопка «Теги» на карточке — короткий редактор, правящий ТОЛЬКО теги (см.
    /// EditFwTagsDialog). Запись читается ЗДЕСЬ, прямо перед открытием, а не берётся из result:
    /// выдача поиска может быть построена давно, а в теги с тех пор мог прилететь обмен с диска.
    ///
    /// Соседний EditTags ниже открывает полное окно модерации — пункт «Модерация прошивки» в «Ещё».
    /// Два метода, а не один с флагом: это разные окна с разными правилами записи, и склеивать их
    /// значит рано или поздно открыть не то.</summary>
    private void EditFwTags(HierarchyResult result)
    {
        var v = _services.Db.GetFwVersionById(result.FwVersionId);
        if (v is null)
        {
            AppMessageBox.Show("Версия не найдена в базе.", "Теги", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var dlg = new EditFwTagsDialog(_services.Db, v, $"{result.Name} {result.DisplayVersion}".Trim())
        { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;

        EditFwTagsDialog.Apply(dlg, _services, _host, v.Id!.Value);
        PerformSearch();
    }

    private void EditTags(HierarchyResult result)
    {
        var v = _services.Db.GetFwVersionById(result.FwVersionId);
        if (v is null)
        {
            AppMessageBox.Show("Версия не найдена в базе.", "Теги", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var dlg = new EditFirmwareDialog(_services, v, $"{result.Name} {result.DisplayVersion}", _host) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;

        // Что именно изменилось (какие теги добавились/убрались и у какой прошивки по-человечески)
        // сообщает сам ReportChanges внутри ApplyResult — прежняя строка «Теги обновлены:
        // 2.0.0042.0003» дублировала его и была заметно менее внятной.
        EditFirmwareDialog.ApplyResult(dlg, _services, _host, v.Id!.Value);
        PerformSearch();
    }

    // ── Local cache helpers ───────────────────────────────────────────────

    private static string SanitizeName(string name) => LocalFirmwareCache.SanitizeName(name);

    private static bool HasLocal(HierarchyResult result) => LocalFirmwareCache.HasVersion(result.Name, result.VersionRaw);

    private static bool HasAnyLocal(HierarchyResult result) => LocalFirmwareCache.HasAny(result.Name);

    /// <summary>preferredName, when set, is FwVersionRecord.ExecutableHint — the file the operator
    /// explicitly picked at upload time because the folder had nothing matching a recognized
    /// extension (see UploadView.PromptExecutableHint). Takes priority over the "first non-doc
    /// file" heuristic below, which is otherwise arbitrary when a folder holds several files
    /// (driver DLLs etc. alongside the real executable).</summary>
    private static string? FindUsableFile(string dir, string? preferredName = null)
    {
        if (!Directory.Exists(dir)) return null;
        // Подсказка может указывать на файл во ВЛОЖЕННОЙ папке («Driver\App.exe») — разбирает и
        // проверяет её ExecutableHintResolver, он же отсекает мусорные значения (абсолютный путь,
        // «..»), которые могли приехать с другой машины через синхронизацию конфига.
        var preferred = ExecutableHintResolver.Resolve(dir, preferredName);
        if (preferred is not null) return preferred;
        return Directory.EnumerateFiles(dir).FirstOrDefault(f =>
            Path.GetExtension(f).ToLowerInvariant() is var ext && ext != ".md" && ext != ".txt" && ext != ".log");
    }

    // Детект «первый файл с нужным расширением в дереве папки» переехал в PlcOpenResolver.
    // FindByExtensions — им пользуются оба резолвера (ПЛК и панель), здесь дубля больше нет.

    /// <summary><paramref name="versionDir"/> — РЕАЛЬНАЯ папка версии (ResolvedNetworkDir), а не
    /// записанный disk_path: если папку переименовали/перезалили, точного пути нет, и папка
    /// контроллера — с ней рядом лежат «Карта ВВ»/«Инструкция»/«Карта Modbus» — иначе не находилась.
    /// Ровно жалоба «инструкция на диске есть, а в карточке её взаимодействия нет». Принимается
    /// готовой, а не вычисляется здесь: за один досмотр карточки эта функция зовётся по нескольку раз
    /// (по разу на папку документа), и каждое вычисление — отдельный поход на сетевую шару.
    ///
    /// Сама развилка «своя папка внутри версии или общая папка контроллера» живёт в VersionLayout
    /// (docs/hierarchy-rework-plan.md, этап 4) — это ЕДИНСТВЕННОЕ место в приложении, откуда
    /// читаются документы версии, поэтому одной этой строчкой обе раскладки становятся видны
    /// одинаково. Заодно чинится ОПЦ новой раскладки: её родитель — папка «ОПЦ», а не контроллер,
    /// и прежний Directory.GetParent искал документы внутри «ОПЦ» (ControllerFolderOf знает про
    /// лишний уровень).</summary>
    ///
    /// Сам подбор папки переехал в VersionDocFolders.ReadFolderFor: ту же карту ВВ открывает ещё и
    /// мобильная страница (IoMapDocs), а два читателя одного документа обязаны смотреть в одну
    /// папку — иначе человек у шкафа и человек за компьютером спорили бы о карте, глядя в разные
    /// файлы.
    private static string? FindSiblingFolder(HierarchyResult result, string versionDir, string folderName) =>
        VersionDocFolders.ReadFolderFor(versionDir, result.EquipmentType, result.SubtypeName,
            result.Controller, folderName);

    // ── Card actions ──────────────────────────────────────────────────────

    /// <summary>Папки, в которых может лежать эта версия, в порядке предпочтения: точная папка версии
    /// в локальном кэше, остальные локальные версии этой прошивки (свежие первыми), и только потом
    /// сетевая папка — открывать локальную копию всегда лучше, чем дёргать сеть.</summary>
    private static IEnumerable<string> CandidateFolders(HierarchyResult result, string net)
    {
        var baseDir = Path.Combine(ConfigService.LocalFw, SanitizeName(result.Name));
        yield return Path.Combine(baseDir, result.VersionRaw);

        if (Directory.Exists(baseDir))
            foreach (var sub in Directory.EnumerateDirectories(baseDir).OrderByDescending(d => d))
                yield return sub;

        if (!string.IsNullOrEmpty(net)) yield return net;
    }

    private static IEnumerable<string> CandidateFolders(HierarchyResult result) =>
        CandidateFolders(result, ResolvedNetworkDir(result));

    /// <summary>Реальная папка версии на сетевом диске: точный disk_path, если он на месте, иначе
    /// однозначно найденная переименованная папка ТОЙ ЖЕ версии с той же меткой сборки, а
    /// disk_path устареть после синхры (файлы лежат рядом под другим именем, см.
    /// FirmwareDiskPresence.ResolveVersionDir). Раньше открытие/синхра/обход шли по точному disk_path
    /// вслепую и упирались в «папки нет», хотя прошивка на диске есть — та же жалоба, что чинил показ
    /// карточки, но там робастной сделали только проверку «прятать ли», а открытие/синхру — нет.
    /// Перезалив с другой датой или совпадение одной даты при другом номере для действий над
    /// прошивкой не годятся: присутствие похожей сборки не даёт права подставлять её файл.
    /// Возвращаем исходный путь, если реальную папку не нашли: пусть вызывающий покажет его в «не
    /// найдено». Ходит на диск — звать из фонового обхода или по клику, не из отрисовки.</summary>
    private static string ResolvedNetworkDir(HierarchyResult result) =>
        FirmwareDiskPresence.ResolveVersionDir(result.FirmwareDir, result.VersionRaw, requireExactVersion: true) ?? result.FirmwareDir;

    /// <summary>Папки ИМЕННО этой версии — без соседних версий из локального кэша, в отличие от
    /// CandidateFolders.
    ///
    /// Для «чем открыть» подмена соседней версией — приемлемый фоллбэк (лучше открыть хоть что-то,
    /// чем сказать «не найдено»), а для .lfs/.psl — нет: карточка тогда пишет «LFS ✓» у версии, где
    /// его не выкладывали, кнопка «Загрузить в ПЛК» подставляет .lfs ЧУЖОЙ версии, и в контроллер
    /// уезжает не та прошивка. Поймано живьём: версия с одним .psl показывала «LFS ✓», потому что
    /// рядом в кэше лежала более свежая версия с собранным файлом.</summary>
    // Упомянутый выше фоллбэк «чем открыть» больше не применяется к открытию файлов ПЛК и
    // автодетекту HMI: даже подсказка оператора должна разрешаться только внутри этой версии.
    private static IEnumerable<string> VersionFolders(HierarchyResult result, string net)
    {
        yield return Path.Combine(ConfigService.LocalFw, SanitizeName(result.Name), result.VersionRaw);
        if (!string.IsNullOrEmpty(net)) yield return net;
    }

    private static IEnumerable<string> VersionFolders(HierarchyResult result) =>
        VersionFolders(result, ResolvedNetworkDir(result));

    private static string? ResolveOpenTarget(HierarchyResult result)
    {
        var net = ResolvedNetworkDir(result);
        foreach (var dir in CandidateFolders(result, net))
            if (FindUsableFile(dir, result.ExecutableHint) is { } target) return target;

        // Ничего похожего на открываемый файл — но если папка версии на диске есть (точная или
        // соседняя той же сборки), показать хотя бы её содержимое полезнее, чем сказать «не найдено».
        return Directory.Exists(net) ? net : null;
    }

    /// <summary>Проекты, где ПЛК и панель лежат в ОДНОЙ папке — это не только KINCO: то же бывает у
    /// любого вендора, где панель собирается отдельным файлом рядом с программой ПЛК. Поэтому сначала
    /// смотрим на явно указанный оператором исполняемый файл (работает для любого проекта и для
    /// файлов во вложенных папках), и только если подсказки нет — на старый детект по расширениям,
    /// иначе «первый подходящий файл в папке» может открыть файл панели вместо программы ПЛК.</summary>
    private void OpenPlc(FirmwareCard card)
    {
        var result = card.Result;
        // Что именно откроется — решает PlcOpenResolver, тот же, что посчитал расширение для подписи
        // кнопки при обходе диска. Держать эти два решения в одном месте обязательно: разойдись они —
        // на кнопке было бы написано одно расширение, а открывался бы другой файл.
        var sources = PlcSources(result);
        // Выбрано СОБРАННОЕ исполнение — смотрим только в его папку: открыть базовую сборку там, где
        // человек выбрал готовую конфигурацию, значит молча подсунуть не тот проект. Когда
        // конфигурации нет, resolver сам вернул базовые папки, и открывается то же, что и всегда
        // (а почему — написано на карточке).
        if (ExecutionTargetFor(card) is { Configured: true } exec && exec.Execution.Length > 0)
            sources = sources with
            {
                CandidateFolders = exec.Folders,
                VersionFolders = exec.Folders,
                FilteredFolders = exec.Folders,
                NetworkFolder = exec.Folders.Count > 0 ? exec.Folders[^1] : sources.NetworkFolder,
            };
        var target = PlcOpenResolver.Resolve(sources);
        if (target is null)
        {
            OfferDownload(result, "Открыть");
            return;
        }
        TryOpen(target);
    }

    /// <summary>Зеркально OpenPlc: решение «что откроется» живёт в HmiOpenResolver (отдельная папка
    /// HMI-проекта → явно указанный файл панели внутри папки версии → детект по расширениям), он же
    /// посчитал расширение для подписи кнопки при обходе диска — разойтись они не могут.</summary>
    private void OpenHmi(HierarchyResult result)
    {
        if (HmiOpenResolver.Resolve(HmiSources(result)) is { } target)
        {
            // Проект формата «папка» (.fsprj), загруженный когда-то ОДНИМ файлом: соседние файлы —
            // модель панели, драйверы — на диск не попали, и FStudio откроет его пустым, ругнувшись
            // «модель HMI не соответствует текущему программному обеспечению». Само по себе это уже не
            // случится (см. FirmwareAttachmentsService.CopyHmiProject), но у всех, кто загрузил панель
            // до этого, такие проекты на диске лежат — и молча открывать их нельзя: человек решит, что
            // сломан сам проект, а не то, как его положили.
            if (HmiProjectFormat.IsStrippedCopy(target, result.VersionRaw))
            {
                switch (HmiRepairDialog.Ask(Window.GetWindow(this), target))
                {
                    case HmiRepairChoice.Repair:
                        RepairHmiProject(result);
                        return;
                    case HmiRepairChoice.OpenAnyway:
                        break;
                    default:
                        return;
                }
            }
            TryOpen(target);
            return;
        }
        // Два разных «не найдено»: у версии записан путь к отдельному проекту панели, но на диске его
        // нет — это про конкретный путь; иначе панель просто не нашлась рядом с версией.
        if (!string.IsNullOrEmpty(result.HmiPath))
            AppMessageBox.Show($"HMI-проект не найден.\nПуть: {result.HmiPath}", "HMI-проект",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        else
            OfferDownload(result, "Открыть HMI");
    }

    /// <summary>Заменяет лежащий на диске обрубок проекта панели нормальной папкой — прямо отсюда, с
    /// карточки, а не «сходите в модерацию»: путь через модерацию для таких версий не работал (поле
    /// «Открывать файл» указывало в папку прошивки), да и наткнувшийся на пустой проект наладчик идти
    /// туда не обязан. Оригинал спрашиваем у него: на диске его нет — программа когда-то забрала
    /// оттуда один файл, а остальное осталось на машине программиста.</summary>
    private void RepairHmiProject(HierarchyResult result)
    {
        var root = _services.Cfg.RootPath();
        var record = _services.Db.GetFwVersionById(result.FwVersionId);
        var names = _services.Db.GetFwVersionNames(result.FwVersionId);
        if (record is null || names is null || string.IsNullOrEmpty(root))
        {
            AppMessageBox.Show("Починить не получилось: не нашлась запись версии либо недоступен сетевой диск.",
                "HMI-проект", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Оригинальный файл HMI-проекта",
            Filter = "HMI-проект (*.fsprj)|*.fsprj|Все файлы (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        var picked = dlg.FileName;

        // Выбрали такую же копию без окружения (проще всего — ту же самую, диалог открывается там, где
        // был последний раз): скопировать её обратно значит получить ровно тот же пустой проект.
        if (HmiProjectFormat.IsStrippedCopy(picked, record.VersionRaw))
        {
            AppMessageBox.Show(
                "Этот файл лежит без своего окружения — то есть это такая же копия, а не оригинал.\n\n" +
                "Выберите проект там, где он открывается нормально: рядом с ним должны лежать модель " +
                "панели и драйверы.", "HMI-проект", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (HmiProjectFormat.SelectionWarning(picked) is { } warning)
        {
            AppMessageBox.Show(warning, "HMI-проект", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var request = new FirmwareAttachmentsRequest
        {
            RootPath = root,
            GroupName = names.Value.GroupName,
            SubtypeName = names.Value.SubtypeName,
            ControllerName = names.Value.ControllerName,
            HmiSourcePath = picked,
        };
        FirmwareAttachmentsResult applied;
        try
        {
            applied = FirmwareAttachmentsService.Apply(_services.Db, _services.Hierarchy, record, request);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppMessageBox.Show($"Не удалось скопировать проект панели:\n{ex.Message}", "HMI-проект",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (applied.Warnings.Count > 0)
        {
            AppMessageBox.Show(string.Join("\n", applied.Warnings), "HMI-проект",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Запись обновилась (Apply пишет hmi_path) — карточки в выдаче держат прежний путь, поэтому
        // поиск перечитываем, а открываем уже по новому пути из записи.
        PerformSearch();
        if (HmiOpenResolver.Resolve(HmiSources(result) with { HmiPath = record.HmiPath }) is { } repaired)
            TryOpen(repaired);
    }

    /// <summary>«Открыть папку» ищет ПАПКУ, а не открываемый файл.
    ///
    /// Жалоба Ильи 16.10.2026: «при отсутствии интернета я нажимаю открыть локальную папку и он
    /// выдаёт это сообщение, хотя она есть и я шью прошивку». Так и было: действие шло через
    /// ResolveOpenTarget, который сперва требует найти в папке ОТКРЫВАЕМЫЙ ФАЙЛ (нужно для «Открыть
    /// прошивку»), а папку отдаёт только как запасной вариант — и только сетевую. Без сети сетевой
    /// папки нет, локальная копия в расчёт не шла вовсе, и человеку сообщали «файлов нет», когда он
    /// этими самыми файлами в тот момент шил контроллер.
    ///
    /// Здесь достаточно существования папки, и локальная копия идёт первой: она и есть то, что
    /// просят открыть словом «локальную».</summary>
    private static string? ResolveFolderTarget(HierarchyResult result)
    {
        foreach (var dir in CandidateFolders(result))
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) return dir;
        return null;
    }

    private void OpenFirmwareFolder(HierarchyResult result)
    {
        var target = ResolveFolderTarget(result);
        if (target is null)
        {
            OfferDownload(result, "Открыть папку");
            return;
        }
        if (Directory.Exists(target))
            Services.ShellOpen.Folder(target, "Открыть папку");
        else
            Services.ShellOpen.Select(target, "Открыть папку");
    }

    /// <summary>Открыть папку версии именно на сетевом диске (result.FirmwareDir уже приведён к нашей
    /// форме диска в SearchService через FirmwarePathLocalizer) — в отличие от «Открыть папку с
    /// файлами», которая предпочитает локальную копию. Нужно, чтобы наладчик вручную почистил лишние
    /// файлы (несколько .lfs в одной папке) прямо там, где их видят коллеги.</summary>
    private void OpenServerFolder(HierarchyResult result)
    {
        // Реальная папка сборки, а не записанный disk_path вслепую: папку могли переименовать или
        // перезалить под другой датой — тогда точного пути нет, а файлы лежат рядом (ResolvedNetworkDir).
        var dir = string.IsNullOrEmpty(result.FirmwareDir) ? "" : ResolvedNetworkDir(result);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            AppMessageBox.Show(
                string.IsNullOrEmpty(dir)
                    ? "У этой версии не записан путь к папке на диске."
                    : $"Папка версии не найдена на сетевом диске:\n{dir}",
                "Открыть папку на сервере", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Services.ShellOpen.Folder(dir, "Открыть папку на сервере");
    }

    /// <summary>Открыть папку, где прошивка лежит в исходной раскладке диска, с выделенным файлом.
    /// Выделенным, а не просто папку: в архивных папках автора соседних сборок лежит по нескольку, и
    /// «та самая» — ровно тот файл, чьё содержимое совпало с выложенным (см. SourceNameMatcher).</summary>
    private void OpenSourceFolder(HierarchyResult result)
    {
        var path = result.SourcePath ?? "";
        if (string.IsNullOrWhiteSpace(path))
        {
            AppMessageBox.Show("У этой версии не записано, где лежит исходная прошивка.",
                "Открыть папку исходника", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // Файл могли перенести или переименовать уже после того, как путь записали. Тогда папка
        // обычно на месте — открываем её, это полезнее отказа.
        if (File.Exists(path)) { Services.ShellOpen.Select(path, "Открыть папку исходника"); return; }
        var dir = Path.GetDirectoryName(path) ?? "";
        if (dir.Length > 0 && Directory.Exists(dir))
        {
            AppMessageBox.Show($"Исходного файла на месте уже нет:\n{path}\n\nОткрываю папку, где он лежал.",
                "Открыть папку исходника", MessageBoxButton.OK, MessageBoxImage.Information);
            Services.ShellOpen.Folder(dir, "Открыть папку исходника");
            return;
        }
        AppMessageBox.Show($"Папка с исходной прошивкой недоступна:\n{path}",
            "Открыть папку исходника", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>Откуда брать файлы ВЫБРАННОГО на карточке исполнения — один ответ на все действия
    /// над файлом версии (открыть LFS/PSL, открыть проект ПЛК, залить в контроллер). Решение целиком
    /// в Core (FirmwareExecutionResolver): выдача только подставляет папки версии и справочник шкафа.
    ///
    /// В рабочей версии исполнений нет — справочник пустой, и ответ в точности прежний.</summary>
    private FirmwareExecutionTarget ExecutionTargetFor(FirmwareCard card)
    {
        var catalog = AppIdentity.IsBeta && card.SelectedExecution.Length > 0
            ? _services.Db.GetSubtypeExecutions(card.Result.SubtypeId)
            : (IReadOnlyList<string>)Array.Empty<string>();
        return FirmwareExecutionResolver.Resolve(VersionFolders(card.Result), card.SelectedExecution, catalog);
    }

    /// <summary>Положить готовую конфигурацию исполнения в ЭТУ версию — второй из двух выходов,
    /// названных в предупреждении на карточке.
    ///
    /// Новой версии и нового номера ПО здесь не появляется: файл ложится в «Прошивка\&lt;исполнение&gt;\»
    /// той же самой версии (FirmwareExecutionBuild). Ради этого всё и затевалось — «прошивка одна и
    /// та же, номер один».
    ///
    /// Кладём на СЕТЕВОЙ диск, а не в локальную копию: конфигурацию собирают для всех, и лежащая
    /// только у себя она не помогает никому, кроме того, кто её положил.</summary>
    private void PlaceExecutionBuild(FirmwareCard card)
    {
        var result = card.Result;
        var execution = card.SelectedExecution;
        if (execution.Length == 0)
        {
            AppMessageBox.Show(
                "Сначала выберите исполнение в карточке — то, для которого кладёте конфигурацию.\n\n"
                + "Исходная сборка кладётся обычной загрузкой прошивки.",
                "Конфигурация исполнения", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var versionDir = ResolvedNetworkDir(result);
        if (string.IsNullOrEmpty(versionDir) || !Directory.Exists(versionDir))
        {
            AppMessageBox.Show(
                "Папка версии на сетевом диске не найдена — положить конфигурацию некуда.",
                "Конфигурация исполнения", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Файлы конфигурации «{execution}»",
            Multiselect = true,
            Filter = "Все файлы (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;

        // Вопрос про непустую папку исполнения — общий с формой загрузки (ExecutionBuildPlacement):
        // двух разных ответов на «перезаписать ли то, что уедет в шкаф» быть не должно.
        var outcome = ExecutionBuildPlacement.Place(versionDir, execution, dlg.FileNames);
        if (outcome is null) return; // отказались заменять — это не ошибка

        if (!outcome.Ok)
        {
            AppMessageBox.Show(outcome.Error ?? "Не получилось положить конфигурацию.",
                ExecutionBuildPlacement.DialogTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _host.ShowStatus($"Конфигурация «{execution}» положена в {result.DisplayVersion}: файлов {outcome.Copied.Count}",
            category: NotificationCategory.FirmwareCatalogChanged);
        // Перестроить выдачу: пока карточка не узнала, что конфигурация появилась, она продолжает
        // честно писать, что её нет, — а это уже неправда.
        _host.InvalidateSearchResults();
    }

    private const string ReplaceDialogTitle = "Замена файла прошивки";

    /// <summary>ЗАМЕНИТЬ ФАЙЛ ПРОШИВКИ В ЭТОЙ ВЕРСИИ НА СЕРВЕРЕ (тикет Киселёва от 11.11.2026,
    /// версия 2.2.4): «добавить функционал для публикации пересобранной вручную LFS в общий доступ
    /// (замена на сервере)».
    ///
    /// Что здесь важно и почему именно так:
    /// <list type="bullet">
    /// <item>право проверяется ЗАНОВО, а не «пункт же показан»: роль могли сменить, пока выдача
    ///       висит на экране (RoleSwitchDialog), и карточка об этом не знает;</item>
    /// <item>работа уходит в фоновый поток под правом LongOperationRegistry — это запись файла в
    ///       папку версии на шаре компании, то есть ровно та операция, посреди которой нельзя ни
    ///       перезапускать программу (обновление), ни заливать эту же версию в ПЛК;</item>
    /// <item>подтверждение показывается ПО ПЛАНУ, посчитанному ядром, а не по догадке интерфейса:
    ///       человек видит то самое имя файла, которое будет заменено, и то самое, под которым
    ///       прежний ляжет рядом.</item>
    /// </list></summary>
    private async Task ReplaceFirmwareFileAsync(FirmwareCard card)
    {
        var result = card.Result;
        var role = _services.Cfg.CurrentRole();
        if (!FirmwareFileReplace.CanReplace(role))
        {
            AppMessageBox.Show(
                "Заменять файл прошивки на сервере может тот, кто модерирует прошивки — наладчик или "
                + "администратор. Ваша роль: " + ViewModels.RolesConfig.RoleLabel(role) + ".\n\n"
                + "Исправленную сборку можно выложить обычной загрузкой прошивки — она получит свой номер.",
                ReplaceDialogTitle, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var versionDir = ResolvedNetworkDir(result);
        if (string.IsNullOrEmpty(versionDir) || !Directory.Exists(versionDir))
        {
            AppMessageBox.Show(
                "Папка версии на сетевом диске не найдена — заменять нечего и негде. "
                + "Проверьте, виден ли диск.",
                ReplaceDialogTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Пересобранный файл прошивки для {result.Name} {result.DisplayVersion}".Trim(),
            Filter = "Прошивка LFS (*.lfs)|*.lfs|Все файлы (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;

        var now = DateTime.Now;
        var plan = FirmwareFileReplace.Prepare(versionDir, dlg.FileName, now);
        if (!plan.Ok)
        {
            AppMessageBox.Show(plan.Error!, ReplaceDialogTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var who = $"{_services.CurrentUserName} ({ViewModels.RolesConfig.RoleLabel(role)})";
        var question =
            $"Версия: {result.Name} {result.DisplayVersion}\n\n"
            + $"Будет заменён файл:\n{plan.TargetFile}\n\n"
            + $"Новый файл:\n{dlg.FileName}\n\n"
            + $"Прежний сохранится рядом:\n{plan.BackupFile}\n\n"
            + "Номер ПО не изменится: это та же версия с пересобранным файлом. "
            + $"Запись о замене («{who}») останется в журнале версии на диске.\n\n"
            + "Заменить?";
        if (AppMessageBox.Show(question, ReplaceDialogTitle, MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        if (!_services.Operations.TryBegin(LongOperationKind.FirmwareReplace,
                LongOperationSubject.Folder(versionDir), $"{ReplaceDialogTitle}: {result.Name} {result.DisplayVersion}".Trim(),
                out var lease, out var refusal))
        {
            AppMessageBox.Show(refusal, ReplaceDialogTitle, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        FirmwareFileReplace.Result outcome;
        try
        {
            _host.ShowStatus($"Заменяю файл прошивки в {result.DisplayVersion}…",
                category: NotificationCategory.FirmwareCatalogChanged, record: false);
            var source = dlg.FileName;
            outcome = await Task.Run(() => FirmwareFileReplace.Replace(versionDir, source, who, now));
        }
        finally
        {
            lease?.Dispose();
        }

        if (!outcome.Ok)
        {
            AppMessageBox.Show(
                (outcome.Error ?? "Не получилось заменить файл.")
                + "\n\nВерсия осталась с прежним файлом.",
                ReplaceDialogTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (outcome.NoteMissing)
            AppMessageBox.Show(
                "Файл заменён, но записать «кто и когда» в журнал версии на диске не удалось — "
                + "скорее всего, нет прав на запись в эту папку.\n\n"
                + "Скажите об этом администратору: без записи замена выглядит как правка файлов руками.",
                ReplaceDialogTitle, MessageBoxButton.OK, MessageBoxImage.Warning);

        _host.ShowStatus($"Файл прошивки {result.DisplayVersion} заменён; прежний — в «{VersionLayout.ReplacedFolderName}»",
            category: NotificationCategory.FirmwareCatalogChanged);

        // ⚠️ ЛОКАЛЬНЫЕ КОПИИ КОЛЛЕГ ЭТИМ НЕ ОБНОВЛЯЮТСЯ, и сделать это отсюда нечем: проверка
        // «нужно ли обновить локальную копию» сравнивает НОМЕРА версий (FirmwareUpdateService,
        // LocalFirmwareCache.HasVersion — есть папка с таким номером, значит копия свежая), а номер
        // здесь как раз и не меняется. У того, кто уже скачал эту версию, на диске останется старый
        // файл, пока он сам не нажмёт «Обновить локальную копию с диска». См. отчёт по тикету.
        //
        // СВОЮ копию обновляем сразу: иначе человек заменит файл на сервере и тут же зальёт в ПЛК
        // старый — из собственного кэша.
        if (LocalFirmwareCache.HasVersion(result.Name, result.VersionRaw))
            await DownloadFirmwareAsync(result);

        // Перерисовать выдачу: карточка обязана показать запись о замене (значок «i»).
        _host.InvalidateSearchResults();
    }

    private void OpenLoaderFile(FirmwareCard card, string extension, string label)
    {
        var result = card.Result;
        var target = ExecutionTargetFor(card);
        // VersionRaw — чтобы в общей папке ОПЦ одного шкафа открылся файл ИМЕННО этой сборки, а не
        // соседней (см. VersionFileMatch).
        var path = LoaderFiles.ResolveForVersion(VersionLayout.FirmwareFolders(target.Folders),
            result.ExecutableHint, target.SkipFolders, result.VersionRaw, extension);
        if (path is null)
        {
            AppMessageBox.Show($"Файл {label} не найден ни в локальной копии, ни в папке версии на диске.",
                $"Открыть файл {label}", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        TryOpen(path);
    }

    /// <summary>Сохраняет выбор способа подключения, сделанный прямо на карточке (см.
    /// FirmwareCard.ConnectionModeChangeRequested). Настройка машинная и общая для всех карточек —
    /// та же, что в Настройки → Лоадер, поэтому уже открытые карточки просто подхватят её при
    /// следующей отрисовке, отдельно их обновлять не нужно.</summary>
    private void SaveConnectionMode(string mode)
    {
        if (mode == _services.Cfg.LoaderConnectionMode()) return;
        _services.Cfg.SetLoaderConnectionMode(mode);
        // Настройка одна на машину — показываем её сразу на ВСЕХ карточках выдачи, иначе соседние
        // списки продолжали бы показывать прежний способ до перестроения выдачи.
        foreach (var card in ResultsPanel.Children.OfType<FirmwareCard>()) card.ShowConnectionMode(mode);

        // ВЫБОР ПРИМЕНЯЕТСЯ ПРЯМО СЕЙЧАС, а не «когда-нибудь при заливке». Пока перенос в настройки
        // Segnetics Loader делался только внутри заливки, человек не мог узнать, доехал его выбор
        // или нет, — отсюда и тикет «переключатель выполняет декоративную функцию» (19.11.2026).
        // Теперь ответ приходит сразу и той же строкой, что потом увидят журнал и окно подготовки.
        var state = LoaderDialog.ApplyConnectionChoice(_services.Cfg);
        _host.ShowStatus(state.Summary, category: NotificationCategory.SettingsChanged);
    }

    /// <summary>Строка для подсказки списка на карточке: адрес и адаптер видны, не заходя в Настройки —
    /// «Ethernet» без адреса ничего наладчику не говорит.</summary>
    private string ConnectionHintText()
    {
        var parts = new List<string>();
        var ip = _services.Cfg.LoaderPlcIp();
        if (ip.Length > 0) parts.Add($"адрес ПЛК: {ip}");
        var adapter = _services.Cfg.LoaderNetworkAdapter();
        if (adapter.Length > 0)
        {
            // В настройках хранится ID интерфейса, а не имя: ID переживает DHCP и переименование.
            // Человеку ID ничего не говорит, поэтому подсказка показывает имя из текущего списка ОС.
            var name = PlcNetworkAdapterInfo.Find(PlcLinkCheck.AdapterDetails(), adapter)?.Name;
            parts.Add(name is null ? "сохранённый адаптер сейчас недоступен" : $"адаптер: {name}");
        }
        // Что стоит в самом Loader — первой строкой подсказки: подпись «Ethernet» на кнопке
        // означает только наш выбор, а грузит ПЛК всё равно Loader по своим настройкам. Пока эти
        // два ответа не стояли рядом, расхождение замечали уже посреди неудачной заливки.
        var state = LoaderConnectionSettings.StateFor(
            LoaderConnectionSettings.ParseMode(_services.Cfg.LoaderConnectionMode()));
        var tail = parts.Count == 0
            ? "Адрес ПЛК и сетевой адаптер — в Настройки → Лоадер."
            : string.Join(", ", parts) + " (меняются в Настройки → Лоадер)";
        return state.Summary + Environment.NewLine + tail;
    }

    /// <summary>Открывает интерактивную загрузку через Automation API. Готовый LFS имеет приоритет;
    /// при его отсутствии PSL собирается и загружается production-пайплайном Loader, а собранный
    /// файл уезжает в папку версии НА ДИСКЕ (LoaderJob.NetworkFolder) — чтобы следующий наладчик на
    /// другой машине увидел готовый .lfs, а не собирал его заново.
    /// Доступность Automation проверяет сам диалог (LoaderDialog.EnsureAvailable) — до открытия окна.</summary>
    private void OpenLoader(FirmwareCard card)
    {
        if (!FirmwareSandboxGuard.CanDeployToPlc(FirmwareSandboxGuard.Active))
        {
            AppMessageBox.Show("Загрузка в ПЛК из тестовой копии отключена: состояние версии может устареть после создания снимка.", "Тестовая копия", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var result = card.Result;
        // ИСПОЛНЕНИЕ, выбранное на карточке: в ПЛК уходит файл ИМЕННО ЕГО конфигурации. Если её в
        // этой версии нет — базовая сборка, и об этом уже написано на карточке (заливку это не
        // блокирует: устаревшая прошивка опаснее несконфигурированной). Имя задания говорит то же
        // самое, чтобы в журнале заливки (LoaderDiagnostics) осталось, что именно уехало.
        var exec = ExecutionTargetFor(card);
        var suffix = "";
        if (exec.Execution.Length > 0)
            suffix = exec.Configured
                ? $" — исполнение «{exec.Execution}»"
                : $" — исполнение «{exec.Execution}»: конфигурации нет, исходная сборка";

        // Pixel через Segnetics Loader не заливается — его прошивка это проект SMLogix (.psl), его
        // открывают в SMLogix. Кнопки «Загрузить в ПЛК» для Pixel быть не должно (см. FirmwareCard),
        // но если этот путь всё же вызван — не гнать наладчика в лоадер (которого для Pixel нет), а
        // сказать словами и сразу открыть проект в SMLogix.
        if (!ControllerLoadMethod.SupportsLoader(result.Controller))
        {
            AppMessageBox.Show(
                $"Контроллер {result.Controller} не заливается через Segnetics Loader — его прошивка " +
                "это проект SMLogix (.psl). Открываю проект в SMLogix; заливать загрузчиком не нужно.",
                "Загрузка в ПЛК", MessageBoxButton.OK, MessageBoxImage.Information);
            OpenPlc(card);
            return;
        }

        if (!LoaderDialog.EnsureAvailable(Window.GetWindow(this), _services.Cfg)) return;

        // ExecutableHint — выбранный оператором в модерации файл. Он обязателен здесь: в папке версии
        // может лежать пачка прошивок (пожарные шкафы), и «первый найденный .lfs» уезжал в контроллер
        // вместо нужного.
        // VersionRaw обязателен здесь по той же причине, что и подсказка: у ОПЦ номер версии в имя
        // ПАПКИ не входит, и сборки одного шкафа лежат вместе. Без него в ПЛК уезжала соседняя
        // сборка того же шкафа — разбор журнала заливки от 21.12.2026 в VersionFileMatch.
        var files = LoaderFiles.FindDeploymentFiles(VersionLayout.FirmwareFolders(exec.Folders),
            result.ExecutableHint, exec.SkipFolders, result.VersionRaw);
        // ЧТО ИМЕННО УЙДЁТ В ПЛК — решает DeployArtifact, а не «что первым нашлось».
        //
        // Раньше здесь стояло files.LfsPath ?? files.PslPath, то есть предпочтение отдавалось уже
        // собранному .lfs. Для SMH5 это и оказалось причиной окирпичивания: его проект состоит из
        // LFS и ELF, и заливка одного LFS оставляет в контроллере чужую ELF-часть (разбор — в
        // DeployArtifact). Через SMLogix и через сам Loader человек открывал ПРОЕКТ, поэтому там
        // всё работало и без форматирования.
        var choice = DeployArtifact.Pick(files.ZopPath, files.PslPath, files.LfsPath, result.Controller);
        if (!choice.Ok)
        {
            AppMessageBox.Show(
                choice.Problem ?? "Для этой версии не найден файл проекта.",
                "Загрузка в ПЛК",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        // Окно загрузки немодальное: метод возвращается сразу, поиском и карточками можно
        // пользоваться дальше. Итог придёт уведомлением, а «не запускать вторую заливку» держит
        // реестр долгих операций (_services.Operations), а не запертое окно, как раньше.
        LoaderDialog.StartDeploy(Window.GetWindow(this), _services.Cfg, new LoaderJob
        {
            VersionName = $"{result.Name} {result.VersionRaw}".Trim() + suffix,
            VersionCaption = $"{result.Name} {result.DisplayVersion}".Trim() + suffix,
            // Модель контроллера едет вместе с заданием: по ней решается, можно ли вообще предлагать
            // заливку без подготовки ПЛК (SMH5 после такой заливки уходит в вечную перезагрузку).
            ControllerName = result.Controller ?? "",
            EquipmentName = result.Name ?? "",
            SourcePath = choice.Path!,
            NetworkFolder = result.FirmwareDir ?? "",
            LocalFolder = Path.Combine(ConfigService.LocalFw, SanitizeName(result.Name), result.VersionRaw),
        }, _host, _services.Operations, succeeded =>
        {
            if (succeeded) _host.InvalidateSearchResults();
        });
    }

    /// <summary>Копирование — в фоновом потоке, с индикатором внизу окна: папка версии тянется с
    /// сетевой шары и бывает в сотни мегабайт, а раньше на всё это время окно просто замирало.
    ///
    /// async Task, а не async void: обработчик — сама кнопка карточки, и падение внутри async void
    /// ушло бы мимо try/catch прямо в необработанное исключение приложения.</summary>
    /// <summary>«Прошивки здесь ещё нет» — и сразу предложение её принести.
    ///
    /// Раньше сообщение велело «нажмите Скачать» — а кнопки с таким названием нет вообще:
    /// действие зовётся «Обновить локальную копию с диска» и лежит в меню «Ещё». Человек искал
    /// то, чего не существует — тикет коллеги: «непонятное местоположение клавиши "скачать", хотя
    /// эту прошивку я и отгружал». И вторая его половина важна не меньше: тот, кто версию выкладывал,
    /// искренне не понимает, почему её надо «скачивать» — поэтому текст говорит прямо, откуда и куда идёт копия.
    ///
    /// Предлагаем сделать сразу, а не отсылаем в меню: человек уже нажал то, что хотел, и вести его
    /// окольным путём ради того же самого — лишняя работа.</summary>
    private void OfferDownload(HierarchyResult result, string title)
    {
        var reply = AppMessageBox.Show(
            "Файлов этой версии на этом компьютере пока нет — они лежат на сетевом диске." + "\n" +
            "Это нормально и тогда, когда версию выкладывали вы сами: выкладывали из своей папки, а рабочая копия здесь заводится отдельно." + "\n\n" +
            "Принести файлы сейчас?",
            title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (reply == MessageBoxResult.Yes) _ = DownloadFirmwareAsync(result);
    }

    private async Task DownloadFirmwareAsync(HierarchyResult result)
    {
        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(result.FirmwareDir))
        {
            AppMessageBox.Show("Путь к диску или папка прошивки не заданы.", "Скачать", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!Directory.Exists(result.FirmwareDir))
        {
            AppMessageBox.Show($"Папка не найдена на диске:\n{result.FirmwareDir}", "Скачать", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string dst;
        try
        {
            using (_host.BeginBusy($"Скачивание: {result.Name} {result.DisplayVersion}".Trim()))
                dst = await Task.Run(() => FirmwareSync.CopyToLocal(result));
        }
        catch (Exception ex)
        {
            AppMessageBox.Show(ex.Message, "Скачать", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        // Сообщения «Скопировано: …» здесь нет намеренно. Тикет: «Хлам уведомление "скопировано
        // *версия прошивки*" убрать полностью». Сама кнопка на карточке показывает «✓ Скопировано»
        // и этим всё сказано; плашка сверху дублировала её и перекрывала выдачу.

        var dlg = new SyncResultDialog(result, dst) { Owner = Window.GetWindow(this) };
        dlg.ShowDialog();

        PerformSearch();
    }

    private void OpenMap(HierarchyResult result)
    {
        var path = ResolveDocFile(result, ResolvedNetworkDir(result), result.IoMapPath, "Карта ВВ");
        if (path is null)
        {
            AppMessageBox.Show($"Файл карты не найден.\nПуть: {result.IoMapPath}", "Карта in/out", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        TryOpen(path);
    }

    private void OpenModbusMap(HierarchyResult result)
    {
        var path = ResolveDocFile(result, ResolvedNetworkDir(result), result.ModbusMapPath, "Карта Modbus");
        if (path is null)
        {
            AppMessageBox.Show($"Файл карты Modbus не найден.\nПуть: {result.ModbusMapPath}", "Карта modbus", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        TryOpen(path);
    }

    /// <summary>Доп. материалы версии (см. FwAttachment): краткое руководство наладчика, специфика
    /// работы объекта, прошивка ПЛК поставщика. Показываются окном со списком (вид, имя файла,
    /// комментарий, путь) и выбором действия — открыть, показать в папке или перетащить прямо оттуда
    /// в другую программу (см. ExtraFilesDialog: прошивку ПЛК именно кладут перетаскиванием, а не
    /// «открывают»). Окно показывается и для единственного файла: выбор действия нужен и ему.</summary>
    private void OpenExtraFiles(HierarchyResult result)
    {
        var files = _services.Db.GetFwAttachments(result.FwVersionId);
        if (files.Count == 0)
        {
            AppMessageBox.Show("К этой версии доп. материалы не приложены.", "Доп. материалы",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var root = _services.Cfg.RootPath();
        var header = $"{result.Name} {result.DisplayVersion}".Trim()
                     + " — приложенные файлы. Открыть, показать в папке или перетащить в нужную программу.";
        ExtraFilesDialog.Show(Window.GetWindow(this), header,
            files.Select(f => (f, FirmwarePathLocalizer.Localize(f.DiskPath, root))));
    }

    /// <summary>Параметры ПЧ/УПП этого шкафа — и старые файлы, и таблицы.
    ///
    /// Пустой случай больше НЕ ТУПИК. Раньше здесь показывалось «Параметры не найдены, загрузите в
    /// разделе Параметры» — совет, который вёл к кнопке, которой там давно нет: карточка загрузки
    /// скрыта с переходом на таблицы. Отсюда и тикет от 18.11.2026 «непонятно как добавлять новые
    /// параметры для ПЧ к текущим прошивкам». Теперь окно открывается всегда, и завести параметры
    /// можно прямо в нём — кнопкой «Добавить из файла TXT…».</summary>
    private void OpenParams(HierarchyResult result)
    {
        var subtypeLabel = _subtypesById.TryGetValue(result.SubtypeId, out var sub) ? sub.Name : "";
        new CardParamsDialog(_services, _host, result.SubtypeId, subtypeLabel)
        {
            Owner = Window.GetWindow(this),
        }.ShowDialog();
    }

    private void OpenInstructions(HierarchyResult result)
    {
        var interactive = _services.Cfg.InteractiveInstructions();
        // Выключенный формат сохраняет область поиска прежнего ResolveDocFile (вся папка).
        var path = ResolveInstruction(result, interactive ? InstructionStorage.PreviousFolderName : null)
            .PathForViewing(interactive);
        if (path is null)
        {
            AppMessageBox.Show($"Файл инструкций не найден.\nПуть: {result.InstructionsPath}", "Инструкции", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        TryOpen(path);
    }

    // Папка инструкции, правка docx, PDF и печать переехали на страницу «Инструкции»
    // (InstructionQueueView): в карточке они стояли рядом с ежедневными действиями, а нужны автору
    // документа. Сборка PDF из docx там же, тем же PrintableDocActions.EnsurePdfAsync.

    /// <summary>«QR и этикетка» — наклейка со ссылкой на инструкцию. В QR уходит именно PDF, если он
    /// есть: ссылку открывают телефоном, и docx на телефоне бесполезен. Пересборкой PDF из docx тут
    /// НЕ занимаемся (в отличие от «Печать инструкции»): печать этикетки не должна на минуту
    /// подвешивать оператора запуском Word — берём то, что на диске уже лежит.</summary>
    private void ShowInstructionLabel(HierarchyResult result, bool printDirect = false)
    {
        var instructionFolder = InstructionFolder(result, ResolvedNetworkDir(result));
        var doc = InstructionDocResolver.Resolve(result.InstructionsPath, instructionFolder,
            versionRaw: result.VersionRaw);
        // Документа ещё нет — берём заглушку: она лежит ровно по тому пути, по которому потом ляжет
        // настоящая инструкция, поэтому напечатанный сейчас QR не придётся переклеивать
        // (см. InstructionStub).
        //
        // У шкафа, помеченного «инструкции не будет» (рациональные шкафы), ссылка ведёт на ОДНУ общую
        // страницу в корне диска, а не на его собственную папку: своей страницы у него нет и не
        // появится, а обещать «в разработке» на шкафу, где документа не будет никогда, — ровно то
        // враньё, от которого заглушка и должна избавлять.
        var file = doc.Pdf ?? doc.Newest ?? doc.Docx
                   ?? NotPlannedPageFor(result)
                   ?? InstructionStub.ExistingIn(instructionFolder);
        // ⚠️ Номер записи и записанный у версии путь — ТОЛЬКО ради сохранённого QR (бета, см.
        // FirmwareQrCodes): по ним окно находит и обновляет строку в fw_qr_codes, а при отвалившемся
        // сетевом диске (file здесь окажется null) — показывает то, что посчитали заранее. В рабочей
        // версии оба значения окно просто не использует.
        if (printDirect)
            InstructionLabelWindow.PrintDirect(_services, _host, result.Name, result.VersionRaw,
                file, result.FwVersionId, result.InstructionsPath);
        else
            InstructionLabelWindow.ShowFor(Window.GetWindow(this), _services, _host,
                result.Name, result.VersionRaw, file, result.FwVersionId, result.InstructionsPath);
    }

    /// <summary>Одна-на-всех страница «инструкции не будет» — если подтип этой версии так отмечен и
    /// страница на диске действительно лежит. null во всех остальных случаях, включая «отмечен, но
    /// страницы ещё нет»: строить QR на несуществующий файл нельзя, наклейка повела бы в пустоту.
    /// Страница появляется сама при обходе диска и по кнопке «Перезалить всё» на «Хранилище».</summary>
    private string? NotPlannedPageFor(HierarchyResult result)
    {
        try
        {
            if (!_services.Db.SubtypeHasNoInstruction(result.SubtypeId)) return null;
            var path = InstructionStub.SharedNotPlannedPath(_services.Cfg.RootPath());
            return System.IO.File.Exists(path) ? path : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Открытые окна истории по паре подтип/контроллер. Появилось вместе с немодальностью:
    /// пока окно держало программу, «нажали второй раз» было невозможно, а теперь два окна с одним и
    /// тем же списком расходились бы после первой же правки.</summary>
    private readonly Dictionary<(int SubtypeId, int ControllerId), HistoryDialog> _historyWindows = new();

    /// <summary>Жучок на карточке: завести тикет о баге в этой прошивке.
    ///
    /// Прошивка подставляется сама и двумя способами сразу: переносимым sync_id для программы и
    /// подписью для человека — см. FwBugLabel. Пустой sync_id (старая запись, ещё не получившая его) не повод
    /// отказывать в жалобе: останется одна подпись, и этого хватит, чтобы понять, о чём речь.</summary>
    private async Task ReportFwBugAsync(HierarchyResult result, bool remoteHelp)
    {
        var label = FwBugLabel.Build(result.Name, result.DisplayVersion, result.Execution);
        if (FirmwareSandboxGuard.Active)
        {
            try { SandboxTicketBridge.Launch(label, _services.Db.GetFwVersionSyncId(result.FwVersionId)); }
            catch (Exception ex) { AppMessageBox.Show(ex.Message, "Настоящий тикет", MessageBoxButton.OK, MessageBoxImage.Warning); }
            return;
        }
        var role = _services.Cfg.CurrentRole();
        var canGrant = role == TicketVisibility.Naladchik;
        var manualOnly = canGrant || AppSessions.IsAdmin(role);
        var dlg = new FwBugDialog(label, remoteHelp, canGrant || manualOnly, manualApproval: manualOnly) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var syncId = _services.Db.GetFwVersionSyncId(result.FwVersionId);
            var text = remoteHelp || dlg.GrantRemoteAccess ? TicketRemoteAccess.ManualRequestMarker + " " + dlg.TicketText : dlg.TicketText;
            var ticket = TicketSyncService.CreateTicket(_services, TicketType.FwBug, text, dlg.Severity, syncId, label);
            if (dlg.GrantRemoteAccess && !manualOnly)
            {
                try { await _services.RemoteAccess.OpenAsync(ticket); }
                catch (Exception ex)
                {
                    AppMessageBox.Show("Тикет сохранён, но доступ не открыт: " + ex.Message +
                        "\nОткрыть доступ можно позже в карточке тикета.", "Помощь программиста", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            var status = dlg.GrantRemoteAccess ? (manualOnly
                ? " Программист может запросить подключение в течение 30 минут; подтвердите его в RustDesk."
                : " Доступ открыт на 30 минут; закрыть его можно в тикете.") : "";
            AppMessageBox.Show("Тикет сохранён и будет передан при синхронизации." + status,
                remoteHelp ? "Помощь программиста" : "Баг в прошивке", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppMessageBox.Show("Не удалось сохранить тикет: " + ex.Message, "Тикет", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ShowHistory(HierarchyResult result)
    {
        var versions = _services.Db.GetFwVersionsHistory(result.SubtypeId, result.ControllerId);
        // Немодально: из истории качают версию с шары — это сотни мегабайт и минуты, а запирать
        // ради этого поиск незачем. Второе окно по той же паре подтип/контроллер не заводим: в нём
        // был бы тот же список, и правки в одном не видел бы другой.
        if (_historyWindows.TryGetValue((result.SubtypeId, result.ControllerId), out var opened) &&
            opened.IsLoaded)
        {
            opened.ShowLine(versions, result.IsOpc);
            if (opened.WindowState == WindowState.Minimized) opened.WindowState = WindowState.Normal;
            opened.Activate();
            return;
        }

        var dlg = new HistoryDialog(result.Name, versions, _services, result.SubtypeId, result.ControllerId, _host, result.IsOpc)
        {
            Owner = Window.GetWindow(this)
        };
        _historyWindows[(result.SubtypeId, result.ControllerId)] = dlg;
        dlg.Closed += (_, _) =>
        {
            _historyWindows.Remove((result.SubtypeId, result.ControllerId));
            // Откат, удаление и смена контроллера правят каталог — показанная выдача устарела.
            if (dlg.Changed) _host.InvalidateSearchResults();
        };
        dlg.Show();
    }

    /// <summary>Copies just the numeric version stem — since Round 31 (see FirmwareNaming.
    /// BuildFirmwareFilename) that IS the on-disk firmware filename; the group/subtype/controller
    /// prefix this used to also copy (e.g. "НГР-КПЧ_SMH5_2.1.042...") was the OLD naming convention,
    /// dropped when the filename was simplified — copying it here was stale and no longer matched
    /// what's actually on disk. ToUpperInvariant matches BuildFirmwareFilename's own casing (moot in
    /// practice since VersionRaw is purely digits/dots/underscore, but kept for consistency/safety).</summary>
    /// <summary>«Копировать» на карточке. У ОПЦ копируется номер С МЕТКАМИ заявки и заводского
    /// номера — ровно то имя, под которым файл лежит на диске (FirmwareNaming.CopyableVersionName):
    /// «в копировании версии не отображается номер заявки и SN, а для ОПЦ при загрузке мы специально
    /// сделали написание файла, и копироваться должно с ним». Голый номер у разовой сборки
    /// бесполезен — он одинаков у всей линейки, и по нему нужный файл не найти.</summary>
    private void CopyName(HierarchyResult result)
    {
        var text = FirmwareNaming.CardCopyText(result.SourceName, result.Name, result.VersionRaw,
            result.IsOpc, result.RequestNum, result.CabinetSn);
        // Пустой текст отклика — сознательно: кнопка сама становится «✓ Скопировано»,
        // см. ClipboardSafe.TrySetTextWithNote и тикет про «хлам уведомление».
        if (!ClipboardSafe.TrySetTextWithNote(text, this, _host, ""))
            _host.ShowStatus("Буфер обмена занят другим приложением — попробуйте ещё раз");
    }

    private static void TryOpen(string path) => PrintableDocActions.Open(path);
}
