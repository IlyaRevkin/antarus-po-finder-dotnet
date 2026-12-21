using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

/// <summary>Что именно есть у этой конкретной записи — считает SearchView (он один знает про диск,
/// локальный кэш и БД), карточка только рисует. Отдельным типом, а не десятком bool-аргументов:
/// параметров стало столько, что позиционный вызов перестал читаться.</summary>
public sealed record FirmwareCardFlags
{
    /// <summary>Локально лежит ИМЕННО эта версия.</summary>
    public bool HasLocal { get; init; }

    /// <summary>Локально лежит хоть какая-то версия этой прошивки (тогда речь про обновление, а не
    /// про первую загрузку — влияет только на текст статуса).</summary>
    public bool HasAnyLocal { get; init; }

    public bool HasParams { get; init; }
    public bool HasHmi { get; init; }

    /// <summary>Есть РЕАЛЬНЫЙ файл карты ВВ / инструкции / карты Modbus — проверено обходом диска, а не
    /// просто заполненным путём в БД (тот мог указывать на версию, где файла уже нет — отсюда была
    /// жалоба «кнопка есть, а открывать нечего»). Считается в фоне (SearchView.ScanVersionFolder): до
    /// конца обхода все три false, пункты появляются в «Ещё» по мере готовности. Открывается всегда
    /// самый свежий файл в общей папке документа, а не путь конкретной версии.</summary>
    public bool HasIoMap { get; init; }
    public bool HasInstructions { get; init; }
    public bool HasModbus { get; init; }

    /// <summary>⚠️ ТОЛЬКО БЕТА. У этой версии есть сохранённый QR-код (таблица <c>fw_qr_codes</c>, см.
    /// FirmwareQrCodes). В отличие от трёх признаков выше, этот берётся из БАЗЫ, а не обходом диска, —
    /// и именно в этом его смысл: когда сетевой диск отвалился, обход не находит ничего, и кнопка
    /// «QR инструкции» исчезала с карточки целиком. Ссылка же от доступности диска не зависит: её
    /// посчитали заранее, и напечатать наклейку можно хоть на объекте без сети.</summary>
    public bool HasStoredQr { get; init; }

    /// <summary>Личный выбор вида кнопки: значок экономит место, текст поясняет назначение.</summary>
    public bool QrInstructionIconOnly { get; init; } = true;

    /// <summary>У инструкции есть исходный документ Word (.docx/.doc) — можно предложить «Редактировать
    /// инструкцию». Считается тем же обходом, что и HasInstructions (см. SearchView.ResolveInstruction).</summary>
    public bool HasInstructionDocx { get; init; }

    /// <summary>Инструкцию есть чем печатать — готовый PDF рядом ЛИБО docx, из которого PDF соберётся по
    /// первому требованию (см. DocxToPdfConverter). От этого зависят пункты «…для печати (PDF)» и «Печать».</summary>
    public bool HasInstructionPrintable { get; init; }

    /// <summary>Показывать просмотр инструкции также рядом с отдельными действиями печати PDF.</summary>
    public bool PreferInteractiveInstructions { get; init; }

    /// <summary>Рядом с PDF в папке инструкции лежит интерактивный HTML. Считается тем же обходом
    /// диска, что и остальные признаки (см. SearchView.ScanVersionFolder).</summary>
    public bool HasInstructionHtml { get; init; }

    /// <summary>В папке инструкции лежит заглушка «Инструкция в разработке» (см. InstructionStub).
    /// Документом она не считается НИГДЕ, кроме одного места — наклейки с QR: заглушка лежит ровно
    /// по тому пути, по которому потом ляжет настоящий документ, поэтому наклейку можно печатать и
    /// клеить на шкаф уже сейчас, а ссылка начнёт открывать документ сама, когда его допишут.</summary>
    public bool HasInstructionStub { get; init; }

    /// <summary>Расширение файла, который реально откроет «Открыть прошивку ПЛК» — считает
    /// PlcOpenResolver при обходе диска, тот же резолвер и открывает. Пишется на кнопке в скобках для
    /// ЛЮБОГО проекта, не только .psl/.lfs. null — обход ещё не дошёл до этой карточки, откроется
    /// папка либо файл без расширения: тогда кнопка без скобок, пустые скобки хуже.</summary>
    public string? PlcOpenExtension { get; init; }

    /// <summary>То же самое для кнопки «Открыть HMI проект» — расширение файла панели, который реально
    /// откроется (считает HmiOpenResolver при обходе диска). null — обход не дошёл, панели нет, или
    /// откроется папка проекта: тогда кнопка без расширения.</summary>
    public string? HmiOpenExtension { get; init; }

    /// <summary>Доступен Automation-компонент Segnetics Loader. Кнопка загрузки остаётся видимой и
    /// при его отсутствии, чтобы по нажатию показать оператору точную причину.</summary>
    public bool LoaderConnected { get; init; }

    /// <summary>Нашёлся .lfs / .psl.</summary>
    public bool HasLfs { get; init; }
    public bool HasPsl { get; init; }

    /// <summary>Резолвер нашёл реальный файл ПЛК этой версии, включая проекты других производителей.
    /// Пустая папка, путь из БД и ещё не завершённый обход этого признака не дают.</summary>
    public bool HasPlcFile { get; init; }

    /// <summary>Бывают ли у этой версии .psl/.lfs вообще (SegneticsProject.IsRelevant). У шкафа на
    /// KINCO их не бывает, и «LFS —» там означало бы потерянный файл вместо «не про эту версию».</summary>
    public bool IsSegnetics { get; init; }

    /// <summary>Заливается ли контроллер через Segnetics Loader (сборкой/заливкой .lfs) —
    /// ControllerLoadMethod.SupportsLoader. Только у SMH; у Pixel (тоже Segnetics, тоже с .psl)
    /// загрузчика нет — его прошивка открывается проектом .psl в SMLogix. От этого зависит, показывать
    /// ли «Загрузить в ПЛК» вместо «Открыть прошивку ПЛК» и строку «LFS ✓/—».</summary>
    public bool SupportsLoader { get; init; }

    /// <summary>Обход диска (LFS/PSL/HMI/карта) ещё идёт — карточка уже нарисована, но про файлы
    /// рядом с версией пока ничего не известно. Нужен, чтобы «нет LFS» не показывалось секунду как
    /// факт, пока сетевую папку ещё читают (см. SearchView.ScanDiskFlagsAsync).</summary>
    public bool DiskScanPending { get; init; }

    /// <summary>Сколько доп. материалов приложено к версии — краткое руководство, специфика работы,
    /// прошивка ПЛК поставщика и т.п. (см. FwAttachment). Число, а не bool: «доп. материалы ✓ (3)»
    /// сразу говорит, есть ли смысл открывать список. Считается дешёвым запросом в SQLite вместе с
    /// остальными флагами карточки, обхода диска не требует.</summary>
    public int ExtraFilesCount { get; init; }

    public bool CanEditTags { get; init; }

    /// <summary>Включена ли автосинхронизация локальной копии (Настройки → Общие). От неё зависит
    /// только начальный текст статуса — пункт ручной синхронизации в меню есть всегда.</summary>
    public bool AutoSync { get; init; }

    /// <summary>Папку версии на диске не нашли (и локальной копии нет). Раньше такую карточку молча
    /// УБИРАЛИ с экрана («найдено 0, скрыто отсутствующих на диске»), из-за чего реальная прошивка
    /// «пропадала» из выдачи, стоило переименовать hw/папку на диске или назвать её нестандартно —
    /// любой промах определения присутствия молча прятал живой результат. Теперь карточку не прячем,
    /// а помечаем: спрятать реальную прошивку хуже, чем показать её с честным предупреждением, что
    /// файлов для открытия по сохранённому пути может не быть. Считается фоновым обходом
    /// (SearchView.ScanDiskFlagsAsync), поэтому до конца обхода всегда false.</summary>
    public bool DiskMissing { get; init; }

    /// <summary>Как эта машина подключается к ПЛК прямо сейчас — "" (как выбрано в самом Loader),
    /// "usb" или "ethernet" (ConfigService.LoaderConnectionMode). Показывается списком рядом с
    /// кнопкой загрузки: наладчик переключает USB/Ethernet на каждом шкафу, и ходить за этим в
    /// Настройки — ровно то, на что он и пожаловался.</summary>
    public string ConnectionMode { get; init; } = "";

    /// <summary>Расшифровка выбора для подсказки списка: адрес ПЛК и сетевой адаптер, если заданы.
    /// Пусто — показывается только общее пояснение.</summary>
    public string ConnectionHint { get; init; } = "";

    /// <summary>Правки этой прошивки (теги/описание/типы пуска) ещё лежат в накопителе синхры и не
    /// уехали на общий диск — коллеги их пока не видят. Машинно-локальный признак: истинен только на
    /// той машине, где правку сделали, и только пока «Отправить всё» не унесло накопитель на диск
    /// (см. Database.GetPendingSubjectKeys, SearchView заполняет по FwVersionId). Ровно ответ на
    /// вопрос оператора «а этот тег уже синхронизирован или нет».</summary>
    public bool TagsPending { get; init; }

    /// <summary>СПРАВОЧНИК ИСПОЛНЕНИЙ ЭТОГО ШКАФА (Database.GetSubtypeExecutions) — то, из чего
    /// состоит выбор на карточке. Пусто — у шкафа исполнений нет, и карточка выглядит в точности
    /// как до этой задачи.
    ///
    /// Именно справочник, а не то, какие папки лежат в версии: наладчик обязан увидеть своё
    /// исполнение, даже когда конфигурации под него в свежей версии не собрали, — иначе он решит,
    /// что ищет не там, и уйдёт в прошлую версию за устаревшей прошивкой
    /// (docs/firmware-executions.md).</summary>
    public IReadOnlyList<string> Executions { get; init; } = Array.Empty<string>();

    /// <summary>Какие из них в ЭТОЙ версии реально собраны — считается фоновым обходом диска
    /// (SearchView.ScanVersionFolder), поэтому до его конца список пуст и карточка честно пишет,
    /// что конфигурации нет: обход договорит.</summary>
    public IReadOnlyList<string> BuiltExecutions { get; init; } = Array.Empty<string>();

    /// <summary>Этой роли можно заменить файл прошивки в версии на сервере (см.
    /// FirmwareFileReplace.CanReplace). Отдельно от CanEditTags: правка тегов — это про то, как
    /// прошивку НАЙТИ, а замена — про то, что уедет в шкаф.</summary>
    public bool CanReplaceFirmware { get; init; }

    /// <summary>«Кто и когда в последний раз заменил файл прошивки вручную» — строка, прочитанная
    /// фоновым обходом из CHANGELOG.md папки версии (FirmwareFileReplace.LastReplacementNote).
    /// Пусто — замен не было либо обход ещё не дошёл.</summary>
    public string ReplacementNote { get; init; } = "";
}

/// <summary>One search-result card. Кнопок стало слишком много для одного ряда, поэтому основными
/// остались только те, ради которых карточку открывают (открыть ПЛК/HMI, параметры, инструкции,
/// загрузка в контроллер), а остальное убрано в меню «Ещё» — см. Configure.</summary>
public partial class FirmwareCard : UserControl
{
    public HierarchyResult Result { get; private set; } = null!;

