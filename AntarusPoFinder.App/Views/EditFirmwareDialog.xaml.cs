using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

public partial class EditFirmwareDialog : Window
{
    private const string NoExecutableText = "— первый подходящий файл в папке —";

    private readonly AppServices _services;
    private readonly Database _db;
    private readonly FwVersionRecord _record;

    /// <summary>Человекопонятное имя прошивки — «ПЖ SMH5 2.0.0042.0003», как его собирает вызывающая
    /// сторона (тип шкафа + подтип + контроллер + номер). В сообщениях о правках стоит именно оно, а
    /// не голый VersionRaw: по жалобе «пишет номер прошивки, а не человекопонятное название» — по
    /// «2.0.0042.0003» в уведомлении невозможно понять, о каком шкафе речь. Из самой записи это имя
    /// не собрать: GetFwVersionById читает только столбцы fw_versions, названия типа/подтипа/
    /// контроллера лежат в других таблицах и в записи пустые.</summary>
    private readonly string _title;

    private readonly LaunchTypeChecks _checks;

    private readonly string? _plcFolder;
    private readonly string? _hmiFolder;
    private string _plcHint = "";
    private string _hmiHint = "";

    private readonly FilePickerRow _ioMapPicker;
    private readonly FilePickerRow _instrPicker;
    private readonly FilePickerRow _modbusPicker;
    private readonly FilePickerRow _hmiPicker;
    private readonly FilePickerRow _plcFilePicker;
    private readonly FilePickerRow _pslFilePicker;

    /// <summary>True — версия относится к Segnetics (см. SegneticsProject.IsRelevant): тогда файл
    /// прошивки разведён на «Прошивка ПЛК (.lfs)» + отдельный «Исходник (.psl)». У остальных одно
    /// поле «Файл прошивки», а поле .psl скрыто и в запрос не попадает.</summary>
    private bool _isSegnetics;

    public string ResultDescription { get; private set; } = "";

    /// <summary>Исходное название прошивки после правки. <c>null</c> — поля на форме не было
    /// (рабочая версия), и трогать его нельзя: передача пустой строки стёрла бы уже записанное.</summary>
    public string? ResultSourceName { get; private set; }
    public string ResultTags { get; private set; } = "";
    public List<string> ResultLaunchTypes { get; private set; } = new();
    /// <summary>ИСПОЛНЕНИЕ прошивки (см. FwExecution): '' — обычная. Правится здесь, потому что
    /// признак появился позже накопленных прошивок, и разнести их по линейкам можно только руками.</summary>
    public string ResultExecution { get; private set; } = "";

    /// <summary>Слова, без которых прошивку не показывают в выдаче (см. FwOnDemandTerms).</summary>
    public string ResultOnDemandTerms { get; private set; } = "";
    /// <summary>Null when the HMI executable picker wasn't shown (no HMI folder for this version) —
    /// UpdateFwVersion treats null as "leave unchanged", same as the other optional params, so this
    /// dialog never blanks out an existing hint for firmware that doesn't have this panel at all.</summary>
    public string? ResultHmiExecutableHint { get; private set; }
    /// <summary>То же самое для исполняемого файла прошивки ПЛК (FwVersionRecord.ExecutableHint) —
    /// его раньше вообще нельзя было переназначить после загрузки.</summary>
    public string? ResultExecutableHint { get; private set; }

    /// <summary>Результат догрузки доп. файлов — применяется сразу в Save_Click (в отличие от
    /// описания/тегов, которые вызывающий код пишет сам через UpdateFwVersion): копирование файлов
    /// на диск не влезает в контракт «диалог только собирает значения». Вызывающему остаётся только
    /// показать это пользователю.</summary>
    public FirmwareAttachmentsResult? AttachmentsResult { get; private set; }

    /// <summary>Версии, которым человек велел положить ту же инструкцию (окно
    /// <see cref="InstructionScopeDialog"/>), и что из этого вышло. Набор живёт до сохранения:
    /// раздача идёт на общий диск и на хостинг, и делать её по нажатию «Ещё версиям…» значило бы
    /// применять необратимое до того, как человек нажал «Сохранить».</summary>
    private List<FwVersionRecord> _instructionScope = new();
    public InstructionBroadcastResult? BroadcastResult { get; private set; }

    /// <summary>Что изменилось в списке ДОП. МАТЕРИАЛОВ версии (см. FirmwareExtraFilesService) — по
    /// той же причине, что и AttachmentsResult: копирование файлов и правка записей делаются прямо
    /// здесь, вызывающему остаётся показать итог. Null — блок не показывался или ничего не меняли.</summary>
    public FirmwareExtraFilesResult? ExtraFilesResult { get; private set; }

    /// <summary>Что изменилось в наборе подтипов шкафов — по той же причине, что и AttachmentsResult,
    /// применяется прямо здесь (заведение записей и ярлыков на диске), а вызывающему остаётся только
    /// показать итог. Null, если блок подтипов вообще не показывался.</summary>
    public FirmwareSubtypeLinkService.ApplyResult? SubtypeLinkResult { get; private set; }

    /// <summary>Что изменилось в наборе КОНФИГУРАЦИЙ шкафа — по той же причине, что и SubtypeLinkResult
    /// выше: заведение/удаление строк применяется прямо здесь, вызывающему остаётся показать итог.
    /// Null, если блок конфигураций не показывался (у версии нет папки на диске — вариантам нечего
    /// делить).</summary>
    public FirmwareConfigService.ApplyResult? ConfigResult { get; private set; }