    public event EventHandler? OpenFolderRequested;
    /// <summary>Открыть папку версии ИМЕННО на сетевом диске (не локальную копию) — чтобы наладчик мог
    /// вручную почистить лишние файлы (напр. несколько .lfs в одной папке), которые правит модерация.</summary>
    public event EventHandler? OpenServerFolderRequested;
    /// <summary>Открыть прошивку ПЛК / HMI-проект. Какой именно файл открывается — решает SearchView
    /// (подсказка исполняемого файла у записи, отдельная папка HMI-проекта, старый детект по
    /// расширениям); карточка про эти варианты не знает и рисует по одной кнопке на каждый.</summary>
    public event EventHandler? OpenPlcRequested;
    public event EventHandler? OpenHmiRequested;
    public event EventHandler? OpenLfsRequested;
    public event EventHandler? OpenPslRequested;
    /// <summary>Ручная синхронизация локальной копии с диском — раньше была основной кнопкой
    /// «Синхронизировать»/«Обновить», теперь запасной вариант в меню (обычно копия подтягивается
    /// сама, см. SearchView.AutoSyncMissing).</summary>
    public event EventHandler? DownloadRequested;
    public event EventHandler? LoaderRequested;
    public event EventHandler? PlcLinkCheckRequested;

    private bool _plcLinkCheckRunning;
    private Button? _plcLinkCheckButton;

    /// <summary>Состояние остаётся на карточке при досмотре диска и повторном Configure.</summary>
    public void ShowPlcLinkCheck(string text, bool running)
    {
        _plcLinkCheckRunning = running;
        PlcLinkResultText.Text = text;
        PlcLinkResultText.Visibility = Visibility.Visible;
        if (_plcLinkCheckButton is not null) _plcLinkCheckButton.IsEnabled = !running;
    }

    /// <summary>Наладчик переключил способ подключения к ПЛК прямо на карточке (значение — "",
    /// "usb" или "ethernet"). Сохраняет выбор SearchView: карточка про настройки не знает.</summary>
    public event EventHandler<string>? ConnectionModeChangeRequested;
    public event EventHandler? MapRequested;
    public event EventHandler? ModbusMapRequested;
    public event EventHandler? ParamsRequested;
    /// <summary>Открыть инструкцию как есть — запасной вариант для легаси-файла, у которого нет ни docx,
    /// ни pdf (открывается самый свежий файл папки).</summary>
    public event EventHandler? InstructionsRequested;
    public event EventHandler? OpenInstructionFolderRequested;
    /// <summary>Открыть исходный docx для правки. После сохранения PDF пересоберётся при следующем
    /// открытии «для печати»/«Печать» — см. SearchView.EnsureInstructionPdfAsync.</summary>
    public event EventHandler? EditInstructionRequested;
    /// <summary>Открыть PDF инструкции (собрать из docx, если тот правили).</summary>
    public event EventHandler? OpenInstructionPdfRequested;
    /// <summary>Отправить PDF инструкции на принтер по умолчанию.</summary>
    public event EventHandler? PrintInstructionRequested;
    /// <summary>Показать окно «QR и этикетка» — наклейка со ссылкой на инструкцию этой версии.
    /// Печатается на принтер этикеток из Настройки → Печать, а не на общий принтер документов.</summary>
    public event EventHandler? InstructionLabelRequested;
    /// <summary>Сразу отправить этикетку с QR инструкции на настроенный принтер.</summary>
    public event EventHandler? PrintInstructionLabelRequested;
    /// <summary>Показать доп. материалы версии — файлы, которые не укладываются ни в карту, ни в
    /// инструкцию (краткое руководство для наладчика, специфика работы объекта, прошивка ПЛК
    /// поставщика). Что именно с ними делать, решает SearchView: один файл открывается сразу,
    /// несколько — выбором из списка с комментариями.</summary>
    public event EventHandler? ExtraFilesRequested;
    public event EventHandler? HistoryRequested;
    public event EventHandler<string>? CurrentVersionRequested;

    private void CurrentVersion_Click(object sender, RoutedEventArgs e)
    {
        if (Result.NumberMatch?.CurrentVersion is { } version)
            CurrentVersionRequested?.Invoke(this, version);
    }
    /// <summary>Завести тикет о баге В ЭТОЙ ПРОШИВКЕ — жучок на карточке.
    ///
    /// На виду, а не в меню «Ещё», намеренно: баг находят на объекте, руки заняты, и если о нём не
    /// сообщить в ту же минуту, не сообщат вовсе. До этого про баги рассказывали словами мимо программы,
    /// и программист узнавал о них последним.</summary>
    public event EventHandler? FwBugRequested;
    public event EventHandler? CopyNameRequested;

    /// <summary>Кнопка «Теги» — короткий редактор ТОЛЬКО тегов (EditFwTagsDialog).</summary>
    public event EventHandler? TagsEditRequested;

    /// <summary>Пункт «Модерация прошивки» в меню «Ещё» — полное окно (EditFirmwareDialog): описание,
    /// типы пуска, подтипы, доп. файлы. Отдельным событием от TagsEditRequested, а не одним на двоих:
    /// это теперь РАЗНЫЕ окна, и общее событие означало бы, что короткий редактор тегов открывает
    /// модерацию — ровно то, от чего уходим.</summary>
    public event EventHandler? ModerationRequested;

    /// <summary>Сколько самых коротких тегов показывать на карточке до сворачивания в «показать все».
    /// Небольшое число: смысл — уместить теги в одну-две строки, а не занимать полкарточки списком
    /// названий шкафов, которым подходит одна прошивка.</summary>
    private const int TagsCollapseAfter = 3;

    /// <summary>Полный набор тегов текущей записи — для окна «показать все теги» (TagsView показывает
    /// свёрнутый ряд).</summary>
    private IReadOnlyList<string> _allTags = Array.Empty<string>();

    private readonly ConfigService? _config;
    private FirmwareCardFlags? _lastFlags;
    private bool _compact;
    private Action? _testPreviewVersions;
    private string _testPreviewButtonText = "";
    public bool IsTestPreview => _testPreviewVersions is not null;
    private readonly int _syncStatusIndex;

    public FirmwareCard() : this(null) { }

    public FirmwareCard(ConfigService? config)
    {
        InitializeComponent();
        _config = config;
        _syncStatusIndex = CardContent.Children.IndexOf(SyncStatusLabel);
        MorePopup.Opened += MorePopup_Opened;
        MorePopup.Closed += MorePopup_Closed;
        ConnectionPopup.Closed += (_, _) => _connectionClosedAt = DateTime.UtcNow;
        Loaded += (_, _) =>
        {
            if (_config is null) return;
            _config.DesignExperimentChanged -= OnDesignExperimentChanged;
            _config.DesignExperimentChanged += OnDesignExperimentChanged;
            RefreshDesign();
        };
        Unloaded += (_, _) =>
        {
            if (_config is not null) _config.DesignExperimentChanged -= OnDesignExperimentChanged;
        };
        // Подписка один раз в конструкторе, а не в Configure: Configure зовётся несколько раз на одну
        // карточку (первая отрисовка + досмотр диска), и подписка там копила бы обработчики.
        TagsView.ShowAllRequested += (_, _) => ShowAllTags();
    }

    private void OnDesignExperimentChanged(object? sender, DesignExperimentChangedEventArgs e)
    {
        if (e.Experiment != DesignExperiments.FirmwareCard.CompactLayout) return;
        if (Dispatcher.CheckAccess()) RefreshDesign();
        else Dispatcher.InvokeAsync(RefreshDesign);
    }

    private void RefreshDesign()
    {
        if (_lastFlags is null || _compact == (_config?.UseDesignExperiment(DesignExperiments.FirmwareCard.CompactLayout) == true)) return;
        if (_testPreviewVersions is not null)
        {
            ConfigureTestPreview(Result, _testPreviewButtonText, _testPreviewVersions);
            return;
        }
        // Режим мог поменяться через другую карточку после последнего обхода диска.
        Configure(Result, _lastFlags with { ConnectionMode = _connectionMode });
    }

    // ── Исполнение ───────────────────────────────────────────────────────────────────────────────

    /// <summary>Что выбрано в списке исполнений — пусто значит «исходная сборка». Поле живёт у
    /// карточки, а не у выдачи, по той же причине, что и остальное её состояние: Configure зовётся
    /// на одну карточку несколько раз (первая отрисовка и потом досмотр диска), и выбор человека
    /// обязан эти перерисовки пережить.</summary>
    public string SelectedExecution { get; private set; } = "";

    /// <summary>Решение «что отдать по этому выбору» целиком, вместе с текстом предупреждения.
    /// Выдача берёт отсюда, а не пересчитывает заново: разойдись написанное на карточке с тем, что
    /// уезжает в контроллер, — и подпись перестанет что-либо гарантировать.</summary>
    public FirmwareExecutionPick ExecutionPick { get; private set; } = FirmwareExecutionPick.Base;

    /// <summary>Человек сменил исполнение. Выдаче нужно, чтобы пересчитать то, что зависит от
    /// выбранного файла.</summary>
    public event EventHandler? ExecutionChanged;

    /// <summary>«Положить конфигурацию этого исполнения в эту версию» — пункт меню «Ещё».</summary>
    public event EventHandler? ExecutionBuildRequested;

    /// <summary>«Заменить файл прошивки…» — наладчик пересобрал .lfs руками и кладёт его вместо
    /// того, что лежит на сервере (тикет Киселёва от 11.11.2026). Делает замену SearchView: карточка
    /// про сетевой диск и права не знает.</summary>
    public event EventHandler? ReplaceFirmwareRequested;

    private IReadOnlyList<string> _builtExecutions = Array.Empty<string>();
    private bool _fillingExecutions;

    /// <summary>Список исполнений шкафа и честная пометка под ним. Показывается только в бете и
    /// только у шкафов, где исполнения заведены: остальные карточки остаются прежними до пикселя.</summary>
    private void ShowExecutions(FirmwareCardFlags flags)
    {
        _builtExecutions = flags.BuiltExecutions;
        var show = AppIdentity.IsBeta && flags.Executions.Count > 0;
        ExecutionPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            SelectedExecution = "";
            ExecutionPick = FirmwareExecutionPick.Base;
            ExecutionWarningLabel.Visibility = Visibility.Collapsed;
            return;
        }

        _executionChoices = flags.Executions;
        var choices = FirmwareExecutionPick.Choices(flags.Executions);
        // Флаг на время заполнения: присваивание ItemsSource/SelectedIndex поднимает
        // SelectionChanged, и без него перерисовка карточки выглядела бы как выбор человека —
        // событие ExecutionChanged улетало бы в выдачу на каждый досмотр диска.
        _fillingExecutions = true;
        ExecutionCombo.ItemsSource = choices
            .Select(x => x.Length == 0 ? FwExecution.MainDisplayName : x)
            .ToList();
        var at = -1;
        for (var i = 0; i < choices.Count; i++)
            if (string.Equals(choices[i], SelectedExecution, StringComparison.OrdinalIgnoreCase)) { at = i; break; }
        ExecutionCombo.SelectedIndex = at < 0 ? 0 : at;
        _fillingExecutions = false;