    /// <summary><paramref name="host"/> нужен только «Собрать LFS»: сборка идёт немодально,
    /// её ход показывается внизу ГЛАВНОГО окна, а итог приходит уведомлением уже после того, как
    /// это окно, вполне возможно, закрыли. Необязателен, чтобы окно оставалось открываемым в
    /// отладочных прогонах без оболочки.</summary>
    public EditFirmwareDialog(AppServices services, FwVersionRecord v, string title, IAppHost? host = null)
    {
        InitializeComponent();
        _services = services;
        _host = host;
        _db = services.Db;
        _record = v;
        _title = title;
        TitleLabel.Text = $"Модерация прошивки: {title}";
        DescriptionInput.Text = v.Description;

        // Поле показываем и пустым тоже: у всех прошивок, заведённых до его появления, оно пустое,
        // и добавить его задним числом можно ровно здесь.
        SourceNamePanel.Visibility = Visibility.Visible;
        SourceNameInput.Text = v.SourceName ?? "";
        TagsEditor.Configure(AntarusPoFinder.Core.Services.TagString.Parse(v.Tags), () => _db.GetAllTags());

        _checks = new LaunchTypeChecks(LaunchTypesPanel, v.LaunchTypes);

        // Уже заведённые исполнения этого же шкафа — подсказкой в списке. Пустая строка первой: это
        // полноправное значение «обычная прошивка», и вернуться к нему должно быть чем.
        var executions = new List<string> { "" };
        executions.AddRange(_db.GetExecutionChoices(v.SubtypeId, v.ControllerId)
            .Where(x => !string.Equals(x, v.Execution, StringComparison.Ordinal)));
        if (!string.IsNullOrEmpty(v.Execution)) executions.Insert(1, v.Execution);
        ExecutionCombo.ItemsSource = executions;
        ExecutionCombo.Text = v.Execution;
        RefreshOnDemandHint();

        // Позволяет (пере)выбрать, какой файл внутри загруженной папки открывается по кнопкам карточки
        // — например, при загрузке в папке не было файла с узнаваемым расширением и выбрался не тот
        // (или вообще никакой), либо структура проекта с тех пор изменилась. Строка показывается
        // только если на диске реально лежит ПАПКА: для одиночного файла выбирать нечего.
        if (!string.IsNullOrEmpty(v.DiskPath) && Directory.Exists(v.DiskPath))
        {
            _plcFolder = v.DiskPath;
            _plcHint = ExecutableHintResolver.Normalize(v.ExecutableHint) ?? "";
            PlcExecutableRow.Visibility = Visibility.Visible;
            ExecutablesPanel.Visibility = Visibility.Visible;
        }
        // HMI-файл живёт либо в отдельной папке HMI-проекта (чекбокс «Добавить HMI-проект» при
        // загрузке), либо прямо в папке версии рядом с прошивкой ПЛК — так устроены не только KINCO,
        // а любой проект, где ПЛК и панель собираются в одну папку. Раньше во втором случае строка
        // просто не показывалась, и назначить HMI-файл было нечем — кнопка «Открыть HMI проект»
        // могла опираться только на захардкоженный список KINCO-расширений.
        if (!string.IsNullOrEmpty(v.HmiPath) && Directory.Exists(v.HmiPath))
            _hmiFolder = v.HmiPath;
        else if (_plcFolder is not null)
        {
            _hmiFolder = _plcFolder;
            HmiExecutableLabel.Text = "HMI в папке:";
            // Два разных случая с одинаковым поведением поля, но разным смыслом для модератора:
            // отдельной папки проекта нет вовсе — либо она есть, но записан ОДИН файл (так проекты
            // складывались раньше, и у .fsprj такой файл открывается пустым). Во втором случае
            // выбранный здесь файл ПЕРЕБИВАЕТ записанный путь (см. HmiOpenResolver) — то есть это
            // рабочий способ починки, когда проект панели лежит в самой папке версии; если же он
            // лежал в своей папке, чинить надо полем «HMI-проект» выше, забрав папку целиком.
            HmiExecutableLabel.ToolTip = !string.IsNullOrEmpty(v.HmiPath)
                ? "У этой версии проект панели сохранён на диске ОДНИМ файлом — среда откроет его " +
                  "пустым. Указанный здесь файл из папки версии будет открываться вместо него. Если " +
                  "проект лежит отдельной папкой — выберите его заново полем «HMI-проект» выше, " +
                  "тогда программа заберёт всю папку целиком."
                : "Отдельной папки HMI-проекта у этой версии нет — файл панели можно указать прямо в " +
                  "папке прошивки (в т.ч. во вложенной), тогда в поиске появится кнопка «Открыть HMI проект».";
        }
        if (_hmiFolder is not null)
        {
            _hmiHint = ExecutableHintResolver.Normalize(v.HmiExecutableHint) ?? "";
            HmiExecutableRow.Visibility = Visibility.Visible;
            ExecutablesPanel.Visibility = Visibility.Visible;
        }
        RefreshExecutableTexts();

        // Все диалоги модерации открываются на СЕРВЕРЕ, но каждый — в СВОЕЙ папке (см.
        // SlotStartDirectory): выбирая HMI, модератор попадал в папку прошивки, хотя у версии есть
        // своя «HMI\», и до неё каждый раз приходилось идти руками.
        _ioMapPicker = new FilePickerRow(p => IoMapInput.Text = p, () => IoMapInput.Text = "", folderDialogTitle: "Выбрать папку",
            initialDirectory: () => SlotStartDirectory(HierarchyFolders.IoMap));
        _instrPicker = new FilePickerRow(p => InstructionsInput.Text = p, () => InstructionsInput.Text = "", folderDialogTitle: "Выбрать папку",
            initialDirectory: () => SlotStartDirectory(HierarchyFolders.Instructions));
        _modbusPicker = new FilePickerRow(p => ModbusMapInput.Text = p, () => ModbusMapInput.Text = "", folderDialogTitle: "Выбрать папку",
            initialDirectory: () => SlotStartDirectory(HierarchyFolders.Modbus));
        _hmiPicker = new FilePickerRow(p => { WarnIfHmiSelectionIsDoomed(p); HmiInput.Text = p; }, () => HmiInput.Text = "",
            fileDialogTitle: "Выбрать файл HMI-проекта",
            fileDialogFilter: "HMI-проект (*.fsprj)|*.fsprj|Все файлы (*.*)|*.*",
            folderDialogTitle: "Выбрать папку HMI-проекта",
            initialDirectory: () => SlotStartDirectory(HierarchyFolders.Hmi));
        // Только файл (папку класть в саму папку версии нельзя — она общая для файлов прошивки);
        // фильтр по .lfs/.psl, но с «Все файлы» на случай другого расширения прошивки.
        _plcFilePicker = new FilePickerRow(p => PlcFileInput.Text = p, () => PlcFileInput.Text = "",
            fileDialogTitle: "Выбрать файл прошивки ПЛК",
            fileDialogFilter: "Прошивка ПЛК (*.lfs;*.psl)|*.lfs;*.psl|Все файлы (*.*)|*.*",
            initialDirectory: FirmwareStartDirectory);
        _pslFilePicker = new FilePickerRow(p => PslFileInput.Text = p, () => PslFileInput.Text = "",
            fileDialogTitle: "Выбрать исходник прошивки (.psl)",
            fileDialogFilter: "Исходник Segnetics (*.psl)|*.psl|Все файлы (*.*)|*.*",
            initialDirectory: FirmwareStartDirectory);

        // Блок доп. файлов имеет смысл только когда известно, куда их класть: нужны имена группы/
        // подтипа/контроллера (в записи из поиска их нет — доносим из БД) и доступный сетевой диск.
        if (v.Id is not null)
        {
            var names = _db.GetFwVersionNames(v.Id.Value);
            if (names is not null && !string.IsNullOrEmpty(_services.Cfg.RootPath()))
            {
                _names = names.Value;
                IoMapInput.Text = v.IoMapPath;
                ModbusMapInput.Text = v.ModbusMapPath;
                InstructionsInput.Text = v.InstructionsPath;
                HmiInput.Text = v.HmiPath;
                AttachmentsPanel.Visibility = Visibility.Visible;
                // Удаление инструкции уносит документ с ОБЩЕГО диска и из ОБЩЕГО бакета, и корзины
                // нет ни там, ни там — то же правило, что и у удаления из хранилища: администратору.
                // Модератору отбирать нечего: положить правильный документ поверх неправильного он
                // по-прежнему может, имя у него каноническое (см. InstructionNaming).
                InstructionsDeleteBtn.IsEnabled = IsAdministrator;
                InstructionsScopeBtn.Visibility = Visibility.Visible;
                if (!IsAdministrator)
                    InstructionsDeleteBtn.ToolTip = "Удалять инструкцию может только администратор. " +
                        "Заменить её можно, выбрав правильный документ в поле слева.";
                BuildSubtypeChecks();
                BuildConfigs();
                BuildExtraFiles();
            }
            LoadSearchWeights(v.Id.Value);
        }

        ConfigureFirmwareFileFields();
    }

    /// <summary>С какой папки открывать диалоги выбора файлов в модерации — папка версии НА СЕРВЕРЕ.
    /// Модератор выбирает инструкцию, карты и файл панели из того, что лежит рядом с прошивкой, а
    /// системный диалог по умолчанию открывался в последней локальной папке этой машины. Берём
    /// реальную папку сборки, а не записанный disk_path вслепую: её могли переименовать или перезалить
    /// под другой датой (см. FirmwareDiskPresence.ResolveVersionDir). Не нашли — папка контроллера,
    /// а нет и её — пустая строка, тогда диалог откроется как раньше.</summary>
    private string? ServerStartDirectory()
    {
        if (string.IsNullOrEmpty(_record.DiskPath)) return null;
        return FirmwareDiskPresence.ResolveVersionDir(_record.DiskPath, _record.VersionRaw)
            ?? Path.GetDirectoryName(_record.DiskPath);
    }

    /// <summary>Выбран проект-папка, который придётся копировать одним файлом — открывать его потом
    /// будет нечем (см. HmiProjectFormat.SelectionWarning). Не запрет, а предупреждение: модератор
    /// может знать, что делает, но узнать об этом он должен сейчас, а не от наладчика через неделю.</summary>
    private static void WarnIfHmiSelectionIsDoomed(string path)
    {
        if (HmiProjectFormat.SelectionWarning(path) is { } warning)
            AppMessageBox.Show(warning, "HMI-проект", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>С какой папки открывать диалог КОНКРЕТНОГО вложения. Одной «папки версии» на все поля
    /// не хватает: у перестроенной версии документы лежат каждый в своей подпапке, и диалог выбора
    /// HMI открывался в папке прошивки — «указал, что HMI хранится в папке HMI, а открывается папка
    /// прошивки». Спрашиваем ту же папку, из которой этот документ ЧИТАЕТСЯ (VersionLayout), поэтому у
    /// не переехавшей версии это по-прежнему общая папка контроллера, а не пустая папка внутри версии.
    /// Ничего не нашли — прежнее поведение, папка версии.</summary>
    private string? SlotStartDirectory(string slot)
    {
        var versionDir = ServerStartDirectory();
        if (string.IsNullOrEmpty(versionDir)) return versionDir;
        // ...и у записи, привязывающей прошивку к дополнительному подтипу шкафа, — из её собственной
        // папки, а не из папки того подтипа, чьи файлы она показывает (см. VersionDocFolders).
        var own = _names is { } n
            ? VersionDocFolders.OwnControllerFolderNear(versionDir, n.GroupName, n.SubtypeName, n.ControllerName)
            : null;
        return VersionDocFolders.BestReadFolder(versionDir, own, slot) ?? versionDir;
    }

    /// <summary>То же для файлов самой прошивки: «Прошивка\» у перестроенной версии, папка версии у
    /// прежней.</summary>
    private string? FirmwareStartDirectory()
    {
        var versionDir = ServerStartDirectory();
        if (string.IsNullOrEmpty(versionDir)) return versionDir;
        return VersionLayout.FirmwareFolders(versionDir).FirstOrDefault() ?? versionDir;
    }

    /// <summary>Разводит поля файла прошивки по типу проекта. У Segnetics — «Прошивка ПЛК (.lfs)»
    /// (загрузочный) плюс отдельный «Исходник (.psl)» (не загрузочный): это два разных файла, и
    /// оператор может доложить любой. У остальных остаётся одно поле «Файл прошивки». Тип определяется
    /// тем же признаком, что и карточка в поиске (SegneticsProject.IsRelevant, вызывается только на
    /// чтение): по .lfs/.psl в папке версии, затем по подсказке исполняемого файла, затем по имени
    /// контроллера. Поля имеют смысл только когда показан блок доп. файлов (есть папка версии на
    /// доступном диске) — иначе класть файл всё равно некуда.</summary>
    private void ConfigureFirmwareFileFields()
    {
        if (AttachmentsPanel.Visibility != Visibility.Visible) return;

        bool hasLfs = false, hasPsl = false;
        if (_plcFolder is not null)
        {
            try
            {
                hasLfs = Directory.EnumerateFiles(_plcFolder, "*" + LoaderFiles.LfsExtension).Any();
                hasPsl = Directory.EnumerateFiles(_plcFolder, "*" + LoaderFiles.PslExtension).Any();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        // Имя контроллера в записи из поиска ПУСТОЕ: GetFwVersionById читает fw_versions без join'а к
        // справочнику. Настоящее имя доносится из БД в _names (см. конструктор, тот же источник, что и
        // для блока доп. файлов) — берём его, а _record.CtrlName как запасной вариант для остальных
        // точек открытия диалога. Без этого SMH с пустым CtrlName ошибочно считался бы «без лоадера».
        var controllerName = !string.IsNullOrWhiteSpace(_record.CtrlName)
            ? _record.CtrlName
            : _names?.ControllerName ?? "";

        _isSegnetics = SegneticsProject.IsRelevant(controllerName, _record.ExecutableHint, hasLfs, hasPsl);
        if (!_isSegnetics) return; // не-Segnetics (KINCO и т.п.): одно поле «Файл прошивки», как было

        // Pixel — тоже Segnetics и тоже с исходником .psl, но Segnetics Loader его НЕ грузит: прошивка
        // это сам проект .psl, его открывают в SMLogix. Значит ни отдельного загрузочного .lfs, ни его
        // сборки у Pixel нет — поле остаётся одно («Файл прошивки», сюда кладут .psl), а вместо кнопки
        // «Собрать LFS» показываем, ПОЧЕМУ её нет. Ровно жалоба «на Pixel он зачем-то LFS создал».
        if (!ControllerLoadMethod.SupportsLoader(controllerName))
        {
            if (hasPsl)
            {
                BuildLfsPanel.Visibility = Visibility.Visible;
                BuildLfsBtn.Visibility = Visibility.Collapsed;
                BuildLfsHint.Text = "Pixel не грузится через Segnetics Loader — прошивка это проект " +
                    ".psl, его открывают в SMLogix. Собирать .lfs не нужно.";
            }
            return;
        }

        PlcFileLabel.Text = "Прошивка ПЛК (.lfs):";
        PlcFileLabel.ToolTip = "Загрузочный файл прошивки Segnetics (.lfs) — ложится в папку версии " +
            "рядом с прошивкой. Исходный проект .psl докладывается отдельным полем ниже.";
        PslFilePanel.Visibility = Visibility.Visible;
        // Отсечка ТОЛЬКО по исходнику: без .psl собирать не из чего. Условия «и .lfs ещё нет» здесь
        // больше нет — именно оно и съедало кнопку «Пересобрать LFS из PSL», хотя её сделали
        // постоянной по прямой просьбе: исходник правят, не меняя номера версии, и тогда собранный
        // файл устаревает молча, а пересобрать его нечем. Что показать (собрать, пересобрать или
        // почему нельзя) решает сам RefreshBuildLfs.
        // Зовём ВСЕГДА, а не только когда исходник уже записан у версии: при отсутствии .psl
        // панель теперь не прячется, а объясняет, чего не хватает. Промолчав, она оставляла человека
        // гадать, сломалась ли программа.
        RefreshBuildLfs();
    }

    // ── Сборка .psl → .lfs ────────────────────────────────────────────────────
    // Кнопка нужна ровно для жалобы «программист залил psl, а наладчик при поиске должен уже видеть
    // lfs». Раньше .lfs собирался ТОЛЬКО как побочный эффект заливки в контроллер и оседал в
    // локальной рабочей области заливавшего: на сетевой диск он не попадал, и следующий наладчик на
    // другой машине снова видел один исходник.

    /// <summary>Папка версии на диске — та же, куда модерация докладывает файлы прошивки
    /// (путь мог быть записан коллегой в его форме диска, приводим к нашей).</summary>
    private string VersionFolderOnDisk()
    {
        var folder = FirmwarePathLocalizer.Localize(_record.DiskPath, _services.Cfg.RootPath());
        if (string.IsNullOrEmpty(folder)) return "";
        // disk_path мог указывать на одиночный файл — тогда «папка версии» это его родитель.
        return Directory.Exists(folder) ? folder : Path.GetDirectoryName(folder) ?? "";
    }

    /// <summary>Показывает кнопку сборки, только когда собирать реально есть что и есть куда
    /// положить результат: есть .psl в папке версии на диске и нет .lfs.</summary>
    private void RefreshBuildLfs()
    {
        var decision = LfsConversionService.Decide(VersionFolderOnDisk(), null, _record.ExecutableHint);

        // Кнопка ПОСТОЯННАЯ, а не только когда .lfs ещё нет: исходник правят и не меняя номера
        // версии, и тогда собранный файл устаревает молча. Прячем её лишь там, где собирать
        // физически нечем — нет исходника или недоступна папка версии.
        if (decision.Need is LfsConversionNeed.NoSource or LfsConversionNeed.Unreachable || decision.Plan is null)
        {
            // Панель ОСТАЁТСЯ и говорит, почему собирать нечего. Раньше она просто исчезала, и
            // отличить «нет исходника» от «диск недоступен» и от «сломалось» было невозможно — отсюда и
            // повторяющийся вопрос «куда ОПЯТЬ делась кнопка пересобрать LFS». Кнопка прячется, причина остаётся.
            BuildLfsPanel.Visibility = Visibility.Visible;
            BuildLfsBtn.Visibility = Visibility.Collapsed;
            BuildLfsHint.Text = decision.Need == LfsConversionNeed.Unreachable
                ? "Пересобрать LFS сейчас нельзя: папка версии на сетевом диске недоступна — "
                  + "подключите диск и откройте окно заново."
                : "Пересобрать LFS не из чего: в папке версии нет исходника .psl. "
                  + "Доложите его полем «Исходный проект (.psl)» выше и сохраните.";
            return;
        }

        BuildLfsPanel.Visibility = Visibility.Visible;
        var rebuild = decision.Need == LfsConversionNeed.AlreadyPresent;
        BuildLfsBtn.Content = rebuild ? "Пересобрать LFS из PSL" : "Собрать LFS из PSL";
        BuildLfsHint.Text = rebuild
            ? decision.Message
            : "Собранного .lfs у версии нет — в поиске наладчик видит только исходник.";
    }

    private void BuildLfs_Click(object sender, RoutedEventArgs e)
    {
        var folder = VersionFolderOnDisk();
        var decision = LfsConversionService.Decide(folder, null, _record.ExecutableHint);
        if (decision.Plan is null)
        {
            AppMessageBox.Show(decision.Message, "Сборка LFS", MessageBoxButton.OK, MessageBoxImage.Information);
            RefreshBuildLfs();
            return;
        }

        // Пересборка ПЕРЕЗАПИСЫВАЕТ рабочий файл, которым, возможно, уже пользуются. Спрашиваем
        // явно и показываем, что известно о свежести: даты сборки и исходника лежат в сообщении
        // решения — по ним сразу видно, правили ли .psl после сборки.
        if (decision.Need == LfsConversionNeed.AlreadyPresent)
        {
            var reply = AppMessageBox.Show(
                $"{decision.Message}\n\nСобрать заново и заменить существующий .lfs?\n" +
                "Старый файл будет перезаписан — те, кто уже скачал его, останутся со старым.",
                "Пересобрать LFS", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (reply != MessageBoxResult.Yes) return;
        }

        // Окно сборки немодальное и висит на ГЛАВНОМ окне, а не на этом (см. LoaderDialog.Start):
        // сборка идёт минутами, и держать ради неё открытой модерацию — то же самое запирание
        // программы, от которого мы и уходим. Поэтому модерацию можно закрывать сразу; итог придёт
        // уведомлением, а перезалить или откатить эту версию, пока сборка идёт, не дадут.
        var started = LoaderDialog.StartBuild(this, _services.Cfg, new LoaderJob
        {
            VersionName = _record.VersionRaw,
            SourcePath = decision.Plan.PslPath,
            NetworkFolder = folder,
        }, _host, _services.Operations, built =>
        {
            _ownBuildRunning = false;
            if (!built)
            {
                // Сборка не удалась — вернуть кнопку и честную подсказку. Без этого кнопка оставалась
                // спрятанной, а подпись продолжала уверять, что сборка идёт.
                if (IsLoaded) RefreshBuildLfs();
                return;
            }
            // Окно модерации к этому моменту обычно уже закрыто, и поднятый здесь _lfsBuilt
            // до ReportChanges не доедет — поэтому выдачу поиска сбрасываем сразу сами.
            _lfsBuilt = true;
            _host?.InvalidateSearchResults();
        });
        if (!started)
        {
            RefreshBuildLfs();
            return;
        }
        _ownBuildRunning = true;
        BuildLfsBtn.Visibility = Visibility.Collapsed;
        BuildLfsHint.Text = "Сборка LFS запущена. Это окно можно закрыть — ход виден внизу главного окна, " +
                            "по итогу придёт уведомление.";
    }

    /// <summary>В папке версии появился собранный .lfs — показанная выдача поиска с её строкой
    /// «Файлы: LFS —» больше не актуальна (см. ReportChanges).</summary>
    private bool _lfsBuilt;

    /// <summary>Сборку LFS запустили ИЗ ЭТОГО окна и она ещё идёт.
    ///
    /// ⚠️ Нужно, чтобы «Сохранить» не отказало из-за собственной же сборки. Папка версии занята —
    /// и защита «пока туда пишут, версию менять нельзя» сработала бы на человека, который только что
    /// нажал «Собрать LFS» в этом же окне: описание и теги, набранные до нажатия, потерялись бы при
    /// закрытии. Сборка пишет только .lfs в подпапку «Прошивка», а модерация — документы в свои
    /// подпапки, так что за один файл они не борются.</summary>
    private bool _ownBuildRunning;

    /// <summary>Оболочка для немодальной сборки LFS — см. конструктор.</summary>
    private readonly IAppHost? _host;

    // ── Вес в поиске (по запросам) ────────────────────────────────────────────

    /// <summary>Мутабельная строка редактора веса — record с get-only не годится для правки прямо
    /// в DataGrid.</summary>
    public sealed class WeightRow
    {
        public string QueryKey { get; set; } = "";
        public int Weight { get; set; }
    }

    private readonly System.Collections.ObjectModel.ObservableCollection<WeightRow> _weightRows = new();

    private void LoadSearchWeights(int fwVersionId)
    {
        foreach (var (q, weight) in _db.GetFwUsageQueriesForVersion(fwVersionId))
            _weightRows.Add(new WeightRow { QueryKey = q, Weight = weight });
        WeightGrid.ItemsSource = _weightRows;
        WeightPanel.Visibility = Visibility.Visible;
    }

    private void AddWeightRow_Click(object sender, RoutedEventArgs e)
    {
        WeightGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var row = new WeightRow { QueryKey = "", Weight = 1 };
        _weightRows.Add(row);
        WeightGrid.SelectedItem = row;
        WeightGrid.ScrollIntoView(row);
    }

    private void RemoveWeightRow_Click(object sender, RoutedEventArgs e)
    {
        if (WeightGrid.SelectedItem is WeightRow row) _weightRows.Remove(row);
    }

    private void ClearWeights_Click(object sender, RoutedEventArgs e) => _weightRows.Clear();

    /// <summary>Сохранить ручной вес: приводим строки редактора к нормализованному запросу
    /// (SearchService.UsageKey — тот же ключ, что пишет обычный выбор из поиска, иначе ручной вес не
    /// сложился бы с накопленным счётчиком по тому же запросу), и синхронизируем с БД — убираем
    /// удалённые строки, проставляем новые значения через SetLocalFwWeight (это ВЕС, отдельный от
    /// счётчика открытий: он складывается со счётчиком, а не заменяет его). Пустой запрос пропускаем.</summary>
    private void ApplySearchWeights()
    {
        if (_record.Id is not int id) return;
        WeightGrid.CommitEdit(DataGridEditingUnit.Row, true);

        var desired = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in _weightRows)
        {
            var key = AntarusPoFinder.Core.Services.SearchService.UsageKey(row.QueryKey ?? "");
            if (string.IsNullOrWhiteSpace(key)) continue;
            desired[key] = Math.Max(0, row.Weight); // 0 = убрать вес (SetLocalFwWeight снимет его)
        }

        var existing = _db.GetFwUsageQueriesForVersion(id).Select(r => r.QueryKey).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in existing.Where(k => !desired.ContainsKey(k)))
            _db.SetLocalFwWeight(gone, id, 0);
        foreach (var (key, weight) in desired)
            _db.SetLocalFwWeight(key, id, weight);
    }

    private (string GroupName, string SubtypeName, string ControllerName)? _names;

    // ── Подтипы шкафов ────────────────────────────────────────────────────────

    private readonly Dictionary<int, CheckBox> _subtypeChecks = new();
    private List<EquipmentSubType> _groupSubtypes = new();

    /// <summary>Чекбоксы по всем подтипам ГРУППЫ этой прошивки: отмечены те, под которыми она уже
    /// есть. Отметить чистый подтип — значит СКОПИРОВАТЬ в него прошивку по-настоящему: своя папка,
    /// свои файлы, свой номер версии с префиксом этого подтипа (см. FirmwareSubtypeLinkService).
    ///
    /// Выключены две отметки, и по разным причинам. Основной подтип — потому что в его папке лежат
    /// сами файлы, снять его значило бы удалить прошивку, а не ссылку (для этого есть «Удалить
    /// прошивку»). Подтип, у которого уже есть СВОЯ копия, — потому что это самостоятельная версия со
    /// своим номером, и убирают её как обычную версию, а не галочкой здесь; подпись показывает её
    /// номер, чтобы было видно, куда смотреть. Снимать можно только старые записи-ссылки (общие файлы
    /// плюс ярлык) — их и заводили галочкой.
    ///
    /// Блок не показывается вовсе, если у версии нет папки на диске: копировать тогда нечего.</summary>
    private void BuildSubtypeChecks()
    {
        if (_record.Id is null || string.IsNullOrWhiteSpace(_record.DiskPath)) return;

        var subtype = _db.GetAllEquipmentSubtypes().FirstOrDefault(s => s.Id == _record.SubtypeId);
        if (subtype is null) return;

        _groupSubtypes = _db.GetSubtypesForGroup(subtype.GroupId).Where(s => s.Id is not null).ToList();
        if (_groupSubtypes.Count <= 1) return; // выбирать не из чего — один подтип в группе

        var coverage = FirmwareSubtypeLinkService.Coverage(_db, _record)
            .GroupBy(c => c.SubtypeId)
            .ToDictionary(g => g.Key, g => g.First());

        foreach (var candidate in _groupSubtypes)
        {
            var id = candidate.Id!.Value;
            var isPrimary = id == _record.SubtypeId;
            coverage.TryGetValue(id, out var covered);
            var ownVersion = covered is { IsOwnVersion: true };

            var label = candidate.Name == "—" ? candidate.FolderName : $"{candidate.FolderName} ({candidate.Name})";
            var suffix = isPrimary ? "  —  основной"
                : ownVersion ? $"  —  своя версия {covered!.VersionRaw}"
                : "";
            var cb = new CheckBox
            {
                Tag = id,
                Content = label + suffix,
                FontWeight = isPrimary ? FontWeights.SemiBold : FontWeights.Normal,
                IsChecked = isPrimary || covered is not null,
                IsEnabled = !isPrimary && !ownVersion,
                Margin = new Thickness(4),
                ToolTip = isPrimary
                    ? "Файлы прошивки лежат в папке этого подтипа — отвязать его нельзя"
                    : ownVersion
                        ? $"У этого подтипа уже есть своя копия прошивки — версия {covered!.VersionRaw}. " +
                          "Это самостоятельная версия: убирают её откатом или удалением, а не отсюда."
                        : "Отметить — скопировать прошивку в этот подтип: своя папка, свои файлы, свой номер версии.",
            };
            _subtypeChecks[id] = cb;
            SubtypesCheckPanel.Children.Add(cb);
        }

        SubtypesPanel.Visibility = Visibility.Visible;
    }

    // ── Конфигурации шкафов ───────────────────────────────────────────────────

    /// <summary>Показывает уже заведённые конфигурации в том же построчном виде, которым их вводят
    /// (см. FirmwareConfigService.FormatBulk/ParseBulk). Блок не показывается вовсе, если у версии нет
    /// папки на диске: вариант — это ссылка на ту же самую прошивку, делить ему тогда нечего.
    ///
    /// Показывается САМА прошивка, а не её вариант: у конфигурации своих конфигураций не бывает
    /// (config_name у неё уже занят), и предлагать заводить их «внутри варианта» значило бы плодить
    /// путаницу. Открытая на конфигурации карточка просто правит её теги обычным редактором выше.</summary>
    private void BuildConfigs()
    {
        if (_record.Id is null || string.IsNullOrWhiteSpace(_record.DiskPath)) return;
        if (!string.IsNullOrEmpty(_record.ConfigName))
        {
            ConfigsHint.Text = $"Это конфигурация «{_record.ConfigName}» — её теги правятся редактором выше.";
            ConfigsHint.Visibility = Visibility.Visible;
            ConfigsInput.Visibility = Visibility.Collapsed;
            ConfigsPanel.Visibility = Visibility.Visible;
            return;
        }

        _configsBefore = FirmwareConfigService.Current(_db, _record);
        ConfigsInput.Text = FirmwareConfigService.FormatBulk(_configsBefore);
        ConfigsHint.Text = _configsBefore.Count == 0
            ? "Пока ни одной конфигурации — прошивка находится по своим тегам как обычно."
            : $"Заведено конфигураций: {_configsBefore.Count}.";
        ConfigsPanel.Visibility = Visibility.Visible;
    }

    private List<FirmwareConfigService.FirmwareConfig> _configsBefore = new();

    private void ApplyConfigs()
    {
        if (ConfigsPanel.Visibility != Visibility.Visible || ConfigsInput.Visibility != Visibility.Visible) return;
        if (_record.Id is null) return;

        // Теги самой прошивки могли поменяться прямо в этом же диалоге (редактор выше), а базовые теги
        // подмешиваются в каждую конфигурацию — берём уже НОВОЕ значение, иначе варианты остались бы
        // с прежним набором до следующей правки.
        var primary = new FwVersionRecord
        {
            Id = _record.Id, SubtypeId = _record.SubtypeId, ControllerId = _record.ControllerId,
            EqPrefix = _record.EqPrefix, SubPrefix = _record.SubPrefix,
            HwVersion = _record.HwVersion, SwVersion = _record.SwVersion, DtStr = _record.DtStr,
            VersionRaw = _record.VersionRaw, Filename = _record.Filename,
            DiskPath = _record.DiskPath, LocalPath = _record.LocalPath,
            Description = ResultDescription, Changelog = _record.Changelog,
            LaunchTypes = ResultLaunchTypes, IoMapPath = IoMapInput.Text, InstructionsPath = InstructionsInput.Text,
            ModbusMapPath = ModbusMapInput.Text, HmiPath = HmiInput.Text,
            ExecutableHint = _record.ExecutableHint, HmiExecutableHint = _record.HmiExecutableHint,
            IsOpc = _record.IsOpc, RequestNum = _record.RequestNum, CabinetSn = _record.CabinetSn,
            AuthorId = _record.AuthorId, Status = _record.Status, Released = _record.Released,
            Tags = ResultTags,
        };

        var desired = FirmwareConfigService.ParseBulk(ConfigsInput.Text);
        var result = FirmwareConfigService.Apply(_db, primary, desired);
        if (result.Changed) ConfigResult = result;
    }

    // ── Доп. материалы ────────────────────────────────────────────────────────
    // Свободный список файлов у версии (см. Core/Services/FirmwareExtraFilesService.cs). Строки
    // строятся кодом, а не биндингом: у уже приложенного файла и у ещё не скопированного разный набор
    // кнопок, а править надо оба одинаково — на паре шаблонов DataGrid это вышло бы длиннее.

    /// <summary>Одна строка списка: либо уже приложенный файл (Existing), либо выбранный сейчас и ещё
    /// не скопированный (SourcePath). Removed — строку убрали крестиком; сама операция (снятие записи
    /// и удаление файла) произойдёт только при сохранении, как и всё остальное в этом диалоге.</summary>
    private sealed class ExtraFileRow
    {
        public FwAttachment? Existing;
        public string? SourcePath;
        public ComboBox KindBox = null!;
        public TextBox CommentBox = null!;
        public bool Removed;
    }

    private readonly List<ExtraFileRow> _extraRows = new();
    private List<string> _extraKinds = new();

    private void BuildExtraFiles()
    {
        if (_record.Id is null) return;

        _extraKinds = _db.GetFwAttachmentKinds();
        foreach (var attachment in _db.GetFwAttachments(_record.Id.Value))
            AddExtraFileRow(new ExtraFileRow { Existing = attachment });

        ExtraFilesPanel.Visibility = Visibility.Visible;
    }

    private void AddExtraFileRow(ExtraFileRow row)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var isNew = row.Existing is null;
        var path = row.Existing?.DiskPath ?? row.SourcePath ?? "";
        var name = new TextBlock
        {
            // «(новый)» — чтобы было видно, что файл ещё не на диске и появится там при сохранении.
            Text = isNew ? $"{Path.GetFileName(path)}  (новый)" : row.Existing!.Filename,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 6, 0),
            ToolTip = path,
        };
        Grid.SetColumn(name, 0);
        grid.Children.Add(name);

        // Список редактируемый: свой вид администратор вписывает прямо здесь и он попадает в
        // справочник при сохранении — ровно как новый тег в редакторе тегов выше.
        row.KindBox = new ComboBox
        {
            IsEditable = true,
            ItemsSource = _extraKinds,
            Text = row.Existing?.Kind ?? "",
            Margin = new Thickness(0, 0, 6, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "Вид материала. Можно выбрать из списка или вписать свой — он добавится в справочник.",
        };
        Grid.SetColumn(row.KindBox, 1);
        grid.Children.Add(row.KindBox);

        row.CommentBox = new TextBox
        {
            Text = row.Existing?.Comment ?? "",
            Margin = new Thickness(0, 0, 6, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "Зачем этот файл и что в нём. Этот текст ищется поиском по прошивке.",
        };
        Grid.SetColumn(row.CommentBox, 2);
        grid.Children.Add(row.CommentBox);

        if (!isNew)
        {
            var openBtn = new Button
            {
                Content = "Открыть",
                Style = (Style)FindResource("SecondaryButton"),
                Margin = new Thickness(0, 0, 4, 0),
            };
            openBtn.Click += (_, _) => OpenExtraFile(row.Existing!);
            Grid.SetColumn(openBtn, 3);
            grid.Children.Add(openBtn);
        }

        var removeBtn = new Button
        {
            Content = "✕",
            Style = (Style)FindResource("SecondaryButton"),
            // Подсказка называет ПОСЛЕДСТВИЕ, а не действие. Прежняя («убрать материал от этой
            // версии») звучала как снятие привязки, и было непонятно, что файл при этом уходит и с
            // диска — а он уходит, если больше ни у кого не числится (см.
            // FirmwareExtraFilesService.DeleteFileIfUnused). Из-за этого поштучное удаление файлов
            // считали отсутствующим и просили завести заново.
            ToolTip = isNew
                ? "Не добавлять этот файл"
                : "Убрать этот материал от версии. Файл удалится и с диска, если он больше нигде не числится. Применяется при сохранении.",
        };
        removeBtn.Click += (_, _) =>
        {
            row.Removed = true;
            ExtraFilesList.Children.Remove(grid);
        };
        Grid.SetColumn(removeBtn, 4);
        grid.Children.Add(removeBtn);

        _extraRows.Add(row);
        ExtraFilesList.Children.Add(grid);
    }

    /// <summary>Какие слова-исключения уже действуют на ЭТУ прошивку. Считается тем же правилом,
    /// что и при поиске (FwOnDemandTerms), иначе подсказка врала бы: показывала одно, а прятало
    /// другое.</summary>
    /// <summary>Что действует на ЭТУ прошивку — и весь список слов, чтобы любое можно было убрать.
    ///
    /// Показывать только совпавшее нельзя: слово заводится из карточки, а подействовать может на
    /// соседнюю запись — тогда оно тут же пропадает с глаз, и убрать его негде. Именно на это и
    /// пожаловались. Поэтому подпись говорит про эту прошивку, а список ниже — обо всех словах.</summary>
    private void RefreshOnDemandHint()
    {
        var haystack = string.Join(" ", new[]
        {
            _record.GroupName, _record.SubtypeName, _record.SubtypeFolder, _record.CtrlName,
            _record.Tags, _record.Execution,
        }.Where(x => !string.IsNullOrEmpty(x)));

        var all = _db.GetOnDemandWords();
        var hits = all.Where(w => FwOnDemandTerms.ShouldHide(new[] { w }, haystack, "")).ToList();

        OnDemandWordsHint.Text = all.Count == 0
            ? "Список пуст — все прошивки находятся как обычно. Слово добавляется в общий список и действует на все записи, где встречается как отдельное слово (внутри других слов не срабатывает)."
            : hits.Count == 0
                ? "На эту прошивку сейчас ничего не действует — она находится как обычно. Ниже весь список: слово можно убрать, если завели по ошибке."
                : $"Действует на эту прошивку: {string.Join(", ", hits)} — она попадёт в выдачу, только если в запросе есть одно из этих слов.";

        OnDemandWordsPanel.Children.Clear();
        foreach (var word in all)
        {
            var captured = word;
            var affects = hits.Contains(captured);

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var label = new TextBlock { Text = captured, VerticalAlignment = VerticalAlignment.Center };
            // Слово, которое прячет ИМЕННО ЭТУ прошивку, выделено: иначе в списке из десятка слов не
            // видно, какое из них сейчас мешает.
            if (affects) label.FontWeight = FontWeights.SemiBold;
            row.Children.Add(label);

            var remove = new Button
            {
                Content = "×",
                Style = (Style)FindResource("SecondaryButton"),
                Margin = new Thickness(6, 0, 0, 0),
                Padding = new Thickness(6, 0, 6, 0),
                ToolTip = "Убрать слово из общего списка. Прошивки не меняются — они снова начнут находиться как раньше.",
            };
            remove.Click += (_, _) =>
            {
                _db.DeleteOnDemandWord(captured);
                RefreshOnDemandHint();
            };
            row.Children.Add(remove);

            OnDemandWordsPanel.Children.Add(new Border
            {
                Style = (Style)FindResource("CardBorder"),
                Padding = new Thickness(10, 4, 6, 4),
                Margin = new Thickness(0, 0, 6, 6),
                Child = row,
            });
        }
    }

    private void AddOnDemandWord_Click(object sender, RoutedEventArgs e)
    {
        var word = FwOnDemandTerms.Normalize(OnDemandWordInput.Text);
        if (word.Length == 0) return;
        _db.AddOnDemandWord(word);
        OnDemandWordInput.Clear();
        RefreshOnDemandHint();
    }

    private void OpenExtraFile(FwAttachment attachment)
    {
        var path = FirmwarePathLocalizer.Localize(attachment.DiskPath, _services.Cfg.RootPath());
        if (!File.Exists(path))
        {
            AppMessageBox.Show($"Файл не найден на диске:\n{path}", "Доп. материалы",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppMessageBox.Show(ex.Message, "Доп. материалы", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>Выбор файлов — сразу нескольких: доп. материалы приносят пачкой («руководство, схема
    /// объекта, прошивка ПЛК поставщика»), и заводить их по одному значило бы шесть раз пройти диалог.
    /// Каждый выбранный файл становится ОТДЕЛЬНЫМ вложением со своим видом и комментарием.</summary>
    private void AddExtraFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выбрать доп. материалы",
            Filter = "Все файлы (*.*)|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog() != true) return;
        foreach (var path in dlg.FileNames) AddExtraFileRow(new ExtraFileRow { SourcePath = path });
    }

    private void ExtraFilesDragOver(object sender, DragEventArgs e) => FilePickerRow.HandleDragOver(e);

    private void ExtraFilesDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } paths) return;
        foreach (var path in paths)
        {
            // Папку целиком доп. материалом не делаем: вложение — это один файл со своим видом и
            // комментарием, а «папка» не открывается одной кнопкой и не описывается одной подписью.
            if (Directory.Exists(path))
            {
                AppMessageBox.Show($"«{Path.GetFileName(path)}» — папка. Доп. материалом можно приложить только файл.",
                    "Доп. материалы", MessageBoxButton.OK, MessageBoxImage.Warning);
                continue;
            }
            AddExtraFileRow(new ExtraFileRow { SourcePath = path });
        }
    }

    private void ApplyExtraFiles()
    {
        if (ExtraFilesPanel.Visibility != Visibility.Visible || _names is null || _record.Id is null) return;

        var removed = new List<int>();
        var edits = new List<FirmwareExtraFileEdit>();
        var added = new List<FirmwareExtraFileAdd>();

        foreach (var row in _extraRows)
        {
            var kind = (row.KindBox.Text ?? "").Trim();
            var comment = (row.CommentBox.Text ?? "").Trim();

            if (row.Existing is not null)
            {
                if (row.Removed) removed.Add(row.Existing.Id!.Value);
                else edits.Add(new FirmwareExtraFileEdit(row.Existing.Id!.Value, kind, comment));
                continue;
            }
            if (row.Removed || string.IsNullOrEmpty(row.SourcePath)) continue;
            added.Add(new FirmwareExtraFileAdd(row.SourcePath!, kind, comment));
        }

        if (removed.Count == 0 && added.Count == 0 && edits.Count == 0) return;

        var result = FirmwareExtraFilesService.Apply(_db, _record, _services.Cfg.RootPath(),
            _names.Value.GroupName, _names.Value.SubtypeName, _names.Value.ControllerName,
            _services.CurrentAdLogin, removed, edits, added);
        if (result.Applied.Count > 0 || result.Warnings.Count > 0) ExtraFilesResult = result;
    }

    private void ApplySubtypeLinks()
    {
        if (_subtypeChecks.Count == 0 || _names is null || _record.Id is null) return;

        var desired = _subtypeChecks.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
        var result = FirmwareSubtypeLinkService.Apply(_db, _services.Hierarchy, _services.Cfg.RootPath(),
            _record, _names.Value.GroupName, _names.Value.ControllerName,
            _groupSubtypes, desired);
        if (result.Changed || result.Warnings.Count > 0) SubtypeLinkResult = result;
    }

    private void IoMapBrowseFile_Click(object sender, RoutedEventArgs e) => _ioMapPicker.BrowseFile();
    private void IoMapBrowseFolder_Click(object sender, RoutedEventArgs e) => _ioMapPicker.BrowseFolder();
    private void IoMapClear_Click(object sender, RoutedEventArgs e) => _ioMapPicker.Clear();

    private void ModbusMapBrowseFile_Click(object sender, RoutedEventArgs e) => _modbusPicker.BrowseFile();
    private void ModbusMapBrowseFolder_Click(object sender, RoutedEventArgs e) => _modbusPicker.BrowseFolder();
    private void ModbusMapClear_Click(object sender, RoutedEventArgs e) => _modbusPicker.Clear();

    private void InstructionsBrowseFile_Click(object sender, RoutedEventArgs e) => _instrPicker.BrowseFile();
    private void InstructionsBrowseFolder_Click(object sender, RoutedEventArgs e) => _instrPicker.BrowseFolder();
    private void InstructionsClear_Click(object sender, RoutedEventArgs e) => _instrPicker.Clear();

    /// <summary>Удаление из общего хранилища и с общего диска — право администратора, как и на
    /// странице «Хранилище» (см. HostingView.IsAdministrator).</summary>
    private bool IsAdministrator => Core.Services.AppSessions.IsAdmin(_services.Cfg.CurrentRole());

    /// <summary>«Удалить инструкцию» — то, чего до сих пор не было вовсе: очистка поля
    /// снимала только ССЫЛКУ, а документ оставался и на диске, и на хостинге. Карточка при этом
    /// продолжала показывать «инструкция ✓» (она смотрит на файлы в папке, а не в базу), и по QR со
    /// шкафа открывался «удалённый» документ.
    ///
    /// Действует сразу, а не по «Сохранить»: диалог можно закрыть крестиком, и обещать возможность
    /// передумать там, где её нет, нельзя. Поэтому и подтверждение показывает целиком, что именно
    /// исчезнет, — план считается до вопроса (см. <see cref="InstructionRemoval.Plan"/>).</summary>
    /// <summary>«Ещё версиям…» — выбрать, кому, кроме этой версии, положить тот же документ.
    /// Само копирование здесь НЕ происходит: окно только собирает набор, а кладётся документ при
    /// сохранении, вместе с остальными доп. файлами и в том же фоновом потоке (см.
    /// <see cref="Save_Click"/>). Иначе необратимая работа по общему диску делалась бы до того, как
    /// человек согласился сохранить правку, и «Отмена» переставала бы что-либо отменять.</summary>
    private void InstructionsScope_Click(object sender, RoutedEventArgs e)
    {
        var source = InstructionsInput.Text.Trim();
        if (source.Length == 0 || (!File.Exists(source) && !Directory.Exists(source)))
        {
            AppMessageBox.Show("Сначала выберите документ в поле «Инструкция» — раздавать нечего.",
                "Инструкция другим версиям", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var targets = InstructionBroadcast.Targets(_db, _record, _services.Cfg.RootPath());
        if (targets.Count <= 1)
        {
            AppMessageBox.Show("У этого шкафа других версий нет.",
                "Инструкция другим версиям", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new InstructionScopeDialog(targets, source, _title) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        _instructionScope = dlg.Selected;
        InstructionsScopeBtn.Content = _instructionScope.Count > 0
            ? $"Ещё версиям: {_instructionScope.Count}"
            : "Ещё версиям…";
    }

    /// <summary>Разложить выбранный документ по отмеченным версиям. Зовётся из фонового потока
    /// сохранения — ходит на сетевой диск и на хостинг ровно так же, как обычная догрузка
    /// вложений.</summary>
    private void ApplyInstructionScope(string sourcePath)
    {
        if (_instructionScope.Count == 0 || string.IsNullOrWhiteSpace(sourcePath)) return;
        var result = InstructionBroadcast.Apply(_db, _services.Cfg.RootPath(), sourcePath,
            _instructionScope, _services.Publisher());
        if (result.Applied.Count > 0 || result.Warnings.Count > 0) BroadcastResult = result;
    }

    private void InstructionsDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_record.Id is null || _names is null) return;

        var root = _services.Cfg.RootPath();
        var plan = InstructionRemoval.Plan(_db, _record, root);

        if (plan.NothingToDo)
        {
            AppMessageBox.Show(plan.OnlyStub
                    ? "Инструкции у этой версии нет — в папке лежит только заглушка «Инструкция в разработке». Удалять нечего."
                    : "Инструкции у этой версии нет — ни документа на диске, ни ссылки в базе.",
                "Удаление инструкции", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var reply = AppMessageBox.Show(ConfirmRemovalText(plan), "Удаление инструкции",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        var result = InstructionRemoval.Apply(_db, _record, root, plan,
            _services.StubWriter(), _services.Publisher(), _services.Unpublisher());

        // Поле показывает то, что теперь записано в базе: иначе сохранение диалога положило бы
        // ссылку обратно тем, что осталось в текстовом поле от прошлого состояния.
        InstructionsInput.Text = _record.InstructionsPath;

        var report = string.Join("\n", result.Applied.Select(a => "• " + a));
        if (result.Warnings.Count > 0)
            report = (report.Length > 0 ? report + "\n\n" : "") + string.Join("\n", result.Warnings);

        AppMessageBox.Show(report.Length > 0 ? report : "Ничего не изменилось.", "Удаление инструкции",
            MessageBoxButton.OK, result.Warnings.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    /// <summary>Текст подтверждения. Пишется по плану, а не общими словами: удаление идёт по общему
    /// диску и общему бакету, и человек должен видеть конкретный путь и конкретные последствия — в
    /// том числе то, что файл могут читать соседние версии и тогда он останется на месте.</summary>
    private string ConfirmRemovalText(InstructionRemovalPlan plan)
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine($"Удалить инструкцию у «{_title}»?").AppendLine();

        if (plan.DiskPath is not null)
            text.AppendLine(plan.IsFolder ? $"Папка сканов: {plan.DiskPath}" : $"Документ: {plan.DiskPath}").AppendLine();

        if (plan.Shared)
        {
            text.AppendLine("Этот документ читают и другие версии — папка «Инструкция» у них общая:")
                .AppendLine(string.Join(", ", plan.UsedAlsoBy.Take(5)) +
                            (plan.UsedAlsoBy.Count > 5 ? $" и ещё {plan.UsedAlsoBy.Count - 5}" : ""))
                .AppendLine()
                .AppendLine("С диска он удалён НЕ будет — иначе инструкция пропала бы у всех сразу. " +
                            "У этой версии будет снята только ссылка.");
        }
        else if (plan.DeletesFile)
        {
            text.AppendLine(_services.Unpublisher() is null
                ? "Документ будет удалён с диска. Хостинг не настроен — там ничего не трогаем."
                : "Документ будет удалён с диска и убран с хостинга — ссылка с наклейки перестанет открывать его.");
            text.AppendLine("На его место ляжет заглушка «Инструкция в разработке», чтобы ссылка с наклейки " +
                            "продолжала открываться.");
            text.AppendLine().AppendLine("Отменить нельзя: корзины нет ни на диске, ни в хранилище.");
        }
        else
        {
            text.AppendLine("Документа на диске нет — будет снята только ссылка в базе.");
        }

        if (plan.UnlinkIds.Count > 1)
            text.AppendLine().AppendLine($"Ссылка снимется у {plan.UnlinkIds.Count} записей: у этой версии и у её " +
                                         "копий по подтипам шкафа и конфигураций — файлы у них общие.");

        return text.ToString().TrimEnd();
    }

    private void HmiBrowseFile_Click(object sender, RoutedEventArgs e) => _hmiPicker.BrowseFile();
    private void HmiBrowseFolder_Click(object sender, RoutedEventArgs e) => _hmiPicker.BrowseFolder();
    private void HmiClear_Click(object sender, RoutedEventArgs e) => _hmiPicker.Clear();

    private void PlcFileBrowse_Click(object sender, RoutedEventArgs e) => _plcFilePicker.BrowseFile();
    private void PlcFileClear_Click(object sender, RoutedEventArgs e) => _plcFilePicker.Clear();

    private void PslFileBrowse_Click(object sender, RoutedEventArgs e) => _pslFilePicker.BrowseFile();
    private void PslFileClear_Click(object sender, RoutedEventArgs e) => _pslFilePicker.Clear();

    /// <summary>Приложить выбранные файлы. Работа тут ДИСКОВАЯ И СЕТЕВАЯ: копирование на сетевую
    /// шару, сборка PDF из docx (запуск Word или LibreOffice) и выкладка в хранилище на хостинге —
    /// секунды в лучшем случае и минуты на тяжёлом скане по слабому каналу.
    ///
    /// Поэтому зовётся она с ФОНОВОГО потока (см. <see cref="Save_Click"/>), а не прямо из
    /// обработчика кнопки. Отсюда и разделение: поля формы читаются на потоке интерфейса
    /// (<see cref="BuildAttachmentsRequest"/>), а работа делается отдельно — трогать TextBox из
    /// фонового потока нельзя.</summary>
    private FirmwareAttachmentsRequest? BuildAttachmentsRequest()
    {
        if (_names is null || _record.Id is null) return null;
        var request = new FirmwareAttachmentsRequest
        {
            RootPath = _services.Cfg.RootPath(),
            // Доложенная позже инструкция обязана лечь туда же, куда легла бы приложенная сразу, —
            // в том числе и на хостинг (см. FirmwareAttachmentsRequest).
            InstructionPublisher = _services.Publisher(),
            GroupName = _names.Value.GroupName,
            SubtypeName = _names.Value.SubtypeName,
            ControllerName = _names.Value.ControllerName,
            IoMapSourcePath = IoMapInput.Text.Trim(),
            ModbusMapSourcePath = ModbusMapInput.Text.Trim(),
            InstructionsSourcePath = InstructionsInput.Text.Trim(),
            HmiSourcePath = HmiInput.Text.Trim(),
            PlcFileSourcePath = PlcFileInput.Text.Trim(),
            // .psl-поле только у Segnetics; у остальных оно скрыто и в запрос не идёт.
            PslFileSourcePath = PslFilePanel.Visibility == Visibility.Visible ? PslFileInput.Text.Trim() : null,
        };
        return request;
    }

    private void ApplyAttachments(FirmwareAttachmentsRequest? request)
    {
        if (request is null) return;
        var result = FirmwareAttachmentsService.Apply(_db, _services.Hierarchy, _record, request,
            new Services.ShortcutCreator(), _services.StubWriter());
        if (result.Applied.Count > 0 || result.Warnings.Count > 0) AttachmentsResult = result;
    }

    private void RefreshExecutableTexts()
    {
        PlcExecutableText.Text = string.IsNullOrEmpty(_plcHint) ? NoExecutableText : _plcHint;
        HmiExecutableText.Text = string.IsNullOrEmpty(_hmiHint) ? NoExecutableText : _hmiHint;
    }

    private void PickPlcExecutable_Click(object sender, RoutedEventArgs e)
    {
        if (_plcFolder is null) return;
        var picked = PickFileDialog.PickRelative(this, "Исполняемый файл прошивки ПЛК",
            "Какой файл открывать по кнопке «Открыть прошивку ПЛК»?\nДвойной клик по папке — зайти внутрь.",
            _plcFolder, _plcHint);
        if (picked.Outcome == PickFileOutcome.Cancelled) return;
        _plcHint = picked.RelativePath ?? "";
        RefreshExecutableTexts();
    }

    private void PickHmiExecutable_Click(object sender, RoutedEventArgs e)
    {
        if (_hmiFolder is null) return;
        var picked = PickFileDialog.PickRelative(this, "Исполняемый файл HMI-проекта",
            "Какой файл открывать по кнопке «Открыть HMI проект»?\nДвойной клик по папке — зайти внутрь.",
            _hmiFolder, _hmiHint);
        if (picked.Outcome == PickFileOutcome.Cancelled) return;
        _hmiHint = picked.RelativePath ?? "";
        RefreshExecutableTexts();
    }

    /// <summary>async void здесь — обычный для WPF случай обработчика события: ждать сохранение
    /// некому, а окно на время работы держится собственным индикатором занятости. Исключения из
    /// ApplyAttachments наружу не выходят — сервис возвращает их предупреждениями (см.
    /// FirmwareAttachmentsResult.Warnings), которые показывает ReportAttachments.</summary>
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        // Сохранение модерации докладывает файлы В ПАПКУ ВЕРСИИ (вложения, заглушки, PDF на хостинг).
        // Пока туда же пишет сборка LFS или заливка, делать это нельзя — два писателя в одну папку.
        // Проверка стоит на сохранении, а не на открытии окна: смотреть карточку и разбираться, что
        // сейчас происходит, никто не мешает.
        if (!_ownBuildRunning &&
            BusySubjectGuard.Blocked(_services, _record.DiskPath, "Модерация прошивки")) return;

        ResultDescription = DescriptionInput.Text.Trim();
        // null, когда поля на форме нет: передать пустую строку значило бы стереть уже записанное
        // исходное название у того, кто просто открыл модерацию в рабочей версии.
        ResultSourceName = SourceNamePanel.Visibility == Visibility.Visible ? SourceNameInput.Text.Trim() : null;
        var tags = TagsEditor.Tags;
        foreach (var tag in tags) _db.AddTag(tag);
        ResultTags = AntarusPoFinder.Core.Services.TagString.Join(tags);
        ResultLaunchTypes = _checks.Selected;
        ResultExecution = FwExecution.Normalize(ExecutionCombo.Text);
        if (_plcFolder is not null) ResultExecutableHint = _plcHint;
        if (_hmiFolder is not null) ResultHmiExecutableHint = _hmiHint;
        // Приложение файлов — единственный шаг сохранения, который ходит на сетевую шару и на
        // хостинг, и потому единственный, который здесь уводится с потока интерфейса. Раньше он шёл
        // прямо тут, и выкладка инструкции (синхронная поверх асинхронной, см. S3Client) вешала окно
        // насмерть: «когда в модерации прошивки указываю инструкцию, всё зависает и инструкция не
        // публикуется». Взаимную блокировку починил ConfigureAwait(false) в S3Client, но само
        // ожидание никуда не делось — минуту неподвижного окна человек всё равно читает как
        // зависание, поэтому оно идёт в фоне и под индикатором занятости.
        var attachments = BuildAttachmentsRequest();
        if (attachments is not null)
        {
            var scopeSource = InstructionsInput.Text.Trim();
            using (_host?.BeginBusy("Прикладываем файлы…"))
                await Task.Run(() =>
                {
                    ApplyAttachments(attachments);
                    // После ApplyAttachments, а не до: та кладёт документ САМОЙ версии. Раздача берёт
                    // исходный файл, выбранный человеком, поэтому порядок на результат не влияет —
                    // но отчёт идёт сверху вниз «сначала эта версия, потом остальные», как человек об
                    // этом и думает.
                    ApplyInstructionScope(scopeSource);
                });
        }

        ApplyExtraFiles();
        ApplySubtypeLinks();
        // После ApplySubtypeLinks и после того, как ResultTags/ResultDescription уже посчитаны: базовые
        // теги прошивки подмешиваются в каждую конфигурацию, и брать их надо уже НОВЫМИ.
        ApplyConfigs();
        ApplySearchWeights();
        SetOutcome(true);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => SetOutcome(false);

    /// <summary>Чем кончилась правка. Держим у себя, а в <see cref="Window.DialogResult"/> кладём,
    /// только когда окно действительно открыто через ShowDialog и ещё не закрыто.
    ///
    /// ⚠️ Зачем это нужно. Save_Click — async void: внутри он ждёт прикладывание файлов
    /// (<c>await Task.Run</c>), и за это время человек успевает закрыть окно крестиком или Escape.
    /// Продолжение после await приходит уже в ЗАКРЫТОЕ окно, и присваивание DialogResult там
    /// бросает InvalidOperationException, который некому поймать: обработчик async void, значит
    /// исключение уходит в необработанные и роняет программу. Именно так это и выглядело —
    /// семь автоматических отчётов о падении с одним и тем же стеком
    /// EditFirmwareDialog.Save_Click (например, тикеты 010a75cb, 57e0fcad, 9941e16e).
    ///
    /// Сохранение к этому моменту уже прошло: данные на месте, теряется только ответ окна
    /// вызывающему. Это лучше, чем падение всей программы.</summary>
    private bool _shownAsDialog;
    private bool _closed;

    /// <summary>Единственный поддерживаемый способ открыть окно: прячет <see cref="Window.ShowDialog"/>
    /// ради отметки «нас открыли модально».</summary>
    public new bool? ShowDialog()
    {
        _shownAsDialog = true;
        return base.ShowDialog();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        base.OnClosed(e);
    }

    private void SetOutcome(bool saved)
    {
        if (_closed) return;
        if (_shownAsDialog) DialogResult = saved;
        else Close();
    }

    /// <summary>Сохранить то, что диалог НЕ применил сам (описание, теги, типы пуска, подсказки «чем
    /// открывать»), и следом рассказать обо всём остальном. Отдельным методом, потому что оба шага
    /// нужны везде, откуда диалог открывается (поиск, новые версии, модерация), и разъехаться им
    /// нельзя: забытый UpdateFwVersion — это молча потерянная правка тегов.</summary>
    public static void ApplyResult(EditFirmwareDialog dlg, AppServices services, IAppHost host, int versionId)
    {
        services.Db.UpdateFwVersion(versionId, dlg.ResultDescription, dlg.ResultTags, dlg.ResultLaunchTypes,
            dlg.ResultHmiExecutableHint, dlg.ResultExecutableHint, dlg.ResultExecution,
            dlg.ResultSourceName);
        ReportChanges(dlg, host);
    }

    /// <summary>Всё, что диалог применил сам (доп. файлы и подтипы) — одним вызовом на все четыре
    /// места, откуда он открывается.</summary>
    public static void ReportChanges(EditFirmwareDialog dlg, IAppHost host)
    {
        ReportAttachments(dlg.AttachmentsResult, host);
        ReportBroadcast(dlg.BroadcastResult, host);
        ReportExtraFiles(dlg, host);
        ReportSubtypes(dlg.SubtypeLinkResult, host);
        ReportConfigs(dlg, host);
        ReportMetadataEdits(dlg, host);
        if (dlg._lfsBuilt) host.InvalidateSearchResults();
    }

    /// <summary>Итог правки набора конфигураций шкафа. Кладётся и в накопитель синхронизации — иначе
    /// заготовленный ряд комплектаций остался бы в локальной базе и коллеги по названиям этих шкафов
    /// ничего бы не нашли (та же причина, что и у ReportMetadataEdits ниже). Выдачу поиска сбрасываем:
    /// конфигурации — полноправные строки поиска, их набор только что изменился.</summary>
    private static void ReportConfigs(EditFirmwareDialog dlg, IAppHost host)
    {
        var r = dlg.ConfigResult;
        if (r is null || !r.Changed) return;

        var parts = new List<string>();
        if (r.Added.Count > 0) parts.Add($"добавлено {r.Added.Count}");
        if (r.Updated.Count > 0) parts.Add($"изменено {r.Updated.Count}");
        if (r.Removed.Count > 0) parts.Add($"убрано {r.Removed.Count}");

        var what = $"{dlg._title}: конфигурации шкафов — {string.Join(", ", parts)}";
        host.ShowStatus(what, category: NotificationCategory.FirmwareCatalogChanged);
        host.PushCatalogChange(what, dlg._record.Id?.ToString() ?? "", NotificationCategory.FirmwareCatalogChanged);
        host.InvalidateSearchResults();
    }

    /// <summary>Описание/теги/типы пуска применяет ВЫЗЫВАЮЩИЙ код (UpdateFwVersion), но до сих пор
    /// эти правки нигде не отмечались как изменение справочника: накопитель синхронизации
    /// (SyncPendingChange) о них не узнавал, плашка «Отправить всё» не поднималась — и поставленный
    /// тег («точное название шкафа») так и оставался в локальной базе. Отсюда жалоба «добавил тег,
    /// а коллега по нему прошивку не находит»: изменение просто не уезжало на диск. Отмечаем правку
    /// здесь, одним местом на все четыре точки открытия диалога. Теги/типы пуска сравниваем
    /// множествами — порядок значения не имеет.</summary>
    private static void ReportMetadataEdits(EditFirmwareDialog dlg, IAppHost host)
    {
        var o = dlg._record;
        var tagsBefore = new HashSet<string>(TagString.Parse(o.Tags), StringComparer.OrdinalIgnoreCase);
        var tagsAfter = new HashSet<string>(TagString.Parse(dlg.ResultTags), StringComparer.OrdinalIgnoreCase);
        bool tagsChanged = !tagsBefore.SetEquals(tagsAfter);
        bool descChanged = (o.Description ?? "") != (dlg.ResultDescription ?? "");
        bool launchChanged = !new HashSet<string>(o.LaunchTypes ?? new(), StringComparer.OrdinalIgnoreCase)
            .SetEquals(dlg.ResultLaunchTypes);
        if (!tagsChanged && !descChanged && !launchChanged) return;

        var parts = new List<string>();
        if (tagsChanged) parts.Add(DescribeTagChange(tagsBefore, tagsAfter));
        if (descChanged) parts.Add("изменено описание");
        if (launchChanged) parts.Add("изменены типы пуска");

        // Куда именно — человекопонятным именем прошивки (см. _title), а не номером версии.
        var what = $"{dlg._title}: {string.Join("; ", parts)}";
        host.ShowStatus(what, category: NotificationCategory.FirmwareCatalogChanged);
        // subjectKey = FwVersionId — чтобы карточка именно этой прошивки в выдаче показала «правки ещё
        // не на диске», пока «Отправить всё» не унесёт накопитель (см. FirmwareCardFlags.TagsPending).
        host.PushCatalogChange(what, o.Id?.ToString() ?? "", NotificationCategory.FirmwareCatalogChanged);
        // Правка тегов/описания могла поменять и порядок/состав поисковой выдачи.
        host.InvalidateSearchResults();
    }

    /// <summary>«теги добавлены: 2 насоса, жокей; убраны: черновик» — вместо прежнего безликого
    /// «изменены теги». Именно этого не хватало в уведомлении и в списке «готово к отправке»:
    /// увидев там одну строку, невозможно было понять, что именно уедет коллегам.
    ///
    /// Порядок сохраняется алфавитный — набор тегов множество, «как ввели» тут смысла не несёт.</summary>
    private static string DescribeTagChange(HashSet<string> before, HashSet<string> after) =>
        Services.TagChangeText.Describe(before, after);

    /// <summary>Итог правки доп. материалов. Кладётся и в накопитель синхронизации: вложение уезжает
    /// коллегам своей секцией общего конфига, и пока накопитель не отправлен, у них его нет — та же
    /// причина, что у ReportMetadataEdits ниже. Выдачу поиска сбрасываем: вид и комментарий вложения
    /// участвуют в поиске по прошивке, а значит выдача могла измениться.</summary>
    private static void ReportExtraFiles(EditFirmwareDialog dlg, IAppHost host)
    {
        var result = dlg.ExtraFilesResult;
        if (result is null) return;

        if (result.Applied.Count > 0)
        {
            var what = $"{dlg._title}: доп. материалы — {string.Join(", ", result.Applied)}";
            host.ShowStatus(what, category: NotificationCategory.FirmwareCatalogChanged);
            host.PushCatalogChange(what, dlg._record.Id?.ToString() ?? "", NotificationCategory.FirmwareCatalogChanged);
            host.InvalidateSearchResults();
        }
        if (result.Warnings.Count > 0)
            AppMessageBox.Show(string.Join("\n", result.Warnings), "Доп. материалы",
                MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static void ReportSubtypes(FirmwareSubtypeLinkService.ApplyResult? result, IAppHost host)
    {
        if (result is null) return;
        var parts = new List<string>();
        if (result.Added.Count > 0) parts.Add("добавлены: " + string.Join(", ", result.Added));
        if (result.Removed.Count > 0) parts.Add("убраны: " + string.Join(", ", result.Removed));
        if (parts.Count > 0)
        {
            host.ShowStatus("Подтипы прошивки — " + string.Join("; ", parts),
                category: NotificationCategory.FirmwareCatalogChanged);
            // Записей прошивок стало больше/меньше — показанная выдача поиска больше не актуальна
            // (см. IAppHost.InvalidateSearchResults: сама она не перезапускается).
            host.InvalidateSearchResults();
        }
        if (result.Warnings.Count > 0)
            AppMessageBox.Show(string.Join("\n", result.Warnings), "Подтипы прошивки",
                MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>Общая для всех четырёх мест, откуда открывается этот диалог, реакция на догрузку
    /// доп. файлов: что реально доложено — в статус, что не получилось — отдельным окном (иначе
    /// проблема с одним файлом молча растворилась бы в тосте про теги).</summary>
    /// <summary>Итог раздачи инструкции соседним версиям. Отдельно от ReportAttachments: там речь об
    /// ЭТОЙ версии, а здесь — о чужих папках на общем диске, и смешивать их в одну строку значит
    /// прятать вторую за первой.</summary>
    public static void ReportBroadcast(InstructionBroadcastResult? result, IAppHost host)
    {
        if (result is null) return;
        if (result.Applied.Count > 0)
        {
            var replaced = result.Replaced.Count > 0 ? $" (с заменой прежней: {result.Replaced.Count})" : "";
            host.ShowStatus($"Инструкция положена ещё версиям: {string.Join(", ", result.Applied)}{replaced}",
                category: NotificationCategory.FirmwareCatalogChanged);
        }
        if (result.Warnings.Count > 0)
            AppMessageBox.Show("Не всем версиям получилось положить инструкцию:\n" +
                               string.Join("\n", result.Warnings),
                "Инструкция другим версиям", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    public static void ReportAttachments(FirmwareAttachmentsResult? result, IAppHost host)
    {
        if (result is null) return;
        if (result.Applied.Count > 0)
            host.ShowStatus("Доп. файлы обновлены: " + string.Join(", ", result.Applied),
                category: NotificationCategory.FirmwareCatalogChanged);
        if (result.Warnings.Count > 0)
            AppMessageBox.Show("Не удалось приложить:\n" + string.Join("\n", result.Warnings),
                "Доп. файлы", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