        SelectedExecution = at < 0 ? "" : choices[at];
        UpdateExecutionWarning();
    }

    private void UpdateExecutionWarning()
    {
        ExecutionPick = FirmwareExecutionPick.Pick(SelectedExecution, _builtExecutions);
        ExecutionWarningLabel.Text = ExecutionPick.Warning;
        ExecutionWarningLabel.Visibility = ExecutionPick.Warning.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void Execution_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        if (_fillingExecutions) return;
        var choices = FirmwareExecutionPick.Choices(_executionChoices);
        var at = ExecutionCombo.SelectedIndex;
        SelectedExecution = at > 0 && at < choices.Count ? choices[at] : "";
        UpdateExecutionWarning();
        ExecutionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Справочник шкафа, по которому построен список, — чтобы обработчик выбора знал,
    /// какому пункту соответствует индекс. В ItemsSource лежат ПОДПИСИ (у исходной сборки это
    /// «основное»), а не сами значения, и восстанавливать значение из подписи было бы угадыванием.</summary>
    private IReadOnlyList<string> _executionChoices = Array.Empty<string>();

    private void ShowAllTags()
    {
        if (_allTags.Count == 0) return;
        var list = string.Join("\n", _allTags.Select(t => "•  " + t));
        AppMessageBox.Show(list, $"Теги — {Result.Name} {Result.DisplayVersion}".Trim(),
            MessageBoxButton.OK, MessageBoxImage.None);
    }

    public void Configure(HierarchyResult result, FirmwareCardFlags flags)
    {
        Result = result;
        // Pixel первого поколения не поддерживает встроенный Loader, даже если пришёл старый флаг.
        var controller = result.Controller?.Trim();
        if (!string.IsNullOrEmpty(controller) && controller.StartsWith("PIXEL", StringComparison.OrdinalIgnoreCase)
            && !AntarusPoFinder.Core.Loader.ControllerLoadMethod.SupportsLoader(controller))
            flags = flags with { SupportsLoader = false };
        var wasCompact = _compact;
        _compact = _config?.UseDesignExperiment(DesignExperiments.FirmwareCard.CompactLayout) == true;
        // Фоновый обход может вернуть старые flags уже после выбора USB/Ethernet человеком.
        if (_compact && _lastFlags is not null) flags = flags with { ConnectionMode = _connectionMode };
        _lastFlags = flags;
        if (wasCompact != _compact)
        {
            MorePopup.IsOpen = false;
            ConnectionPopup.IsOpen = false;
            InfoPopup.IsOpen = false;
        }
        ApplyCardLayout(result, flags);

        var match = result.NumberMatch;
        var status = match?.Status ?? (result.IsRolledBack ? FwHistoryStatus.RolledBack : null);
        NameLabel.Text = status is null || result.IsOnModeration ? result.Name : $"{status} · {result.Name}";
        CurrentVersionNumber.Text = match?.CurrentVersion is { } current && current == result.VersionRaw
            ? result.DisplayVersion : match?.CurrentVersion ?? "";
        CurrentVersionLine.Visibility = match?.CurrentVersion is not null && !FwHistoryStatus.IsCurrent(match.Status)
            ? Visibility.Visible : Visibility.Collapsed;
        NoCurrentVersion.Visibility = match is { CurrentVersion: null } ? Visibility.Visible : Visibility.Collapsed;
        ShowMotif(result);
        // НОМЕР ВЕРСИИ У ОПЦ ПОКАЗЫВАЕТСЯ С МЕТКАМИ заявки и заводского номера — «2.1.0004.0002_(47137)»,
        // а не «2.1.0004.0002». Это ровно то, что уезжает в буфер по «Копировать», и показывать здесь
        // другое было бы обманом: человек видит одно, вставляет другое. Жалоба дословно: «условно
        // 2.1.0004.0002 отображается, а должно быть 2.1.0004.0002_(47137)».
        //
        // Голый номер у разовой сборки не опознаёт ничего: он одинаков у всей линейки, и файла с таким
        // именем на диске нет — там имя с метками (FirmwareNaming.BuildFirmwareFilename).
        var versionText = result.DisplayVersion;

        VersionLabel.Text = versionText;
        // Длинный номер с датой и метками в Auto-колонке вытесняет название шкафа.
        var separateLine = result.IsOpc && versionText.Length > 30;
        Grid.SetRow(VersionLabel, separateLine ? 1 : 0);
        Grid.SetColumn(VersionLabel, separateLine ? 0 : 3);
        Grid.SetColumnSpan(VersionLabel, separateLine ? 6 : 1);
        VersionLabel.Margin = separateLine ? new Thickness(0, 3, 0, 0) : new Thickness(8, 0, 0, 0);
        VersionLabel.TextWrapping = separateLine ? TextWrapping.Wrap : TextWrapping.NoWrap;
        ModerationPanel.Visibility = result.IsOnModeration || result.ModerationVersions.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        ModerationVersionsLabel.Text = string.Join("\n", result.ModerationVersions.Select(v => $"на модерации: v{v}"));
        ModerationVersionsLabel.Visibility = result.ModerationVersions.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        VersionLabel.ToolTip =
            (result.IsOpc ? versionText + "\n" : "") +
            (result.IsOpc
                ? "Номер версии с метками шкафа: _(номер заявки) и _SN(заводской номер) — ровно так назван файл этой прошивки на диске.\n\n"
                : "") +
            "Формат версии: eq_prefix.sub_prefix.hw.sw.ГГГГММДД_ЧЧММ\n" +
            ".PSL — исходный проект, .LFS — скомпилированный файл";

        // Сама строка собирается в Core (FwCardMeta): что человек прочтёт первым и какими словами —
        // решение, а не оформление, и проверять его глазами каждый раз мы уже пробовали.
        var uploadDate = result.UploadDate?.ToString("dd.MM.yyyy") ?? "";

        // Строка под названием короткая, а остальное уезжает под значок «i» (см. разметку,
        // FwCardMeta.ShortLine и FillInfoPopup). FwCardMeta.Line, собиравшая прежнюю длинную
        // строку, осталась в Core со своими тестами — карточка её больше не зовёт.
        MetaLabel.Text = FwCardMeta.ShortLine(result.Execution, result.ConfigName, _compact ? "" : uploadDate);
        // Пустая строка — не повод держать пустое место под ней.
        MetaLabel.Visibility = string.IsNullOrWhiteSpace(MetaLabel.Text) ? Visibility.Collapsed : Visibility.Visible;

        // Номера ОПЦ — своей строкой, выше общей (см. FwCardMeta.OpcLine и разметку).
        var opcNumbers = result.IsOpc ? FwCardMeta.OpcLine(result.RequestNum, result.CabinetSn) : "";
        OpcNumbersLabel.Text = opcNumbers;
        OpcNumbersLabel.Visibility = opcNumbers.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        OpcNumbersLabel.ToolTip = opcNumbers.Length == 0
            ? null
            : "Шкаф, под который собрана эта прошивка. По этим же номерам она и ищется.";

        OpcBadge.Visibility = result.IsOpc ? Visibility.Visible : Visibility.Collapsed;
        OpcBadge.ToolTip = result.IsOpc
            ? "Разовая прошивка под конкретный шкаф, а не версия линейки: она никого не заменяет и " +
              "другому шкафу не подходит. Искать её удобнее по номеру заявки или заводскому номеру шкафа."
            : null;
        // Подсказка объясняет обе пометки — они про разное, и путать их нельзя: исполнение это
        // ОТДЕЛЬНАЯ прошивка своей линейки (свои файлы, свой номер), а конфигурация — вариант ОДНОЙ
        // и той же прошивки, где отличаются только теги.
        var tips = new List<string>();
        if (!string.IsNullOrEmpty(result.Execution))
            tips.Add($"Исполнение «{result.Execution}» — отдельная линейка прошивок этого шкафа: она не заменяет соседние и считается текущей сама по себе.");
        if (!string.IsNullOrEmpty(result.ConfigName))
            tips.Add($"Вариант прошивки {result.DisplayVersion} под эту комплектацию шкафа: файлы и номер версии те же, отличается набор тегов.");
        MetaLabel.ToolTip = tips.Count == 0 ? null : string.Join("\n\n", tips);

        // Read-only display here — editing tags (and description/launch types together) happens
        // through the single "Теги" button below, not inline, to avoid two competing tag editors
        // on the same card.
        var tags = TagString.Parse(result.Tags);
        _allTags = tags;
        // Свёрнуто: у прошивки, подходящей десятку шкафов, все теги-названия занимали полкарточки.
        // Показываем несколько самых коротких, остальное — за «показать все теги (N)» (см. ShowAllTags).
        // ТЕГИ НА КАРТОЧКЕ НЕ ПОКАЗЫВАЕМ: для них есть кнопка «Теги», а полный набор виден под
        // значком «i». Пилюли занимали в выдаче целую строку на каждой карточке — ровно то, от чего
        // просили избавиться («избавиться от лишних пилюль в карточке»).
        TagsView.Configure(tags, null, readOnly: true, collapseAfter: TagsCollapseAfter);
        // ⚠️ ЗАМЫСЕЛ БЫЛ УБРАТЬ ПИЛЮЛИ С КАРТОЧКИ СОВСЕМ («избавиться от лишних пилюль в
        // карточке»): полный набор тегов виден под значком «i», а для правки есть кнопка «Теги».
        // Но строка, которая их прятала, стояла ПЕРЕД этой и молча ею перезатиралась — то есть в
        // бете пилюли всё это время показывались, и выпускать «как в бете» значит оставить их.
        // Поэтому здесь ровно прежнее поведение: показываем, когда теги есть. Убирать их —
        // отдельное решение Ильи, а не побочный эффект выпуска.
        // Пилюль тегов на карточке НЕТ. Илья дословно: «теги всё ещё отображаются в карточке, а не
        // только в кнопке». Полный набор виден под значком «i», правится кнопкой «Теги» — а в
        // выдаче каждая карточка отдавала им целую строку.
        TagsView.Visibility = Visibility.Collapsed;

        // «Синхронизирован ли этот тег» — правки этой прошивки ещё в накопителе, на диск не ушли
        // (машинно-локально, только у того, кто правил). Скруглённые стрелки + акцент — та же
        // семантика «ждёт отправки», что у пилюли синхры вверху.
        TagsPendingLabel.Visibility = flags.TagsPending ? Visibility.Visible : Visibility.Collapsed;
        if (flags.TagsPending)
            TagsPendingLabel.Text = "⟳ Ваши правки этой прошивки ещё не на диске — коллеги их пока не видят. «Отправить всё» вверху.";

        // Та же строка, что и в шапке: это поле читают рядом с кнопкой «Копировать», и расходиться
        // с тем, что реально копируется, ему нельзя.
        SoftwareNameLabel.Text = "Название в структуре Finder: " + $"{result.Name} {versionText}".Trim();

        var sourceName = result.SourceName ?? "";
        // ИСХОДНОЕ НАЗВАНИЕ ОСТАЁТСЯ ОТДЕЛЬНОЙ СТРОКОЙ, а не прячется под значок «i», — в отличие
        // от автора и прочих подробностей. Причина простая: пока у наладчиков нет доступа к Finder,
        // прошивки заливают за программиста, и единственное, по чему наладчик узнаёт нужную сборку, —
        // это имя, которое ему назвал программист. Прятать ответ на главный вопрос под значок нельзя.
        bool showSource = !string.IsNullOrWhiteSpace(sourceName);
        SourceNameLabel.Visibility = showSource ? Visibility.Visible : Visibility.Collapsed;
        if (showSource)
        {
            SourceNameLabel.Text = $"Исходное название: {sourceName}";
            SourceNameLabel.ToolTip = "Нажмите, чтобы скопировать оба названия одной строкой.";
        }

        // ⚠️ АВТОР ОТДЕЛЬНОЙ СТРОКОЙ НА КАРТОЧКЕ НЕ ПОКАЗЫВАЕТСЯ — он уехал под значок «i»
        // (FillInfoPopup), в отличие от исходного названия выше. Условие оставлено выключенным
        // вместе с самим TextBlock: вернуть строку — правка одного слова.
        var author = result.AuthorName ?? "";
        bool showAuthor = false && !string.IsNullOrWhiteSpace(author);
        AuthorLabel.Visibility = showAuthor ? Visibility.Visible : Visibility.Collapsed;
        if (showAuthor) AuthorLabel.Text = $"Автор: {author}";

        ShowExecutions(flags);

        ShowFilesLine(result, flags);
        // Строка файлов и контроллер уезжают под значок «i»; на карточке их больше нет.
        var filesText = FilesLabel.Text.StartsWith("Файлы: ", StringComparison.Ordinal)
            ? FilesLabel.Text["Файлы: ".Length..]
            : FilesLabel.Text;
        FilesLabel.Visibility = Visibility.Collapsed;
        FillInfoPopup(result, uploadDate, result.Controller ?? "", filesText, string.Join(", ", tags),
            flags.ReplacementNote);

        ActionsPanel.Children.Clear();
        _plcLinkCheckButton = null;
        _connectionArrow = null;
        _connectionHint = flags.ConnectionHint;
        _connectionMode = flags.ConnectionMode;
        MorePanel.Children.Clear();

        // Справочная находка по номеру не должна предлагать загрузку снятой сборки в ПЛК.
        if (match is { ReferenceOnly: true })
        {
            ExecutionPanel.Visibility = Visibility.Collapsed;
            SyncStatusLabel.Visibility = Visibility.Collapsed;
            return;
        }

        // ── Основной ряд ───────────────────────────────────────────────────
        // Один PSL — ещё не опубликованная сборка. Предложение Loader пересобрать его выглядело
        // как наличие готового LFS; поэтому выбор действий теперь проверяется отдельно в Core.
        // Пустая папка не получает кнопку открытия прошивки — открыть папку можно через «Ещё».
        // Дальше — HMI-проект и параметры отдельными кнопками, если есть. Всё прочее (второй файл
        // пары, открыть проект при заливке, папка, документация, история) — в «Ещё».
        var openExt = flags.PlcOpenExtension;
        // «Загрузить в ПЛК» — только там, где контроллер реально грузится Segnetics Loader'ом (SMH).
        // У Pixel загрузчика нет: .psl там открывают в SMLogix, поэтому даже при наличии .psl/.lfs
        // основной кнопкой остаётся «Открыть прошивку ПЛК (.psl)» — она и открывает проект в SMLogix
        // через ассоциацию ОС (см. SearchView.OpenPlc / PlcOpenResolver). Ровно жалоба «на Pixel нет
        // лоадера, а он через лоадер грузить пытается — должен открывать .psl».
        var actions = FirmwareCardActions.Decide(flags.HasLfs, flags.HasPsl, flags.HasPlcFile,
            flags.SupportsLoader, flags.DiskScanPending);
        var showLoad = actions.ShowLoad;

        // Диагностика полезна программисту и наладчику, поэтому доступна всем ролям. Ей не нужны
        // файлы версии или Automation: проверяем сеть даже при пустой папке и во время обхода.
        if (flags.SupportsLoader && !_compact)
        {
            _plcLinkCheckButton = MakeActionButton("Проверить связь с ПЛК",
                (_, _) => PlcLinkCheckRequested?.Invoke(this, EventArgs.Empty));
            _plcLinkCheckButton.IsEnabled = !_plcLinkCheckRunning;
            _plcLinkCheckButton.ToolTip = "Проверить TCP/SSH по адресу и таймауту из настроек Loader. Результат появится на карточке; USB не проверяется.";
            ActionsPanel.Children.Add(_plcLinkCheckButton);
        }

        if (showLoad)
        {
            var loadBtn = MakeActionButton("Загрузить в ПЛК",
                (_, _) => LoaderRequested?.Invoke(this, EventArgs.Empty));
            loadBtn.ToolTip = flags.LoaderConnected
                ? "Загрузить опубликованную сборку через Segnetics Loader"
                : "Segnetics Loader Automation не найден; при нажатии будет показана причина";
            // Разделённая кнопка: режим подключения — её правой половиной, а не отдельным
            // выпадающим списком рядом (MakeConnectionModeBox, который для этого больше не
            // зовётся). Ряд действий на карточке и так тесный.
            ActionsPanel.Children.Add(WithConnectionSplit(loadBtn, flags));
        }
        else if (actions.ShowOpen)
        {
            var plcBtn = MakeActionButton(
                openExt == ".psl" ? "Открыть проект (PSL)"
                    : openExt is null ? "Открыть прошивку ПЛК" : $"Открыть прошивку ПЛК ({openExt})",
                (_, _) => OpenPlcRequested?.Invoke(this, EventArgs.Empty));
            plcBtn.ToolTip = PrimaryOpenTooltip(result, flags, openExt);
            if (_compact) plcBtn.Style = (Style)FindResource("PrimaryButton");
            ActionsPanel.Children.Add(plcBtn);
        }

        // Без опубликованного LFS диагностика и подключение остаются доступны. Это меню,
        // а не обещание загрузки; PSL при наличии открывается своей основной кнопкой.
        if (_compact && flags.SupportsLoader && !showLoad)
        {
            var plcMenu = MakeActionButton("ПЛК ▾", (_, _) => OpenConnectionMenu(_connectionArrow!));
            _connectionArrow = plcMenu;
            ShowConnectionMode(flags.ConnectionMode);
            ActionsPanel.Children.Add(plcMenu);
        }

        if (flags.HasHmi)
        {
            // Панель может быть унаследована от прошлой версии программы ПЛК (её обновляли, HMI —
            // нет, см. FirmwareUploadService). Тогда честнее сразу сказать, от какой именно версии
            // проект, а не делать вид, что он собран вместе с этой.
            var hmiFrom = HmiSourceVersion(result);
            var hmiBtn = MakeActionButton($"Открыть HMI проект{HmiButtonSuffix(flags.HmiOpenExtension, hmiFrom)}",
                (_, _) => OpenHmiRequested?.Invoke(this, EventArgs.Empty));
            var hmiTips = new List<string>();
            if (hmiFrom is not null) hmiTips.Add($"HMI-проект от версии {hmiFrom} — в этой версии панель не обновляли");
            if (!string.IsNullOrEmpty(result.HmiExecutableHint)) hmiTips.Add($"Исполняемый файл: {result.HmiExecutableHint}");
            if (hmiTips.Count > 0) hmiBtn.ToolTip = string.Join("\n", hmiTips);
            ActionsPanel.Children.Add(hmiBtn);
        }

        if (flags.HasParams)
            ActionsPanel.Children.Add(MakeActionButton("Параметры", (_, _) => ParamsRequested?.Invoke(this, EventArgs.Empty)));

        // Наклейка с QR — отдельной кнопкой в основном ряду, а не пунктом в «Ещё». Печатают её у
        // шкафа, по одной на каждый собранный шкаф, и «открыть меню → найти пункт» на каждый шкаф —
        // ровно то «проваливание», от которого надо было избавиться. В меню пункт больше не
        // дублируется: две точки входа в одно окно только путают.
        //
        // Кнопка есть и когда инструкция ещё не написана, а в папке лежит только заглушка: ссылка
        // указывает на тот же файл, которым документ станет позже, поэтому напечатанная сегодня
        // наклейка не устареет (см. FirmwareCardFlags.HasInstructionStub).
        //
        // ⚠️ HasStoredQr (см. его доку): сохранённый код даёт кнопке право на жизнь
        // даже когда обход диска не нашёл ничего, потому что диска сейчас нет. Раньше в этом
        // случае кнопка просто пропадала — вместе с единственным способом напечатать наклейку.
        if (flags.HasInstructions || flags.HasInstructionStub || flags.HasStoredQr)
        {
            var qrBtn = MakeActionButton("QR инструкции",
                (_, _) => InstructionLabelRequested?.Invoke(this, EventArgs.Empty));
            qrBtn.ToolTip = flags.HasInstructions
                ? "Наклейка со ссылкой на инструкцию: предпросмотр, настройка макета и печать"
                : "Инструкция ещё в разработке, но ссылка уже постоянная: наклейку можно печатать — "
                  + "когда документ допишут, тот же QR откроет его";
            // Значок сокращает ряд действий, но не всем понятен без подписи. Поэтому вид выбирают
            // в настройках печати; подсказка и имя для экранного диктора остаются в обоих режимах.
            if (flags.QrInstructionIconOnly)
                MakeIconOnly(qrBtn, "Icon.QrCode");
            ActionsPanel.Children.Add(WithInstructionQrSplit(qrBtn));
        }


        // ОТДЕЛЬНАЯ КНОПКА «ТЕГИ». Тикет: теги правят чаще всего остального, а
        // лежали они за «Ещё» → «Модерация прошивки» — два нажатия и чужое по смыслу название.
        //
        // Открывает КОРОТКИЙ редактор тегов (EditFwTagsDialog), а не окно модерации, как было
        // сначала. Опасение «два редактора начнут затирать правки друг друга» снято устройством
        // короткого: он не читает и не пишет ничего, кроме тегов, и записывает их одним именованным
        // параметром tags: — остальные колонки в UPDATE не попадают вовсе (подробнее — в комментарии
        // к EditFwTagsDialog). Окно модерации при этом никуда не делось: оно по-прежнему в «Ещё» и в
        // разделе «Модерация прошивок».
        if (flags.CanEditTags && !_compact)
        {
            var tagsBtn = MakeActionButton("Теги", (_, _) => TagsEditRequested?.Invoke(this, EventArgs.Empty));
            tagsBtn.ToolTip = "Короткий редактор тегов этой прошивки: добавить, убрать, выбрать из уже заведённых";
            ActionsPanel.Children.Add(tagsBtn);
        }

        // ── Меню «Ещё»: всё остальное, по разделам ────────────────────────
        AddMenuHeader("Файлы версии");
        AddMenuItem("Открыть папку с файлами", () => OpenFolderRequested?.Invoke(this, EventArgs.Empty));
        // Папка на сетевом диске, а не локальная копия — чтобы вручную почистить лишние файлы (напр.
        // несколько .lfs пожарных шкафов в одной папке). Пункт есть, только когда путь на диске
        // записан: у прошивки без папки на сервере открывать нечего.
        if (!string.IsNullOrEmpty(result.FirmwareDir))
            AddMenuItem("Открыть папку на сервере", () => OpenServerFolderRequested?.Invoke(this, EventArgs.Empty),
                "Папка версии на сетевом диске (не локальная копия) — чтобы вручную поправить или удалить лишние файлы");
        // Когда основная кнопка — «Загрузить», «открыть прошивку» остаётся доступной здесь.
        if (showLoad && !_compact)
            AddMenuItem(openExt is null ? "Открыть прошивку ПЛК" : $"Открыть прошивку ПЛК ({openExt})",
                () => OpenPlcRequested?.Invoke(this, EventArgs.Empty),
                "Открыть проект/файл для просмотра, без заливки в контроллер");
        // Второй файл пары Segnetics — тот, что не открывается основной кнопкой. Пункт добавляется,
        // только если файл реально есть (у KINCO и т.п. .lfs/.psl не бывает вовсе).
        if (flags.IsSegnetics)
        {
            if (flags.HasPsl && openExt != ".psl")
                AddMenuItem("Открыть проект (PSL)", () => OpenPslRequested?.Invoke(this, EventArgs.Empty),
                    "Исходный проект SMLogix — открывают, когда нужно править");
            if (flags.HasLfs && openExt != ".lfs" && !(_compact && flags.SupportsLoader))
                AddMenuItem("Открыть прошивку (LFS)", () => OpenLfsRequested?.Invoke(this, EventArgs.Empty),
                    "Скомпилированный файл, который заливается в контроллер");
        }
        // Запасного пункта «Загрузить в ПЛК» в меню нет: при наличии LFS это основная кнопка.
        AddMenuItem("Обновить локальную копию с диска", () => DownloadRequested?.Invoke(this, EventArgs.Empty),
            "Скопировать версию с сетевого диска заново — если автосинхронизация выключена или не удалась");

        // Пункт есть, только когда РЕАЛЬНО есть что открыть (флаг посчитан обходом диска, а не по
        // заполненному пути в БД — раньше кнопка «Карта in/out» висела и при пустой папке, отсюда была
        // жалоба «зачем она, файла же нет»). Клик всегда открывает самый свежий файл документа, а не
        // путь конкретной версии (см. SearchView.OpenMap/OpenInstructions/OpenModbusMap). Раздел целиком
        // пропускается, если показывать нечего — иначе «ДОКУМЕНТАЦИЯ» висела бы пустым заголовком.
        if (flags.HasIoMap || flags.HasModbus || flags.HasInstructions || flags.ExtraFilesCount > 0)
        {
            AddMenuHeader("Документация");
            // Доп. материалы — не файл на диске «где-то рядом», а список записей у самой версии,
            // поэтому обхода диска не ждут: пункт есть сразу, как только записи существуют.
            if (flags.ExtraFilesCount > 0)
                AddMenuItem($"Доп. материалы ({flags.ExtraFilesCount})",
                    () => ExtraFilesRequested?.Invoke(this, EventArgs.Empty),
                    "Руководство наладчика, специфика работы, прошивка ПЛК поставщика и прочее, что приложили к этой версии");
            if (flags.HasIoMap)
                AddMenuItem("Карта in/out", () => MapRequested?.Invoke(this, EventArgs.Empty),
                    "Открывается самый свежий файл карты ВВ");
            if (flags.HasModbus)
                AddMenuItem("Карта modbus", () => ModbusMapRequested?.Invoke(this, EventArgs.Empty),
                    "Открывается самый свежий файл карты Modbus");
            if (flags.HasInstructions)
                AddInstructionItems(flags);
        }

        AddMenuHeader("Версия");
        AddMenuItem("История версий", () => HistoryRequested?.Invoke(this, EventArgs.Empty));
        if (_compact && flags.CanEditTags)
            AddMenuItem("Изменить теги…", () => TagsEditRequested?.Invoke(this, EventArgs.Empty),
                "Короткий редактор тегов этой прошивки");
        // То же имя, что у страницы сайдбара и её кнопки: обе точки открывают ОДНО окно
        // (EditFirmwareDialog), и два разных названия у одного окна оператора только путали.
        //
        // Пункт есть в ОБЕИХ сборках. В бете его одно время убирали, потому что кнопка «Теги»
        // открывала это же окно и второй вход в него был лишним; теперь «Теги» — короткий редактор
        // только тегов, и модерация обязана остаться доступной там, где была до её появления, иначе
        // в бете стали бы недосягаемы описание, типы пуска и доп. файлы.
        if (flags.CanEditTags)
            AddMenuItem("Модерация прошивки", () => ModerationRequested?.Invoke(this, EventArgs.Empty),
                "Описание, теги, типы пуска, подтипы шкафов, доп. файлы — то же окно, что в разделе «Модерация прошивок»");

        // ЗАМЕНА ФАЙЛА ПРОШИВКИ НА СЕРВЕРЕ. Тикет Киселёва от 11.11.2026: наладчик пересобрал .lfs
        // руками и хочет, чтобы коллеги брали уже исправленный. Пункт в разделе «Версия», а не
        // «Файлы версии», намеренно: это решение о судьбе выпущенной версии, соседнее с модерацией,
        // а не «открыть ещё один файл».
        //
        // Пункта нет у ролей без права (FirmwareFileReplace.CanReplace) и у версии без папки на
        // сетевом диске: заменять там нечего.
        if (flags.CanReplaceFirmware && !string.IsNullOrEmpty(result.FirmwareDir))
            AddMenuItem("Заменить файл прошивки на сервере…",
                () => ReplaceFirmwareRequested?.Invoke(this, EventArgs.Empty),
                "Положить пересобранный вручную LFS вместо того, что лежит в этой версии на диске. "
                + "Номер ПО не меняется, прежний файл сохраняется рядом.");

        // КОНФИГУРАЦИЯ ИСПОЛНЕНИЯ — второй из двух выходов, названных в предупреждении на карточке
        // («создайте конфигурацию, либо уберите исполнение»). Первый — убрать исполнение у шкафа —
        // живёт в иерархии: это решение про шкаф целиком, а не про одну версию.
        //
        // Прав модерации требуем те же, что и на правку прошивки: положить конфигурацию — значит
        // решить, что уедет в контроллер.
        if (AppIdentity.IsBeta && flags.CanEditTags && flags.Executions.Count > 0)
            AddMenuItem(
                SelectedExecution.Length == 0
                    ? "Конфигурация исполнения…"
                    : $"Конфигурация исполнения «{SelectedExecution}»…",
                () => ExecutionBuildRequested?.Invoke(this, EventArgs.Empty),
                "Положить готовый файл конфигурации в эту версию. Номер ПО не меняется: прошивка та же.");

        var moreBtn = MakeActionButton("Ещё ▾", (_, _) => ToggleMore());
        moreBtn.ToolTip = "Файлы версии (папка, LFS, PSL), документация, история, модерация";
        ActionsPanel.Children.Add(moreBtn);
        MorePopup.PlacementTarget = moreBtn;

        // Только при первой отрисовке: карточка перерисовывается второй раз, когда досчитается
        // обход диска (SearchView.ScanDiskFlagsAsync), и затирать этим уже показанный ход
        // автосинхронизации («Синхронизация с диском…», «✓ Локальная копия обновлена») нельзя.
        if (!_syncStatusShown)
        {
            _syncStatusShown = true;
            ShowInitialSyncStatus(flags);
        }
    }

    /// <summary>Только обзор новой структуры: версию и связь с базой не придумываем.</summary>
    public void ConfigureTestPreview(HierarchyResult result, string buttonText, Action showVersions)
    {
        _testPreviewVersions = showVersions;
        _testPreviewButtonText = buttonText;
        Configure(result, new FirmwareCardFlags());
        VersionLabel.Text = "";
        VersionLabel.ToolTip = null;
        BugIcon.Visibility = Visibility.Collapsed;
        InfoIcon.Visibility = Visibility.Collapsed;
        CopyRow.Visibility = Visibility.Collapsed;
        SourceNameLabel.Visibility = Visibility.Collapsed;
        CompatibilityLabel.Visibility = Visibility.Collapsed;
        ReplacementLabel.Visibility = Visibility.Collapsed;
        SyncStatusLabel.Visibility = Visibility.Collapsed;
        TagsView.Visibility = Visibility.Collapsed;
        ExecutionPanel.Visibility = Visibility.Collapsed;
        MetaLabel.Text = "Текущая версия не подтверждена";
        MetaLabel.Visibility = Visibility.Visible;
        var header = CardContent.Children.OfType<Grid>().FirstOrDefault();
        if (header is not null) { header.IsHitTestVisible = false; header.ToolTip = null; }
        MorePanel.Children.Clear();
        ActionsPanel.Children.Clear();
        ActionsPanel.Children.Add(MakeActionButton(buttonText, (_, _) => showVersions()));
    }

    private bool _syncStatusShown;

    private void ApplyCardLayout(HierarchyResult result, FirmwareCardFlags flags)
    {
        // ClearValue возвращает отступ из текущей темы, а не его копию из другой темы.
        if (_compact) CardShell.Padding = new Thickness(12);
        else CardShell.ClearValue(Border.PaddingProperty);
        CopyRow.Margin = new Thickness(0, _compact ? 4 : 8, 0, 0);

        var compatibility = new List<string>();
        if (!string.IsNullOrWhiteSpace(result.Controller)) compatibility.Add($"Контроллер: {result.Controller}");
        CompatibilityLabel.Text = string.Join(FwCardMeta.Separator, compatibility);
        CompatibilityLabel.Visibility = _compact && compatibility.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ReplacementLabel.Text = string.IsNullOrWhiteSpace(flags.ReplacementNote) ? "" : $"Файл заменён: {flags.ReplacementNote}";
        ReplacementLabel.Visibility = _compact && ReplacementLabel.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Перемещаем существующую строку, сохраняя текст, кисть и ход синхронизации.
        CardContent.Children.Remove(SyncStatusLabel);
        CardContent.Children.Insert(_compact ? CardContent.Children.IndexOf(ActionsPanel) + 1 : _syncStatusIndex, SyncStatusLabel);
    }

    /// <summary>Пере-показать строку статуса локальной копии по обновлённым флагам. Нужно, когда обход
    /// диска уже ПОСЛЕ первой отрисовки выяснил, что версии на диске нет (DiskMissing): первая отрисовка
    /// показала «синхронизируем…», а обычный пересчёт в Configure заблокирован (_syncStatusShown), иначе
    /// он затирал бы ход идущей автосинхры у других карточек. Такую карточку в автосинхру не берут (тянуть
    /// нечего), поэтому пере-показ безопасен — идущего статуса тут нет.</summary>
    public void RefreshSyncStatus(FirmwareCardFlags flags) => ShowInitialSyncStatus(flags);

    /// <summary>Хвост подписи кнопки панели: расширение того, что откроется, и от какой версии взят
    /// проект, если он унаследован. Оба факта важны, поэтому в одних скобках через запятую —
    /// «Открыть HMI проект (.dpj, от 2.1.041)», а не двумя парами скобок подряд. Пустых скобок не
    /// бывает: нечего сказать — суффикса нет вовсе.</summary>
    private static string HmiButtonSuffix(string? ext, string? fromVersion) => (ext, fromVersion) switch
    {
        (null, null) => "",
        (not null, null) => $" ({ext})",
        (null, not null) => $" (от {fromVersion})",
        _ => $" ({ext}, от {fromVersion})",
    };

    private static string? PrimaryOpenTooltip(HierarchyResult result, FirmwareCardFlags flags, string? openExt)
    {
        if (openExt == ".psl")
            return "Исходный проект SMLogix (.psl)" + (flags.HasLfs ? ". Скомпилированный .lfs — в «Ещё»" : "");
        if (openExt == ".lfs")
            return "Скомпилированный файл .lfs — открывается лоадером";
        return !string.IsNullOrEmpty(result.ExecutableHint) ? $"Исполняемый файл: {result.ExecutableHint}" : null;
    }

    /// <summary>Номер версии, к которой был приложен HMI-проект, если это НЕ текущая версия. Папка
    /// проекта называется «{номер версии}_hmi» (см. FirmwareAttachmentsService.CopyHmiProject) —
    /// отдельного поля «от какой версии панель» в базе нет и не нужно, имя папки это и есть.
    /// null — панель от этой же версии либо путь непонятного вида.</summary>
    internal static string? HmiSourceVersion(HierarchyResult result)
    {
        if (string.IsNullOrEmpty(result.HmiPath)) return null;
        var folder = System.IO.Path.GetFileName(result.HmiPath.TrimEnd(System.IO.Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(folder)) return null;

        const string suffix = "_hmi";
        if (!folder.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return null;
        var version = folder[..^suffix.Length];
        if (version.Length == 0 || string.Equals(version, result.VersionRaw, StringComparison.OrdinalIgnoreCase))
            return null;

        // Панель отличается от текущей версии ТОЛЬКО аппаратной цифрой (eq/sub/sw/дата совпадают) —
        // это остаток hw-переписывания: программа та же самая, сменился только код железа, а папку
        // панели «{старый hw}_hmi» переименовать не успели (правка hw не доиграла, диск был офлайн,
        // либо старую версию удалили руками до того, как переименование доехало синхроном). Показывать
        // «HMI от {старый hw}» тут вводит в заблуждение — панель ровно этой прошивки, ничего не
        // «унаследовано». Поэтому такой случай гасим (карточка покажет просто «HMI ✓»), независимо от
        // того, отработало ли когда-нибудь переименование. Настоящее наследование от другой сборки
        // (иной sw/тип/дата) по-прежнему честно помечаем «от версии X».
        if (DiffersOnlyInHw(version, result.VersionRaw)) return null;

        return version;
    }

    /// <summary>true, если две строки версий парсятся и отличаются РОВНО одной аппаратной цифрой
    /// (eq_prefix, sub_prefix, sw_version и суффикс даты/времени совпадают, hw_version — нет). Именно
    /// такую пару даёт hw-переписывание одной и той же прошивки (напр. 2.4.044.0005 → 2.4.1321.0005).</summary>
    private static bool DiffersOnlyInHw(string panelVersion, string currentVersion)
    {
        var p = FwVersionNumber.Parse(panelVersion);
        var c = FwVersionNumber.Parse(currentVersion);
        return p is not null && c is not null
            && p.EqPrefix == c.EqPrefix
            && p.SubPrefix == c.SubPrefix
            && p.SwVersion == c.SwVersion
            && string.Equals(p.DtStr, c.DtStr, StringComparison.Ordinal)
            && p.HwVersion != c.HwVersion;
    }

    /// <summary>Строка «что лежит рядом с версией». У Segnetics LFS/PSL показываются с явным «нет» —
    /// именно про них был вопрос «есть он или нет»; остальное перечисляется, только когда есть.</summary>
    private void ShowFilesLine(HierarchyResult result, FirmwareCardFlags flags)
    {
        FilesLabel.ToolTip = flags.IsSegnetics
            ? flags.SupportsLoader
                ? ".LFS — скомпилированный файл, его заливают в контроллер лоадером.\n" +
                  ".PSL — исходный проект SMLogix, его открывают для правки."
                : "Pixel не грузится через Segnetics Loader — прошивка это проект SMLogix (.psl), " +
                  "его открывают в SMLogix. Собранный .lfs у Pixel не нужен."
            : null;

        if (flags.DiskScanPending)
        {
            FilesLabel.Visibility = Visibility.Visible;
            FilesLabel.Text = "Файлы: проверяем папку версии…";
            return;
        }

        var parts = new List<string>();
        // «LFS —»/«PSL —» — только там, где эти файлы бывают: у KINCO-шкафа их отсутствие не новость,
        // а прочерк выглядел бы как потерянный файл (см. SegneticsProject). У Pixel .lfs не бывает
        // вовсе (грузится проектом .psl, не лоадером), поэтому строку LFS для него не показываем —
        // иначе «LFS —» читалось бы как потерянный файл; .psl показываем как у любого Segnetics.
        if (flags.IsSegnetics)
        {
            if (flags.SupportsLoader) parts.Add(flags.HasLfs ? "LFS ✓" : "LFS —");
            parts.Add(flags.HasPsl ? "PSL ✓" : "PSL —");
        }
        if (!flags.HasLfs && !flags.HasPsl && !flags.HasPlcFile)
            parts.Add("файлы прошивки не найдены");
        if (flags.HasHmi) parts.Add(HmiSourceVersion(result) is { } from ? $"HMI ✓ (от {from})" : "HMI ✓");
        if (flags.HasParams) parts.Add("параметры ✓");
        if (flags.HasIoMap) parts.Add("карта ВВ ✓");
        if (flags.HasModbus) parts.Add("карта modbus ✓");
        if (flags.HasInstructions) parts.Add("инструкция ✓");
        // Доп. материалы считаются по записям в БД, а не обходом диска, поэтому число здесь точное
        // сразу и не уточняется потом (в отличие от LFS/PSL/HMI выше).
        if (flags.ExtraFilesCount > 0) parts.Add($"доп. материалы ✓ ({flags.ExtraFilesCount})");
        // Ни одного файла-спутника — строка не нужна вовсе, пустое «Файлы:» только занимает место.
        FilesLabel.Visibility = parts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        FilesLabel.Text = "Файлы: " + string.Join(" · ", parts);
    }

    /// <summary>Инструкция в меню «Ещё» — набор действий вместо одного «Инструкции»: папка, правка
    /// исходного docx, PDF для печати и сразу «Печать». PDF собирается из docx по требованию и
    /// пересобирается, если docx правили (см. SearchView). Пункты правки/печати показываются, только
    /// когда для них реально есть файл; у легаси-инструкции без docx/pdf остаётся простое «Открыть».</summary>
    private void AddInstructionItems(FirmwareCardFlags flags)
    {
        // Названия пунктов РАЗНЫЕ, и это важно. Пока оба назывались «Открыть инструкцию…», включённый
        // переключатель выглядел как ничего не изменивший: человек жал привычный «…для печати (PDF)»
        // и получал PDF — ровно то, от чего переключатель и должен был избавить. Поэтому интерактивная
        // инструкция названа своим именем и стоит ПЕРВОЙ, а пункт с PDF честно говорит, что он про
        // печать. Если html рядом нет, пункт называется по-прежнему и открывает то же, что и раньше:
        // обещать интерактивный документ там, где его не положили, нельзя.
        var interactive = flags.PreferInteractiveInstructions && flags.HasInstructionHtml;
        if (interactive)
            AddMenuItem("Открыть интерактивную инструкцию", () => InstructionsRequested?.Invoke(this, EventArgs.Empty),
                "Открыть интерактивную инструкцию (HTML) из папки инструкции");
        AddMenuItem("Открыть папку с инструкцией", () => OpenInstructionFolderRequested?.Invoke(this, EventArgs.Empty),
            "Папка инструкции: исходный документ (docx) и PDF для печати");
        if (flags.HasInstructionDocx)
            AddMenuItem("Редактировать инструкцию (docx)", () => EditInstructionRequested?.Invoke(this, EventArgs.Empty),
                "Открыть исходный документ Word для правки. После сохранения PDF для печати обновится сам");
        if (flags.HasInstructionPrintable)
        {
            AddMenuItem("Открыть инструкцию для печати (PDF)", () => OpenInstructionPdfRequested?.Invoke(this, EventArgs.Empty),
                "Открыть PDF (пересоберётся из docx, если тот правили)");
            AddMenuItem("Печать инструкции", () => PrintInstructionRequested?.Invoke(this, EventArgs.Empty),
                "Отправить PDF инструкции на принтер по умолчанию");
        }
        // Просмотр без интерактивной инструкции: прежнее меню для легаси-файла, который нельзя
        // печатать/править, и честная подсказка, когда переключатель включён, а html рядом нет.
        if (!interactive && (flags.PreferInteractiveInstructions
            || (!flags.HasInstructionDocx && !flags.HasInstructionPrintable)))
            AddMenuItem("Открыть инструкцию", () => InstructionsRequested?.Invoke(this, EventArgs.Empty),
                flags.PreferInteractiveInstructions
                    ? "Интерактивной инструкции (HTML) рядом с PDF нет — откроется обычный документ"
                    : "Открывается самый свежий файл инструкции");
        // «QR и этикетка» здесь больше нет: это кнопка основного ряда (см. Configure).
    }

    // ── Статус локальной копии ────────────────────────────────────────────

    private void ShowInitialSyncStatus(FirmwareCardFlags flags)
    {
        // Версии на диске по сохранённому пути нет и локальной копии тоже — раньше карточку прятали,
        // теперь показываем с явной пометкой (см. FirmwareCardFlags.DiskMissing). Приоритетнее
        // «есть локальная копия»: если файлов нет ни там, ни там — важно сказать именно это.
        if (flags.DiskMissing && !flags.HasLocal)
        {
            SetSyncStatus("⚠ На диске по сохранённому пути не найдена — возможно, папку переименовали или прошивку удалили. Файлов для открытия может не быть.",
                "WarningBrush");
            return;
        }
        if (flags.HasLocal)
        {
            SetSyncStatus(null);
            return;
        }
        if (flags.AutoSync)
        {
            SetSyncStatus(flags.HasAnyLocal
                ? "Локальная копия устарела — обновляем…"
                : "Локальной копии нет — синхронизируем…");
            return;
        }
        SetSyncStatus("Локальной копии нет. Автосинхронизация выключена — «Ещё» → «Обновить локальную копию с диска».",
            "WarningBrush");
    }

    /// <summary>text = null — скрыть строку статуса. brushKey — ключ темы (никаких hex-цветов).</summary>
    public void SetSyncStatus(string? text, string brushKey = "TextMutedBrush")
    {
        if (string.IsNullOrEmpty(text))
        {
            SyncStatusLabel.Visibility = Visibility.Collapsed;
            return;
        }
        SyncStatusLabel.Text = text;
        SyncStatusLabel.SetResourceReference(ForegroundProperty, brushKey);
        SyncStatusLabel.Visibility = Visibility.Visible;
    }

    // ── Кнопки/меню ───────────────────────────────────────────────────────

    /// <summary>«Загрузить в ПЛК» + выбор подключения ОДНОЙ кнопкой: слева широкая половина —
    /// само действие, справа узкая со стрелкой — какой сейчас выбран способ (USB / Ethernet / как в
    /// Loader) и смена его на месте. Так и просили: «кнопка будет разделена 80% просто загрузить в
    /// плк и 20% стрелочка где при нажатии выпадающий список с выбором источника».
    ///
    /// До этого рядом стоял обычный ComboBox шириной в треть карточки — он выглядел полем ввода, а
    /// не продолжением кнопки, и занимал место в ряду, где кнопок и так много. Соотношение держит
    /// Grid (звёздная колонка + фиксированные 34 пикселя): подписи у кнопки разной длины в разных
    /// темах, и прибивать ширину обеих половин числом нельзя.
    ///
    /// Настройка машинная и общая для всех карточек (ConfigService.LoaderConnectionMode) — та же,
    /// что в Настройки → Лоадер; соседние карточки подхватывают её сразу через ShowConnectionMode.</summary>
    private UIElement WithConnectionSplit(Button loadBtn, FirmwareCardFlags flags)
    {
        // Левая половина — та же кнопка, что и была, но теперь БЕЗ своей рамки и заливки: и то и
        // другое принадлежит оболочке, иначе внутри одной кнопки видны две (ровно то, за что эту
        // кнопку и забраковали: «должна быть единая кнопка и в ней область с стрелочкой»).
        loadBtn.Style = (Style)FindResource(_compact ? "FirmwarePrimarySplitPart" : "SplitButtonPart");
        loadBtn.Margin = new Thickness(0);

        var arrow = new Button
        {
            Content = "\u25BE",
            Style = (Style)FindResource(_compact ? "FirmwarePrimarySplitArrow" : "SplitButtonArrow"),
        };

        // Волосяная черта между половинами — единственное, что их разделяет внутри общей рамки.
        var divider = new Border
        {
            Width = 1,
            Margin = new Thickness(0, 5, 0, 5),
        };
        divider.SetResourceReference(Border.BackgroundProperty, "ButtonSoftBorderBrush");

        var inner = new Grid();
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(loadBtn, 0);
        Grid.SetColumn(divider, 1);
        Grid.SetColumn(arrow, 2);
        inner.Children.Add(loadBtn);
        inner.Children.Add(divider);
        inner.Children.Add(arrow);

        var shell = new Border
        {
            Style = (Style)FindResource("SplitButtonShell"),
            Margin = new Thickness(0, 0, 8, 8),
            Child = inner,
        };
        if (_compact)
        {
            shell.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            shell.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            divider.SetResourceReference(Border.BackgroundProperty, "TextOnAccentBrush");
        }

        _connectionArrow = arrow;
        _connectionHint = flags.ConnectionHint;
        ShowConnectionMode(flags.ConnectionMode);

        // ⚠️ ВТОРОЙ ЩЕЛЧОК ПО СТРЕЛКЕ ЗАКРЫВАЕТ СПИСОК. Само по себе это не работает: список
        // закрывается сам при щелчке мимо него (StaysOpen=false), и закрытие происходит РАНЬШЕ,
        // чем Click у стрелки, — к моменту обработчика список уже закрыт, и он открывал его
        // заново. Со стороны «жму второй раз, а он разворачивается опять». Поэтому помним момент
        // закрытия и не открываем список, если его только что закрыли этим же щелчком.
        arrow.Click += (_, _) => OpenConnectionMenu(shell);
        return shell;
    }

    private UIElement WithInstructionQrSplit(Button qrButton)
    {
        qrButton.Style = (Style)FindResource("SplitButtonPart");
        qrButton.Margin = new Thickness(0);
        var printButton = new Button { Content = "Печать QR инструкции", Style = (Style)FindResource("SplitButtonArrow"), ToolTip = "Сразу отправить QR инструкции на принтер этикеток" };
        MakeIconOnly(printButton, "Icon.Print");
        printButton.Click += async (_, _) =>
        {
            if (!printButton.IsEnabled) return;
            printButton.IsEnabled = false;
            try
            {
                PrintInstructionLabelRequested?.Invoke(this, EventArgs.Empty);
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
            finally { printButton.IsEnabled = true; }
        };
        var divider = new Border { Width = 1, Margin = new Thickness(0, 5, 0, 5) };
        divider.SetResourceReference(Border.BackgroundProperty, "ButtonSoftBorderBrush");
        var inner = new Grid();
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(qrButton, 0); Grid.SetColumn(divider, 1); Grid.SetColumn(printButton, 2);
        inner.Children.Add(qrButton); inner.Children.Add(divider); inner.Children.Add(printButton);
        return new Border { Style = (Style)FindResource("SplitButtonShell"), Margin = new Thickness(0, 0, 8, 8), Child = inner };
    }

    private void OpenConnectionMenu(UIElement target)
    {
        if ((DateTime.UtcNow - _connectionClosedAt).TotalMilliseconds < 250) return;
        BuildConnectionMenu();
        ConnectionPopup.PlacementTarget = target;
        ConnectionPopup.IsOpen = true;
    }

    /// <summary>ПРЕЖНИЙ выбор подключения — отдельный список рядом с кнопкой. Остаётся рабочей
    /// версии: разделённая кнопка — переделка 2.0 и живёт в бете.</summary>
    private ComboBox MakeConnectionModeBox(FirmwareCardFlags flags)
    {
        var box = new ComboBox
        {
            Margin = new Thickness(0, 0, 8, 8),
            MinWidth = 118,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        foreach (var (value, caption) in ConnectionModeOptions)
            box.Items.Add(new ConnectionOption(value, caption));

        SelectConnectionMode(box, flags.ConnectionMode);

        var tip = "Как эта машина подключается к контроллеру. Выбор запоминается и переносится в " +
                  "настройки самого Segnetics Loader перед заливкой.";
        if (!string.IsNullOrEmpty(flags.ConnectionHint)) tip += "\n" + flags.ConnectionHint;
        box.ToolTip = tip;

        // Подписка ПОСЛЕ выставления значения: SelectionChanged срабатывает и на программное
        // заполнение, а Configure зовётся дважды на карточку (отрисовка + досмотр диска).
        box.SelectionChanged += (_, _) =>
        {
            if (_connectionFilling) return;
            if (box.SelectedItem is ConnectionOption option)
                ConnectionModeChangeRequested?.Invoke(this, option.Value);
        };
        _connectionBox = box;
        return box;
    }

    private ComboBox? _connectionBox;
    private bool _connectionFilling;

    private void SelectConnectionMode(ComboBox box, string? mode)
    {
        var current = (mode ?? "").Trim().ToLowerInvariant();
        _connectionFilling = true;
        try
        {
            box.SelectedItem = box.Items.Cast<ConnectionOption>().FirstOrDefault(o => o.Value == current)
                               ?? box.Items.Cast<ConnectionOption>().First();
        }
        finally
        {
            _connectionFilling = false;
        }
    }

    private sealed record ConnectionOption(string Value, string Caption)
    {
        public override string ToString() => Caption;
    }

    private DateTime _connectionClosedAt = DateTime.MinValue;
    private Button? _connectionArrow;
    private string _connectionHint = "";
    private string _connectionMode = "";

    /// <summary>Пункты выбора строятся при каждом открытии: текущий способ помечается галочкой, и
    /// пересобрать список дешевле, чем хранить ссылки на три кнопки и синхронизировать пометки.</summary>
    private void BuildConnectionMenu()
    {
        ConnectionPanel.Children.Clear();
        if (_compact && _lastFlags is { } flags)
        {
            AddMenuHeader("Действия", ConnectionPanel);
            _plcLinkCheckButton = AddMenuItem("Проверить связь с ПЛК", () =>
            {
                if (!_plcLinkCheckRunning) PlcLinkCheckRequested?.Invoke(this, EventArgs.Empty);
            }, "Проверить TCP/SSH по адресу и таймауту из настроек Loader. Результат появится на карточке; USB не проверяется.", ConnectionPanel);
            _plcLinkCheckButton.IsEnabled = !_plcLinkCheckRunning;
            var actions = FirmwareCardActions.Decide(flags.HasLfs, flags.HasPsl, flags.HasPlcFile,
                flags.SupportsLoader, flags.DiskScanPending);
            if (actions.ShowLoad)
            {
                var ext = flags.PlcOpenExtension;
                if (ext != ".lfs")
                    AddMenuItem(ext == ".psl" ? "Открыть проект (PSL)"
                            : ext is null ? "Открыть прошивку ПЛК" : $"Открыть прошивку ПЛК ({ext})",
                        () => OpenPlcRequested?.Invoke(this, EventArgs.Empty),
                        "Открыть проект/файл для просмотра, без заливки в контроллер", ConnectionPanel);
                if (flags.IsSegnetics && flags.HasPsl && ext != ".psl")
                    AddMenuItem("Открыть проект (PSL)", () => OpenPslRequested?.Invoke(this, EventArgs.Empty),
                        "Исходный проект SMLogix", ConnectionPanel);
            }
            if (flags.IsSegnetics && flags.HasLfs)
                AddMenuItem("Открыть прошивку (LFS)", () => OpenLfsRequested?.Invoke(this, EventArgs.Empty),
                    "Скомпилированный файл, без загрузки в контроллер", ConnectionPanel);
            AddMenuHeader("Подключение", ConnectionPanel);
        }
        foreach (var (value, caption) in ConnectionModeOptions)
        {
            var chosen = value == _connectionMode;
            var item = new Button
            {
                Content = (chosen ? "\u2713  " : "     ") + caption,
                Style = (Style)FindResource("SecondaryButton"),
                Margin = new Thickness(0, 0, 0, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            var mode = value;
            item.Click += (_, _) =>
            {
                ConnectionPopup.IsOpen = false;
                // Показываем выбор немедленно, не дожидаясь, пока выдачу перестроят: сохранение идёт
                // наверх (SearchView.SaveConnectionMode) и возвращается сюда же через
                // ShowConnectionMode для ВСЕХ карточек — настройка одна на машину.
                ShowConnectionMode(mode);
                ConnectionModeChangeRequested?.Invoke(this, mode);
            };
            ConnectionPanel.Children.Add(item);
        }
    }

    /// <summary>Показать текущий способ подключения, не сохраняя его. Настройка одна на машину, а
    /// карточек на экране много: без этого соседние карточки показывали бы старое значение, пока
    /// выдачу не перестроят, — два разных ответа на один вопрос на одном экране.
    ///
    /// Сам способ виден в подсказке стрелки и галочкой в списке: писать его на кнопке целиком
    /// («Загрузить в ПЛК — Ethernet») значит растянуть основную кнопку ряда вдвое ради того, что
    /// меняют раз в день.</summary>
    public void ShowConnectionMode(string mode)
    {
        _connectionMode = (mode ?? "").Trim().ToLowerInvariant();
        // В рабочей версии способ показывает прежний список, в бете — стрелка разделённой кнопки.
        if (_connectionBox is not null) SelectConnectionMode(_connectionBox, mode);
        if (_connectionArrow is null) return;

        var caption = ConnectionModeOptions.FirstOrDefault(o => o.Value == _connectionMode).Caption
                      ?? ConnectionModeOptions[0].Caption;
        var tip = (_compact ? "Действия ПЛК и подключение. " : "") + $"Подключение к ПЛК: {caption}. Нажмите, чтобы сменить." + NEWLINE +
                  "Выбор запоминается и переносится в настройки самого Segnetics Loader перед заливкой.";
        if (!string.IsNullOrEmpty(_connectionHint)) tip += NEWLINE + _connectionHint;
        _connectionArrow.ToolTip = tip;
    }

    private const string NEWLINE = "\n";

    private static readonly (string Value, string Caption)[] ConnectionModeOptions =
    {
        ("", "Как в Loader"),
        ("usb", "USB"),
        ("ethernet", "Ethernet"),
    };

    private Button MakeActionButton(string text, RoutedEventHandler onClick)
    {
        var btn = new Button
        {
            Content = text,
            Style = (Style)FindResource("SecondaryButton"),
            Margin = new Thickness(0, 0, 8, 8),
        };
        btn.Click += onClick;
        return btn;
    }

    /// <summary>Меняет подпись кнопки на значок, оставляя прежний текст доступным: он уходит в
    /// AutomationProperties.Name (его читают экранный диктор и самоснимок, которому кнопки нужно
    /// опознавать по имени) и в подсказку, если своей у кнопки ещё нет. Кисть значка привязана к
    /// Foreground самой кнопки, а не задана цветом: иначе при наведении и в тёмной теме знак остался
    /// бы прежнего цвета, а подпись рядом сменила бы свой.</summary>
    private void MakeIconOnly(Button btn, string iconKey)
    {
        var caption = btn.Content as string;
        var glyph = new System.Windows.Shapes.Path
        {
            Data = (System.Windows.Media.Geometry)FindResource(iconKey),
            Stretch = System.Windows.Media.Stretch.Uniform,
            Width = 15,
            Height = 15,
        };
        glyph.SetBinding(System.Windows.Shapes.Shape.FillProperty, new System.Windows.Data.Binding(nameof(Control.Foreground))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor)
            {
                AncestorType = typeof(Button),
            },
        });
        btn.Content = glyph;
        if (!string.IsNullOrEmpty(caption))
        {
            System.Windows.Automation.AutomationProperties.SetName(btn, caption);
            btn.ToolTip ??= caption;
        }
    }

    private void AddMenuHeader(string text, Panel? panel = null)
    {
        panel ??= MorePanel;
        var header = new TextBlock
        {
            Text = text.ToUpperInvariant(),
            Style = (Style)FindResource("MutedText"),
            Margin = new Thickness(2, panel.Children.Count == 0 ? 0 : 8, 0, 4),
            FontSize = 10,
        };
        panel.Children.Add(header);
    }

    /// <summary>Пункт добавляется, только пока для него действительно есть что показать (см. вызовы в
    /// Configure) — недоступных серых пунктов с объяснением «почему нельзя» больше нет, поэтому и
    /// enabled-параметр здесь не нужен.</summary>
    private Button AddMenuItem(string text, Action action, string? tooltip = null, Panel? panel = null)
    {
        panel ??= MorePanel;
        var btn = new Button
        {
            Content = text,
            Style = (Style)FindResource("SecondaryButton"),
            Margin = new Thickness(0, 0, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            ToolTip = tooltip,
        };
        btn.Click += (_, _) =>
        {
            if (panel == ConnectionPanel) ConnectionPopup.IsOpen = false;
            else MorePopup.IsOpen = false;
            action();
        };
        panel.Children.Add(btn);
        return btn;
    }

    /// <summary>Открытый Popup со StaysOpen="False" держит захват мыши и закрывается сам по нажатию
    /// мимо — а нажатие по самой кнопке «Ещё ▾» для него тоже «мимо». Порядок, снятый живьём:
    /// popup съедает нажатие и закрывается МОЛЧА (событие Closed при этом не приходит вообще, и
    /// PreviewMouseLeftButtonDown до кнопки тоже не доезжает), а через ~4 мс кнопке приходит Click —
    /// который видит IsOpen=false и открывает меню заново. Отсюда жалоба «нажимаю — ничего, тыкаю
    /// несколько раз»: закрыть меню той же кнопкой, которой открыл, было невозможно.
    ///
    /// Поэтому опорная точка — PreviewMouseDownOutsideCapturedElement: единственное событие, которое
    /// про это нажатие вообще приходит, и приходит гарантированно ДО Click (одно и то же нажатие).
    /// Click сразу после него — тот самый закрывающий клик, открывать по нему нечего.</summary>
    private DateTime _moreDismissedAt = DateTime.MinValue;

    private void MorePopup_Opened(object? sender, EventArgs e)
    {
        // Снять перед добавлением: авто-закрытие Closed не поднимает, так что штатной точки для
        // отписки нет, и без этого обработчик копился бы с каждым открытием.
        System.Windows.Input.Mouse.RemovePreviewMouseDownOutsideCapturedElementHandler(MorePopup, MoreDismissedByClickOutside);
        System.Windows.Input.Mouse.AddPreviewMouseDownOutsideCapturedElementHandler(MorePopup, MoreDismissedByClickOutside);
    }

    private void MorePopup_Closed(object? sender, EventArgs e) =>
        System.Windows.Input.Mouse.RemovePreviewMouseDownOutsideCapturedElementHandler(MorePopup, MoreDismissedByClickOutside);

    private void MoreDismissedByClickOutside(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _moreDismissedAt = DateTime.Now;
        System.Windows.Input.Mouse.RemovePreviewMouseDownOutsideCapturedElementHandler(MorePopup, MoreDismissedByClickOutside);
    }

    private void ToggleMore()
    {
        // Порог заведомо больше зазора между закрытием и Click (единицы мс) и заведомо меньше
        // осмысленного «закрыл и сразу передумал».
        var dismissedByThisClick = !MorePopup.IsOpen
            && (DateTime.Now - _moreDismissedAt).TotalMilliseconds < 250;
        if (dismissedByThisClick) return;
        MorePopup.IsOpen = !MorePopup.IsOpen;
    }

    /// <summary>Нажатие на жучка у номера версии.
    ///
    /// Handled = true обязательно: вся шапка карточки по нажатию копирует номер версии
    /// (Header_Click), и без этого жалоба на баг заодно клала бы в буфер номер — и человек потом
    /// вставлял бы его туда, где ждал совсем другого.</summary>
    /// <summary>Наполнить всплывающую карточку значка «i».
    ///
    /// Собирается заново на каждую отрисовку карточки: карточки выдачи переиспользуются, и
    /// оставшийся от прошлой прошивки список показал бы чужого автора — ошибка, которую заметят не
    /// сразу и которая дороже любой экономии.
    ///
    /// Пустых строк здесь нет вовсе (см. FwCardMeta.Details): «Автор: —» не отвечает ни на какой
    /// вопрос, а место занимает. Если показывать нечего, значок не появляется.</summary>
    private void FillInfoPopup(HierarchyResult result, string uploadDate,
        string controller = "", string files = "", string tags = "", string replacement = "")
    {
        var rows = FwCardMeta.Details(
            result.EquipmentType, result.WorkType, uploadDate, result.UsageCount,
            result.SourceName ?? "", result.AuthorName ?? "", hardware: "",
            result.IsOpc ? result.RequestNum : "", result.IsOpc ? result.CabinetSn : "",
            controller, files, tags, replacement);

        if (_compact && !string.IsNullOrWhiteSpace(uploadDate)) rows.Add(("Дата загрузки", uploadDate));

        InfoPopupPanel.Children.Clear();
        foreach (var (label, value) in rows)
        {
            if (_compact)
            {
                var selectable = new TextBox
                {
                    Text = label + ": " + value, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                    BorderThickness = new Thickness(0), Padding = new Thickness(0), Margin = new Thickness(0, 0, 0, 4),
                };
                selectable.SetResourceReference(Control.BackgroundProperty, "BgCardBrush");
                selectable.SetResourceReference(Control.ForegroundProperty, "TextBrush");
                InfoPopupPanel.Children.Add(selectable);
                continue;
            }
            var line = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
            line.Inlines.Add(new System.Windows.Documents.Run(label + ": ")
            {
                Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
            });
            line.Inlines.Add(new System.Windows.Documents.Run(value));
            InfoPopupPanel.Children.Add(line);
        }

        InfoIcon.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Нажатие на «i». Handled=true обязателен по той же причине, что и у жучка: вся шапка
    /// по нажатию копирует номер версии, и без этого открытие подробностей заодно клало бы его в
    /// буфер.</summary>
    private void InfoIcon_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        InfoPopup.IsOpen = !InfoPopup.IsOpen;
    }

    private void BugIcon_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        FwBugRequested?.Invoke(this, EventArgs.Empty);
    }

    private void SourceName_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        FlashCopyFeedback();
        CopyNameRequested?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        FlashCopyFeedback();
        CopyNameRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Header_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        FlashCopyFeedback();
        CopyNameRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Visible confirmation right where the operator clicked — a status-bar message alone
    /// (the only feedback before this) is easy to miss, especially clicking from a long results list.</summary>
    private void FlashCopyFeedback()
    {
        var original = CopyButton.Content;
        CopyButton.Content = "✓ Скопировано";
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            CopyButton.Content = original;
        };
        timer.Start();
    }

    /// <summary>ЗНАЧОК ОБЪЕКТА перед названием: насосная, канализационная, тепловой пункт, задвижка.
    ///
    /// Зачем в выдаче. Поиск — это столбик одинаковых по виду карточек, и «НГР-КПЧ» от «НГР-КНС»
    /// отличается одной буквой в середине строки. Взгляд их не разделяет, а шкафы это разные, и
    /// прошивка от одного в другом — не опечатка, а выезд. Цветной знак слева различает их раньше,
    /// чем прочитано название, — тем же цветом и тем же рисунком, что потом показывает окно
    /// загрузки (см. EquipmentMotifArt): человек читает их как один знак.
    ///
    /// Незнакомое оборудование (EquipmentMotif.Neutral) остаётся без значка — выдумывать ему
    /// картинку хуже, чем не рисовать ничего.</summary>
    private void ShowMotif(HierarchyResult result)
    {
        var motif = EquipmentMotifResolver.For(result.Name, result.Controller);
        if (motif == EquipmentMotif.Neutral) return;

        MotifIcon.Data = EquipmentMotifArt.Icon(motif);
        // ЗАЛИВКА: знаки взяты готовыми из Material Symbols (см. EquipmentMotifArt), и это их
        // родная форма. Обводка по такому пути оставляет пустой силуэт — на этом уже обжигались
        // («при поиске значок бомбы почему-то»).
        MotifIcon.Stroke = null;
        MotifIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, EquipmentMotifArt.BrushKey(motif));
        MotifIcon.ToolTip = EquipmentMotifResolver.Caption(motif);
        MotifIcon.Visibility = Visibility.Visible;
    }
}
