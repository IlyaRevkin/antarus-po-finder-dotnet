using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

public partial class UploadView : UserControl
{
    private readonly AppServices _services;
    private readonly IAppHost _host;

    private List<EquipmentGroup> _groups = new();
    private List<ControllerModification> _mods = new();
    private string? _srcPath;
    private int? _autoDetectedModId;
    private string? _executableHint;

    /// <summary>Что оператор выбрал в папке-источнике (FolderContentsDialog): относительный путь
    /// файла прошивки и что взять рядом с ним. Пусто — источником была не папка либо выбор не
    /// делался, и папка копируется целиком, как раньше (см. FirmwareUploadRequest.SourceMainFile).</summary>
    private string? _folderMainFile;
    private List<string> _folderExtraFiles = new();

    private string? _hmiPath;
    private string? _hmiExecutableHint;

    /// <summary>Бета: единая drag&amp;drop-зона ПЛК+HMI вместо двух раздельных (см. ConfigService.
    /// UnifiedPlcHmiZoneEnabled, Настройки → Общие → ЗАГРУЗКА). Перечитывается в ReloadCombos при
    /// каждом открытии этой страницы — переключение настройки применяется не мгновенно, а при
    /// следующем возврате на «Загрузка прошивки» (см. ApplyUnifiedZoneMode).</summary>
    private bool _unifiedZoneMode;

    /// <summary>Recognized firmware-project extensions per field — used only to decide whether a
    /// picked FOLDER needs the operator to disambiguate which file inside is the executable (see
    /// PromptExecutableHint). Single-file picks never need this: the file itself is unambiguous.</summary>
    private static readonly string[] MainExecutableExts = { ".psl", ".lfs", ".kpr", ".kpj", ".dpj" };
    private static readonly string[] HmiExecutableExts = { ".fsprj" };
    private readonly LaunchTypeChecks _launchChecks;

    // Плитки-слоты доп.файлов (Карта ВВ/Карта modbus/Инструкция) — см. FileSlotController и стиль
    // FileSlot в Styles.xaml. Каждая связывает Border-плитку в XAML с соответствующим скрытым
    // TextBox (IoMapInput/ModbusMapInput/InstructionsInput), который остаётся единственным
    // носителем пути для FirmwareUploadService.
    private readonly FileSlotController _ioMapSlot;
    private readonly FileSlotController _modbusMapSlot;
    private readonly FileSlotController _instrSlot;
    private readonly FilePickerRow _hmiPicker;

    private record ReservationOption(string Label, FwVersionReservation? Reservation);

    /// <summary>Строка списка «Базовая версия» у ОПЦ: подпись для человека и сам номер sw, который
    /// достанется ОПЦ-версии. Хранится именно sw, а не вся запись, — больше от основы ничего и не
    /// берётся (файлы у ОПЦ свои, папка своя, см. FirmwareUploadRequest.OpcBaseSwVersion).</summary>
    private record OpcBaseOption(string Label, int SwVersion, string Number);

    /// <summary>See SearchView.OnboardingTarget for why this exists — same reasoning.</summary>
    public FrameworkElement? OnboardingTarget(string key) => key switch
    {
        "dropzone" => DropZone,
        "opc" => ExpandOpcSectionAndReturnTarget(),
        "reserve" => ReserveVersionBtn,
        _ => null,
    };

    /// <summary>"ОПЦИИ ВЕРСИИ" — часть единого свёрнутого по умолчанию раздела "ДОП. ФАЙЛЫ И ДОП.
    /// НАСТРОЙКИ" (см. UploadView.xaml, ExtrasExpander — раньше был отдельный VersionOptionsExpander,
    /// объединены при переходе на плитки доп.файлов). OnboardingOverlay пропускает шаг, если у цели
    /// ActualWidth==0 (см. OnboardingOverlay.ShowStep), а свёрнутая панель именно так себя и ведёт.
    /// Разворачиваем перед показом шага и форсируем layout, чтобы ActualWidth уже был посчитан к
    /// моменту, когда overlay его прочитает.</summary>
    private FrameworkElement ExpandOpcSectionAndReturnTarget()
    {
        ExtrasExpander.IsExpanded = true;
        ExtrasExpander.UpdateLayout();
        return VersionOptionsPanel;
    }

    public UploadView(AppServices services, IAppHost host)
    {
        InitializeComponent();
        _services = services;
        _host = host;

        _launchChecks = new LaunchTypeChecks(LaunchTypesPanel);
        // Звёздочка в подписи означает «без этого не пустит»; там, где тип пуска стал
        // необязательным (бета, см. FirmwareUploadService.LaunchTypeRequired), она врала бы.
        if (!FirmwareUploadService.LaunchTypeRequired) LaunchTypesHeader.Text = "ТИП ПУСКА";
        // ⚠️ НОМЕР ПО ВРУЧНУЮ — ТОЛЬКО В БЕТЕ. Разбирать номер со счётчиком-буквой («A0000») умеют
        // обе сборки (SwNumberCode лежит в Core — иначе прошивка, заведённая в бете, приехала бы к
        // коллеге с рабочей версией нечитаемой), а вот ЗАВОДИТЬ такие номера пока можно только в
        // бете; то же правило продублировано в FirmwareUploadService.Prepare.
        // Исходное название спрашиваем там же, где оно обязательно, — одно правило на форму и на
        // проверку (FirmwareUploadService.SourceNameRequired), чтобы звёздочка и отказ не разъехались.
        if (FirmwareUploadService.SourceNameRequired) SourceNamePanel.Visibility = Visibility.Visible;
        // ⚠️ РАЗВИЛКА «новая версия / конфигурация исполнения» — ТОЛЬКО В БЕТЕ. В рабочей версии
        // панели нет, ModeExecutionRadio невыбран, ExecutionBuildMode всегда false, и форма работает
        // ровно как до задачи — вместе со старым полем «Исполнение», которое заводит отдельную версию.
        if (Core.Domain.AppIdentity.IsBeta)
        {
            UploadModePanel.Visibility = Visibility.Visible;
            // Старое поле «Исполнение» и новая развилка противоречат друг другу: одно заводит
            // отдельную версию, другая кладёт конфигурацию в существующую. В бете остаётся второе.
            LegacyExecutionPanel.Visibility = Visibility.Collapsed;
        }

        _ioMapSlot = new FileSlotController(IoMapSlot, IoMapSlotText, IoMapSlotClear, IoMapInput, "+ файл",
            fileDialogTitle: "Выбрать файл — карта ВВ", folderDialogTitle: "Выбрать папку — карта ВВ");
        _modbusMapSlot = new FileSlotController(ModbusMapSlot, ModbusMapSlotText, ModbusMapSlotClear, ModbusMapInput, "+ файл",
            fileDialogTitle: "Выбрать файл — карта modbus", folderDialogTitle: "Выбрать папку — карта modbus");
        _instrSlot = new FileSlotController(InstructionsSlot, InstructionsSlotText, InstructionsSlotClear, InstructionsInput, "+ файл",
            fileDialogTitle: "Выбрать файл — инструкция", folderDialogTitle: "Выбрать папку — инструкция");
        _hmiPicker = new FilePickerRow(OnHmiPathPicked, ClearHmi,
            fileDialogTitle: "Выбрать файл HMI-проекта",
            fileDialogFilter: "HMI-проект (*.fsprj)|*.fsprj|Все файлы (*.*)|*.*",
            folderDialogTitle: "Выбрать папку HMI-проекта",
            combineMultiple: paths => StageMultiple(paths, "HMI-проекта"));

        Loaded += (_, _) => ReloadCombos();
        TagsEditor.Configure(System.Array.Empty<string>(), () => _services.Db.GetAllTags());

        // Стрелка/подсказка в заголовке ExtrasExpander (см. UploadView.xaml) должны отражать
        // текущее состояние — "▸ ...нажмите, чтобы развернуть" пока свёрнуто, "▾ ...нажмите, чтобы
        // свернуть" когда раскрыт. Обычный WPF Expander такое умеет через встроенный шеврон, но
        // здесь заголовок — наш собственный Border/StackPanel (шеврон SectionExpander слишком мелкий,
        // пользователь на живом прогоне не заметил, что заголовок кликабелен), поэтому переключаем
        // вручную по событиям Expanded/Collapsed.
        ExtrasExpander.Expanded += (_, _) => SetExtrasHeaderState(expanded: true);
        ExtrasExpander.Collapsed += (_, _) => SetExtrasHeaderState(expanded: false);
    }

    private void SetExtrasHeaderState(bool expanded)
    {
        ExtrasHeaderArrow.Text = expanded ? "▾" : "▸";
        ExtrasHeaderHint.Text = expanded ? "  —  нажмите, чтобы свернуть" : "  —  нажмите, чтобы развернуть";
    }

    // ── Combo population / reload ────────────────────────────────────────────

    /// <summary>Страница живёт в кэше между переходами (MainWindowViewModel._pageCache) — без явного
    /// перечитывания в комбобоксах остаются справочники на момент её первой отрисовки. Отсюда и
    /// «удалил мусорный тип шкафа в Настройках, а в Загрузке он всё ещё есть»: в Настройках список
    /// перечитывается после каждой правки, а здесь — нет.</summary>
    public void RefreshIfActive() => ReloadCombos();

    private void ReloadCombos()
    {
        var prevGroupId = (GroupCombo.SelectedItem as EquipmentGroup)?.Id;
        var prevModId = (CtrlCombo.SelectedItem as ControllerModification)?.Id;

        // No previous selection (first load of the page) leaves the combo EMPTY (-1), not auto-
        // picked to the first item — autodetect may fail to match a file (wrong/unknown model), and
        // a silently pre-selected group/controller meant it was easy to upload under the wrong one
        // without noticing. The user must pick explicitly.
        _groups = _services.Db.GetAllEquipmentGroups();
        GroupCombo.ItemsSource = _groups;
        GroupCombo.SelectedIndex = prevGroupId is not null
            ? Math.Max(0, _groups.FindIndex(g => g.Id == prevGroupId))
            : -1;

        _mods = _services.Db.GetAllModifications();
        CtrlCombo.ItemsSource = _mods;
        CtrlCombo.SelectedIndex = prevModId is not null
            ? Math.Max(0, _mods.FindIndex(m => m.Id == prevModId))
            : -1;

        PopulateSubtypes();
        OnCtrlChanged();
        ApplyUnifiedZoneMode();
    }

    // ── Единая зона ПЛК+HMI (бета) ───────────────────────────────────────────

    /// <summary>Переключает видимость раздельных зон (ClassicZonesPanel) и единой зоны
    /// (UnifiedZonePanel) по текущему значению настройки. Вызывается из ReloadCombos — то есть при
    /// каждом заходе на страницу «Загрузка прошивки» (см. MainWindowViewModel.Navigate →
    /// UploadView.RefreshIfActive), а не только один раз при создании страницы — иначе переключение
    /// галочки в Настройках не подхватилось бы без перезапуска приложения.</summary>
    private void ApplyUnifiedZoneMode()
    {
        _unifiedZoneMode = _services.Cfg.UnifiedPlcHmiZoneEnabled();
        ClassicZonesPanel.Visibility = _unifiedZoneMode ? Visibility.Collapsed : Visibility.Visible;
        UnifiedZonePanel.Visibility = _unifiedZoneMode ? Visibility.Visible : Visibility.Collapsed;
        UpdateUnifiedPreview();
    }

    /// <summary>Кого дальше пойдёт HmiSourcePath — эффективный признак «HMI включён», единый для
    /// обоих режимов. В раздельном режиме источник истины — галочка HmiCheck (как и раньше); в
    /// единой зоне отдельной галочки нет вовсе, HMI считается включённым, если единая зона что-то
    /// распознала как HMI-проект (_hmiPath не пуст). Используется и в BuildUploadRequest, и в
    /// Upload_Click (сообщение «HMI не грузится отдельно»), чтобы оба места не разъезжались.</summary>
    private bool HmiEnabledEffective => _unifiedZoneMode ? !string.IsNullOrEmpty(_hmiPath) : HmiCheck.IsChecked == true;

    /// <summary>Что показано в двух строках-превью единой зоны (распознано как ПЛК / распознано как
    /// HMI) — вызывается после каждого распределения файла и при переключении режима/сбросе формы.
    /// Не путать с UpdatePreview() выше — тот считает путь на сетевом диске для итоговой прошивки,
    /// этот — просто отражает текущее содержимое _srcPath/_hmiPath в самой единой зоне.</summary>
    private void UpdateUnifiedPreview()
    {
        bool hasPlc = !string.IsNullOrEmpty(_srcPath);
        UnifiedPlcPreviewText.Text = hasPlc
            ? $"ПЛК: {Path.GetFileName(_srcPath!.TrimEnd(Path.DirectorySeparatorChar))}"
            : "ПЛК: не выбрано";
        UnifiedPlcClearBtn.IsEnabled = hasPlc;

        bool hasHmi = !string.IsNullOrEmpty(_hmiPath);
        UnifiedHmiPreviewText.Text = hasHmi
            ? $"HMI: {Path.GetFileName(_hmiPath!.TrimEnd(Path.DirectorySeparatorChar))}"
            : "HMI: не выбрано (опционально)";
        UnifiedHmiClearBtn.IsEnabled = hasHmi;
    }

    private void UnifiedDropZone_Click(object sender, MouseButtonEventArgs e) => UnifiedBrowseFiles_Click(sender, e);

    private void UnifiedDropZone_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void UnifiedDropZone_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
            ClassifyAndAssign(paths);
    }

    private void UnifiedBrowseFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выбрать файл(ы) прошивки ПЛК и/или HMI-проекта",
            Filter = "Прошивка ПЛК/HMI (*.psl;*.lfs;*.kpr;*.kpj;*.dpj;*.fsprj)|*.psl;*.lfs;*.kpr;*.kpj;*.dpj;*.fsprj|Все файлы (*.*)|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog() == true) ClassifyAndAssign(dlg.FileNames);
    }

    private void UnifiedBrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Выбрать папку прошивки ПЛК или HMI-проекта" };
        if (dlg.ShowDialog() == true) ClassifyAndAssign(new[] { dlg.FolderName });
    }

    private void UnifiedClearAll_Click(object sender, RoutedEventArgs e)
    {
        ClearUnifiedPlc();
        ClearHmi();
        UpdateUnifiedPreview();
    }

    private void UnifiedPlcClear_Click(object sender, RoutedEventArgs e) => ClearUnifiedPlc();

    private void UnifiedHmiClear_Click(object sender, RoutedEventArgs e)
    {
        ClearHmi();
        UpdateUnifiedPreview();
    }

    /// <summary>Очищает только ПЛК-часть единой зоны — узкий аналог ClearHmi() (та уже существовала
    /// для раздельного режима), нужен здесь отдельно потому что раздельный режим сбрасывает ПЛК-путь
    /// только целиком через ResetForm/ClearData_Click, а единая зона позволяет очистить ПЛК и HMI
    /// по отдельности, не трогая второе.</summary>
    private void ClearUnifiedPlc()
    {
        _srcPath = null;
        _autoDetectedModId = null;
        _executableHint = null;
        _folderMainFile = null;
        _folderExtraFiles = new List<string>();
        DropZoneLabel.Text = "Перетащите файл, папку или несколько файлов сюда\n\nили нажмите для выбора";
        StatusLabel.Text = "";
        UpdatePreview();
        UpdateUnifiedPreview();
    }

    /// <summary>Каждый элемент, брошенный/выбранный в единой зоне (файл ИЛИ папка — из drag&amp;drop
    /// может прийти сразу несколько верхнеуровневых путей, напр. .psl-файл + папка HMI, выбранные
    /// вместе в проводнике), распределяется НЕЗАВИСИМО от остальных: единая зона не пытается
    /// склеивать несколько отдельных файлов в один общий проект (в отличие от классической зоны +
    /// DropStagingService, см. FilePickerRow/StageMultiple) — если ПЛК-проект состоит из нескольких
    /// файлов без общей папки, его нужно либо сложить в папку заранее, либо воспользоваться
    /// раздельными зонами (там staging всё ещё работает). Компромисс сознательный: бета не пытается
    /// быть умнее эвристики "одно расширение — один тип", лучше спросить оператора, чем угадать
    /// неверно.</summary>
    private void ClassifyAndAssign(IReadOnlyList<string> paths)
    {
        foreach (var path in paths)
            ClassifyAndAssignOne(path);
        UpdateUnifiedPreview();
    }

    private void ClassifyAndAssignOne(string path)
    {
        var displayName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));

        if (Directory.Exists(path))
        {
            // Однозначно определяем по содержимому папки (см. ExecutableHintResolver.AutoDetect —
            // "ровно один файл с известным расширением во всём дереве"): если внутри есть ровно один
            // ПЛК-кандидат и ни одного HMI-кандидата (или наоборот) — папка явно того типа. Если
            // совпало и то, и другое (смешанная папка) или не совпало ни одно — не гадаем, спрашиваем.
            var plcHint = ExecutableHintResolver.AutoDetect(path, MainExecutableExts);
            var hmiHint = ExecutableHintResolver.AutoDetect(path, HmiExecutableExts);
            if (plcHint is not null && hmiHint is null) { AssignAsPlc(path); return; }
            if (hmiHint is not null && plcHint is null) { AssignAsHmi(path); return; }

            switch (AskPlcOrHmi(displayName))
            {
                case PlcHmiChoice.Plc: AssignAsPlc(path); break;
                case PlcHmiChoice.Hmi: AssignAsHmi(path); break;
                // Skip — оператор пропустил этот элемент, ничего не меняем.
            }
            return;
        }

        if (!File.Exists(path)) return; // путь исчез между drop и обработкой (сеть/флешка) — молча пропускаем

        var ext = Path.GetExtension(path);
        if (string.Equals(ext, ".fsprj", StringComparison.OrdinalIgnoreCase)) { AssignAsHmi(path); return; }
        if (MainExecutableExts.Contains(ext, StringComparer.OrdinalIgnoreCase)) { AssignAsPlc(path); return; }

        switch (AskPlcOrHmi(displayName))
        {
            case PlcHmiChoice.Plc: AssignAsPlc(path); break;
            case PlcHmiChoice.Hmi: AssignAsHmi(path); break;
        }
    }

    /// <summary>Переиспользует существующую логику основной зоны как есть (автоопределение PSL/
    /// KINCO, сброс Карты in/out и т.п.) — единая зона не дублирует эту логику, а просто решает,
    /// КУДА какой путь отправить.</summary>
    private void AssignAsPlc(string path) => OnFileDropped(path);

    /// <summary>Аналогично — переиспользует существующую HMI-логику (подсказка исполняемого файла
    /// для папки и т.п.), см. OnHmiPathPicked.</summary>
    private void AssignAsHmi(string path) => OnHmiPathPicked(path);

    private enum PlcHmiChoice { Plc, Hmi, Skip }

    /// <summary>Небольшое модальное окно "это ПЛК или HMI?" — собрано в коде тем же приёмом, что и
    /// AppMessageBox (AntarusPoFinder.App/AppMessageBox.cs), а не через YesNo/OKCancel: у AppMessageBox
    /// только два готовых набора кнопок, ни один не даёт трёх смысловых вариантов с понятными
    /// подписями ("ПЛК"/"HMI"/"Пропустить") — Да/Нет здесь читались бы неоднозначно. Возвращает Skip
    /// при закрытии крестиком/Escape — как и остальные диалоги подтверждения в этом файле, закрытие
    /// без явного выбора не должно тайно засчитаться как один из вариантов.</summary>
    private PlcHmiChoice AskPlcOrHmi(string itemName)
    {
        var owner = Window.GetWindow(this);
        var result = PlcHmiChoice.Skip;

        var win = new Window
        {
            Title = "Единая зона (бета) — что это?",
            SizeToContent = SizeToContent.WidthAndHeight,
            MinWidth = 360,
            MaxWidth = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
        };
        if (owner is not null && owner != win) win.Owner = owner;
        win.SetResourceReference(Window.BackgroundProperty, "BgBrush");
        win.SetResourceReference(Window.ForegroundProperty, "TextBrush");

        var root = new StackPanel { Margin = new Thickness(20) };
        var text = new TextBlock
        {
            Text = $"«{itemName}» — это прошивка ПЛК или HMI-проект?\n\nЕдиная зона не смогла определить это по расширению/содержимому автоматически. Укажите вручную.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 16),
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        root.Children.Add(text);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        void AddBtn(string content, PlcHmiChoice choice, bool primary)
        {
            var btn = new Button { Content = content, Height = 34, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
            if (!primary) btn.SetResourceReference(Button.StyleProperty, "SecondaryButton");
            btn.Click += (_, _) => { result = choice; win.Close(); };
            buttons.Children.Add(btn);
        }
        AddBtn("Пропустить", PlcHmiChoice.Skip, false);
        AddBtn("HMI", PlcHmiChoice.Hmi, false);
        AddBtn("ПЛК", PlcHmiChoice.Plc, true);
        root.Children.Add(buttons);

        win.Content = root;
        win.KeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };
        win.ShowDialog();
        return result;
    }

    /// <summary>Наполняет единый чек-комбобокс подтипов (SubtypesSelect) под текущую группу —
    /// раньше это были два отдельных вызова (ComboBox SubCombo для основного + SetItems с
    /// исключённым основным для ExtraSubtypesSelect), теперь один SetItems на полный список
    /// подтипов группы. Текущая отметка (основной + дополнительные) сохраняется через SetItems'
    /// собственную фильтрацию по валидности ID — подтипы другой группы никогда не совпадут по ID
    /// с подтипами новой (ID глобально уникален), так что смена группы естественно вычищает
    /// то, что стало неприменимо, без отдельного явного сброса.</summary>
    private void PopulateSubtypes()
    {
        if (GroupCombo.SelectedItem is not EquipmentGroup group)
        {
            SubtypesSelect.SetItems(Enumerable.Empty<EquipmentSubType>());
            RefreshReservationPicker();
            UpdatePreview();
            return;
        }

        var subtypes = _services.Db.GetSubtypesForGroup(group.Id!.Value);
        SubtypesSelect.SetItems(subtypes);

        RefreshReservationPicker();
        UpdatePreview();
    }

    private void GroupCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => PopulateSubtypes();

    /// <summary>Тот же каскад, что раньше висел на SubCombo_SelectionChanged: смена основного
    /// подтипа (в т.ч. когда пользователь снял старый основной и им автоматически стал следующий
    /// отмеченный — см. SubtypeMultiSelect.Check_Toggled) должна пересчитать резерв и превью пути,
    /// которые от основного подтипа и зависят.</summary>
    private void SubtypesSelect_SelectionChanged(object? sender, EventArgs e)
    {
        RefreshReservationPicker();
        UpdatePreview();
    }

    private void CtrlCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => OnCtrlChanged();

    private void OnCtrlChanged()
    {
        if (CtrlCombo.SelectedItem is ControllerModification mod)
        {
            var parts = new List<string>();
            if (mod.Id == _autoDetectedModId) parts.Add("🔍 автоопределено из файла");
            if (!string.IsNullOrEmpty(mod.Description)) parts.Add(mod.Description);
            CtrlDescLabel.Text = string.Join("  —  ", parts);
        }
        else
        {
            CtrlDescLabel.Text = "";
        }

        RefreshReservationPicker();
        UpdatePreview();
        OfferCarryOver();
    }

    // ── Version reservations ─────────────────────────────────────────────────

    /// <summary>Reloads the "use a reservation" picker for the currently selected subtype/controller
    /// combo. Called whenever Group/Subtype/Controller changes — NOT from UpdatePreview itself, to
    /// avoid a feedback loop (this sets ReservationCombo.SelectedIndex, which fires SelectionChanged,
    /// which calls UpdatePreview — but UpdatePreview must never call back into this method).</summary>
    private void RefreshReservationPicker()
    {
        // «Не увеличивать версию ПО (sw)» зависит от ровно той же тройки подтип/контроллер/HW, что и
        // резерв номера — пересчитываем её здесь же, вместо отдельного набора вызовов по всем тем же
        // точкам (смена группы/подтипа/контроллера уже и так гоняет этот метод).
        UpdateKeepSwVersionAvailability();
        RefreshExecutionPicker();
        RefreshOpcBasePicker();
        // Второй режим формы зависит от той же тройки подтип/контроллер/HW — пересчитываем здесь же.
        RefreshExecutionBuildPickers();

        // Резерв номера — про заведение НОВОЙ версии; в режиме «конфигурация исполнения» номер не
        // выдаётся вовсе, и предложенный резерв обещал бы то, чего не случится.
        if (ExecutionBuildMode)
        {
            ReservationPanel.Visibility = Visibility.Collapsed;
            ReservationCombo.ItemsSource = null;
            return;
        }

        if (SubtypesSelect.MainSubtype is not EquipmentSubType subtype || CtrlCombo.SelectedItem is not ControllerModification mod)
        {
            ReservationPanel.Visibility = Visibility.Collapsed;
            ReservationCombo.ItemsSource = null;
            return;
        }

        var reservations = _services.Db.GetActiveReservations(subtype.Id!.Value, mod.ControllerId, mod.HwVersion);
        if (reservations.Count == 0)
        {
            ReservationPanel.Visibility = Visibility.Collapsed;
            ReservationCombo.ItemsSource = null;
            return;
        }

        var options = new List<ReservationOption> { new("Сгенерировать новый номер", null) };
        options.AddRange(reservations.Select(r => new ReservationOption($"{r.VersionRaw}  —  {r.ReservedAt}  —  {r.ReservedBy}", r)));
        ReservationCombo.ItemsSource = options;
        ReservationCombo.SelectedIndex = 0;
        ReservationPanel.Visibility = Visibility.Visible;
    }

    private const string KeepSwVersionAvailableTooltip =
        "Новая загрузка для того же шкафа/подтипа/контроллера/HW получит ТОТ ЖЕ SW-номер, что и текущая последняя версия, вместо следующего по порядку.\n" +
        "Полезно, когда сама программа ПЛК не менялась — обновился только приложенный файл (например, HMI-проект).\n" +
        "Не действует, если выбран резерв номера — у резерва уже есть свой закреплённый номер.";

    private const string RollbackAvailableTooltip =
        "Пометить последнюю активную прошивку для выбранного шкафа/подтипа/контроллера как откатанную. Следующая загрузка получит тот же SW-номер заново. Файлы на диске не удаляются.";

    private const string RollbackUnavailableTooltip =
        "Недоступно: для выбранного шкафа/подтипа/контроллера/HW нет активных версий — откатывать нечего.";

    /// <summary>«Не увеличивать версию ПО (sw)» имеет смысл, только если у выбранной тройки подтип/
    /// контроллер/HW уже ЕСТЬ хотя бы одна активная версия — сама галочка просит взять SW-номер ТЕКУЩЕЙ
    /// последней версии вместо следующего по порядку (см. FirmwareUploadService и UpdatePreview ниже),
    /// а у первой загрузки в новую комбинацию брать ещё нечего.
    ///
    /// Чекбокс именно ПОЯВЛЯЕТСЯ/ИСЧЕЗАЕТ (Visibility), а не просто становится серым: по прямой просьбе
    /// пользователя — на пустой комбинации (нет более ранней прошивки) галочки быть не должно вовсе,
    /// а не «видно, но недоступно». Сброс отметки при потере доступности обязателен: иначе включённая
    /// на одной комбинации галочка молча пережила бы переключение на другую, где её применение к делу
    /// не относится (тот же класс бага, что и у KeepSwVersionCheck в ResetForm).</summary>
    private void UpdateKeepSwVersionAvailability()
    {
        // При включённой ОПЦ галочки нет вовсе: sw у разовой версии в форме не задаётся (OpcFields.
        // SwVersionChoiceApplies — то же правило и в FirmwareUploadService.Prepare, чтобы поведение
        // не зависело от того, успел ли интерфейс сбросить флажок).
        bool available = OpcFields.SwVersionChoiceApplies(IsOpc)
            && KeepSwVersionAvailable(_services.Db, SubtypesSelect.MainSubtype, CtrlCombo.SelectedItem as ControllerModification);

        KeepSwVersionCheck.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        KeepSwVersionCheck.ToolTip = KeepSwVersionAvailableTooltip;
        if (!available && KeepSwVersionCheck.IsChecked == true)
            KeepSwVersionCheck.IsChecked = false;

        // «Откатить последнюю версию» опирается ровно на ту же тройку подтип/контроллер/HW и на наличие
        // последней активной версии (GetLastActiveFwVersion — см. Rollback_Click), что и галочка выше:
        // без активной версии откатывать нечего. Раньше кнопка была доступна всегда и на пустой
        // комбинации упиралась в сообщение «Нет активных версий для отката» — теперь она сразу серая
        // с поясняющим тултипом, по аналогии с «Не увеличивать версию ПО».
        RollbackBtn.IsEnabled = available;
        RollbackBtn.ToolTip = available ? RollbackAvailableTooltip : RollbackUnavailableTooltip;
    }

    /// <summary>Чистое условие доступности — вынесено из UpdateKeepSwVersionAvailability отдельным
    /// internal static методом, чтобы проверить его тестом напрямую (реальная Database + TempDb), без
    /// поднятия самого WPF-контрола (см. AssemblyInfo.cs — InternalsVisibleTo("AntarusPoFinder.Tests"),
    /// UploadKeepSwAvailabilityTests). Подтип/контроллер не выбраны — недоступно, тут и проверять
    /// нечего, само действие потребует их обоих.</summary>
    internal static bool KeepSwVersionAvailable(Database db, EquipmentSubType? subtype, ControllerModification? mod) =>
        subtype?.Id is int subtypeId && mod is not null
            && db.GetLastActiveFwVersion(subtypeId, mod.ControllerId, mod.HwVersion) is not null;

    /// <summary>Уже заведённые ИСПОЛНЕНИЯ этого шкафа — подсказкой в редактируемом списке. Набранное
    /// руками не трогаем: оператор может заводить новое исполнение, и подмена его текста списком была
    /// бы потерей ввода. Сравниваются исполнения ТОЧНО (см. FwExecution), поэтому список здесь не
    /// украшение, а главный способ попасть в существующую линейку, не промахнувшись написанием.</summary>
    private void RefreshExecutionPicker()
    {
        if (ExecutionCombo is null) return;

        var known = new List<string> { "" };
        if (SubtypesSelect.MainSubtype?.Id is int subtypeId && CtrlCombo.SelectedItem is ControllerModification mod)
            known.AddRange(_services.Db.GetExecutionChoices(subtypeId, mod.ControllerId));

        var typed = ExecutionCombo.Text;
        ExecutionCombo.ItemsSource = known;
        ExecutionCombo.Text = typed;
    }

    /// <summary>Список «Базовая версия» для ОПЦ: живые прошивки обычной линейки этого же шкафа, от
    /// свежих к старым, с ТЕКУЩЕЙ первой и выбранной по умолчанию — за основу ОПЦ берут её чаще
    /// всего. Версий нет вовсе (первая загрузка в эту комбинацию) — панель прячется: выбирать не из
    /// чего, номер будет обычный следующий (см. FirmwareUploadService.Prepare).</summary>
    private void RefreshOpcBasePicker()
    {
        if (OpcBaseCombo is null || OpcBasePanel is null) return;

        var candidates = SubtypesSelect.MainSubtype?.Id is int subtypeId && CtrlCombo.SelectedItem is ControllerModification mod
            ? _services.Db.GetOpcBaseCandidates(subtypeId, mod.ControllerId, mod.HwVersion)
            : new List<FwVersionRecord>();

        if (candidates.Count == 0)
        {
            OpcBaseCombo.ItemsSource = null;
            OpcBasePanel.Visibility = Visibility.Collapsed;
            return;
        }

        var options = candidates
            .Select((v, i) => new OpcBaseOption(i == 0 ? $"{v.DisplayVersion}  —  текущая" : v.DisplayVersion,
                v.SwVersion, string.Join(".", v.VersionRaw.Split('.').Take(4))))
            .ToList();
        OpcBasePanel.Visibility = Visibility.Visible;
        OpcBaseCombo.ItemsSource = options;
        OpcBaseCombo.SelectedIndex = 0;
    }

    /// <summary>Номер sw выбранной основы — или null, если выбирать было не из чего. Читается и
    /// предпросмотром, и самой загрузкой, чтобы показанный путь совпал с записанным.</summary>
    private int? SelectedOpcBaseSw =>
        IsOpc && OpcBasePanel?.Visibility == Visibility.Visible
            ? (OpcBaseCombo?.SelectedItem as OpcBaseOption)?.SwVersion
            : null;

    private void OpcBase_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdatePreview();

    /// <summary>Смена исполнения меняет и предпросмотр номера: «не увеличивать sw» и базовая версия
    /// ОПЦ отсчитываются от последней версии ТОГО ЖЕ исполнения (см. Database.GetLastActiveFwVersion).
    /// Ловим и выбор из списка, и уход из поля — у редактируемого ComboBox набранное руками иначе
    /// осталось бы незамеченным до самого нажатия «Загрузить».</summary>
    private void Execution_Changed(object sender, RoutedEventArgs e) => UpdatePreview();


    private void ReservationCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdatePreview();

    private FwVersionReservation? GetSelectedReservation() => (ReservationCombo.SelectedItem as ReservationOption)?.Reservation;

    private void ReserveVersion_Click(object sender, RoutedEventArgs e)
    {
        if (GroupCombo.SelectedItem is not EquipmentGroup group ||
            SubtypesSelect.MainSubtype is not EquipmentSubType subtype ||
            CtrlCombo.SelectedItem is not ControllerModification mod)
        {
            AppMessageBox.Show("Укажите тип шкафа, подтип и контроллер.", "Резерв номера", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var defaultTtl = _services.Cfg.ReservationTtlHours();
        var ttlPrompt = defaultTtl == 0
            ? "Срок резерва в часах (пусто — без ограничения):"
            : $"Срок резерва в часах (пусто — по умолчанию {defaultTtl} ч, 0 — без ограничения):";
        var ttlStr = TextPromptDialog.Prompt(Window.GetWindow(this), "Зарезервировать номер версии", ttlPrompt);
        if (ttlStr is null) return; // user cancelled the dialog outright — abort the reservation too
        int? ttlHours = defaultTtl == 0 ? null : defaultTtl;
        if (!string.IsNullOrWhiteSpace(ttlStr))
        {
            if (!int.TryParse(ttlStr.Trim(), out var customTtl) || customTtl < 0)
            {
                AppMessageBox.Show("Введите целое число часов.", "Резерв номера", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            ttlHours = customTtl == 0 ? null : customTtl;
        }

        var reservation = _services.Db.ReserveNextVersion(
            subtype.Id!.Value, mod.ControllerId, mod.HwVersion,
            group.Prefix, subtype.Prefix, _services.CurrentUserName, IncludeDateCheck.IsChecked == true, ttlHours);
        var fwv = FwVersionNumber.Parse(reservation.VersionRaw)!;

        var subDisplay = subtype.Name == "—" ? "" : subtype.Name;
        var groupSub = string.Join("-", new[] { group.Name, subDisplay }.Where(p => !string.IsNullOrEmpty(p)));
        var label = string.Join("_", new[] { groupSub, mod.ControllerName, fwv.Raw }.Where(p => !string.IsNullOrEmpty(p)));

        var dlg = new ReserveVersionDialog(label) { Owner = Window.GetWindow(this) };
        dlg.ShowDialog();

        RefreshReservationPicker();
        _host.ShowStatus($"Зарезервирован номер: {fwv.Raw}", category: NotificationCategory.FirmwareReservations);
    }

    /// <summary>Одна галочка «ОПЦ» вместо прежних двух («ОПЦ заявка» и «ОПЦ SN»): включили — открылись
    /// сразу оба поля, серийный номер шкафа и номер заявки, заполнить надо хотя бы одно (можно оба,
    /// см. OpcFields). Выключили — поля прячутся, но введённое НЕ стирается: случайный клик по галочке
    /// не должен терять уже набранный номер, а в загрузку эти поля всё равно уходят только при
    /// включённой ОПЦ (см. BuildUploadRequest).</summary>
    private void Opc_Toggled(object sender, RoutedEventArgs e)
    {
        OpcFieldsPanel.Visibility = IsOpc ? Visibility.Visible : Visibility.Collapsed;
        // Список основ пересобираем при каждом включении: между открытием формы и галочкой сюда мог
        // приехать новый снимок конфига, и предлагать основу, которой уже нет, незачем.
        if (IsOpc) RefreshOpcBasePicker();
        // Галочка «не увеличивать версию ПО (sw)» при ОПЦ не показывается — пересчитываем её здесь же.
        UpdateKeepSwVersionAvailability();
        UpdateOpcValidationUi();
        UpdatePreview();
    }

    private bool IsOpc => OpcCheck?.IsChecked == true;

    /// <summary>Оператор уже правил поля ОПЦ или пытался загрузить с пустыми — до этого момента
    /// красной подсветки нет: только что открытая галочкой панель с двумя пустыми полями это ещё не
    /// ошибка, а нормальное начальное состояние, и встречать её красной рамкой незачем.</summary>
    private bool _opcTouched;

    /// <summary>Подсветка «заполните хотя бы одно поле» — то же правило, что проверит загрузка
    /// (OpcFields.Validate), но показанное заранее: как только оба поля оказались пусты после правки,
    /// их рамки и подсказка под ними краснеют. Кнопку «Загрузить прошивку» это не блокирует — молчаливо
    /// серая кнопка не объясняет, чего от оператора хотят; отказ придёт понятным сообщением.</summary>
    private void UpdateOpcValidationUi()
    {
        if (OpcFieldsPanel is null) return;
        bool bad = _opcTouched && !OpcFields.IsValid(IsOpc, CabinetSnInput.Text, ReqNumInput.Text);

        foreach (var box in new[] { CabinetSnInput, ReqNumInput })
        {
            // ClearValue, а не присваивание «обычной» кисти: рамка полей приходит из темы
            // (DynamicResource в стиле TextBox), и прибитое значение пережило бы смену темы.
            if (bad) { box.BorderBrush = (Brush)FindResource("ErrorBrush"); box.BorderThickness = new Thickness(2); }
            else { box.ClearValue(Control.BorderBrushProperty); box.ClearValue(Control.BorderThicknessProperty); }
        }

        if (bad) OpcHintLabel.Foreground = (Brush)FindResource("ErrorBrush");
        else OpcHintLabel.ClearValue(TextBlock.ForegroundProperty);
    }

    private void ReqNum_Changed(object sender, TextChangedEventArgs e)
    {
        if (IsOpc) _opcTouched = true;
        UpdateOpcValidationUi();
        UpdatePreview();
    }

    private void CabinetSn_Changed(object sender, TextChangedEventArgs e)
    {
        if (IsOpc) _opcTouched = true;
        UpdateOpcValidationUi();
        UpdatePreview();
    }

    private void IncludeDate_Toggled(object sender, RoutedEventArgs e) => UpdatePreview();

    private void KeepSwVersion_Toggled(object sender, RoutedEventArgs e) => UpdatePreview();

    // ── Carry-over prompt ─────────────────────────────────────────────────────

    private void OfferCarryOver()
    {
        if (!string.IsNullOrEmpty(IoMapInput.Text) || !string.IsNullOrEmpty(InstructionsInput.Text) || !string.IsNullOrEmpty(ModbusMapInput.Text)) return;
        if (SubtypesSelect.MainSubtype is not EquipmentSubType subtype) return;
        if (CtrlCombo.SelectedItem is not ControllerModification mod) return;

        var prev = _services.Db.GetLastActiveFwVersion(subtype.Id!.Value, mod.ControllerId, mod.HwVersion);
        if (prev is null) return;
        if (string.IsNullOrEmpty(prev.IoMapPath) && string.IsNullOrEmpty(prev.InstructionsPath) && string.IsNullOrEmpty(prev.ModbusMapPath)) return;

        var result = AppMessageBox.Show(
            $"Предыдущая версия: {prev.DisplayVersion}\nПеренести Карту in/out, Карту modbus и Инструкцию из неё?",
            "Перенести файлы", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (result == MessageBoxResult.Yes)
        {
            IoMapInput.Text = prev.IoMapPath;
            InstructionsInput.Text = prev.InstructionsPath;
            ModbusMapInput.Text = prev.ModbusMapPath;
        }
    }

    // ── Path preview ──────────────────────────────────────────────────────────

    private void UpdatePreview()
    {
        // Во время InitializeComponent элементы создаются по порядку разметки, а обработчики уже
        // работают: XAML выставляет IsChecked галочкам («включать дату», «не увеличивать sw»), те
        // поднимают Toggled, и мы попадаем сюда, когда элементы НИЖЕ по разметке ещё null. Так и
        // упала страница загрузки целиком (NullReferenceException на InheritedTagsHint) — форму
        // просто не открыть. Первый же полный предпросмотр всё равно будет вызван из конструктора
        // после InitializeComponent, поэтому ранний выход ничего не теряет.
        if (PreviewLabel is null || InheritedTagsHint is null) return;

        // Выбранный резерв имеет приоритет над основой, как в FirmwareUploadService.
        var reservation = GetSelectedReservation();
        OpcBaseHint.Text = reservation is not null
            ? $"Номер ПО закреплён резервом: {reservation.VersionRaw}"
            : OpcBaseCombo.SelectedItem is OpcBaseOption option
                ? $"Номер ПО будет взят у основы: {option.Number}" : "";

        // Конфигурация исполнения: путь считает ТОТ ЖЕ код, который потом и кладёт файлы
        // (FirmwareExecutionBuild.Prepare — см. PlaceExecutionBuild). Своего Path.Combine здесь нет
        // намеренно: разойдись предпросмотр с делом, человек увидел бы один путь, а файл уехал бы по
        // другому, причём в папку, которая уедет в шкаф.
        if (ExecutionBuildMode)
        {
            InheritedTagsHint.Visibility = Visibility.Collapsed;
            var files = ExecutionSourceFiles();
            var plan = FirmwareExecutionBuild.Prepare(ExecutionTargetDir(),
                ExecutionPickCombo?.SelectedItem as string, files.Count == 0 ? null : files);
            PreviewLabel.Text = plan.Ok
                ? plan.Folder + (files.Count == 0
                    ? "\n(файлы ещё не выбраны)"
                    : "\n" + string.Join("\n", files.Select(Path.GetFileName)))
                : plan.Error;
            return;
        }

        if (GroupCombo.SelectedItem is not EquipmentGroup group ||
            SubtypesSelect.MainSubtype is not EquipmentSubType subtype ||
            CtrlCombo.SelectedItem is not ControllerModification mod)
        {
            PreviewLabel.Text = "—";
            // Наследовать теги не от чего, пока не выбраны шкаф и контроллер.
            InheritedTagsHint.Visibility = Visibility.Collapsed;
            return;
        }

        int hwInt = mod.HwVersion;
        var fwv = reservation is not null ? FwVersionNumber.Parse(reservation.VersionRaw) : null;
        if (fwv is null)
        {
            // «Не увеличивать версию ПО (sw)» — тот же выбор номера, что и в FirmwareUploadService.
            // Prepare (см. его комментарий): берём sw текущей последней активной версии этой группы
            // вместо MAX+1, чтобы предпросмотр пути совпадал с тем, что реально запишется при загрузке.
            // Тот же порядок выбора номера, что и в FirmwareUploadService.Prepare: сперва ОПЦ
            // (номер базовой версии), потом «не увеличивать sw», потом обычный следующий. Разойдись
            // они — предпросмотр показывал бы путь, по которому прошивка не ляжет.
            var execution = FwExecution.Normalize(ExecutionCombo?.Text);
            int swInt = IsOpc
                ? SelectedOpcBaseSw
                    ?? _services.Db.GetOpcSwVersion(subtype.Id!.Value, mod.ControllerId, hwInt, execution)
                : KeepSwVersionCheck.IsChecked == true
                    ? _services.Db.GetLastActiveFwVersion(subtype.Id!.Value, mod.ControllerId, hwInt, execution)?.SwVersion
                        ?? _services.Db.GetNextSwVersion(subtype.Id!.Value, mod.ControllerId, hwInt)
                    : _services.Db.GetNextSwVersion(subtype.Id!.Value, mod.ControllerId, hwInt);
            // Поля «номер ПО вручную» на форме больше нет: его тут не просили. Номер по-прежнему
            // выдаётся счётом (0001 … 99999, дальше A0000 — см. Core/Domain/SwNumberCode), а то,
            // что программист задаёт руками и что должен увидеть наладчик, — это ИСХОДНОЕ НАЗВАНИЕ
            // прошивки, отдельное поле ниже.
            fwv = FwVersionNumber.Build(group.Prefix, subtype.Prefix, hwInt, swInt,
                includeDate: IncludeDateCheck.IsChecked == true);
        }

        bool isOpc = IsOpc;
        string ctrlFolder = isOpc ? "ОПЦ" : mod.ControllerName;
        string ext = string.IsNullOrEmpty(_srcPath) || Directory.Exists(_srcPath) ? ".psl" : Path.GetExtension(_srcPath);

        var subDisplay = subtype.Name == "—" ? "" : subtype.Name;
        var pathStr = string.Join(" / ", new[] { "ПО", group.Name, subDisplay, ctrlFolder, fwv.Raw }.Where(p => !string.IsNullOrEmpty(p)));

        string reqNum = isOpc ? FirmwareUploadService.Format5Digits(ReqNumInput.Text) : "";
        string cabinetSn = isOpc ? FirmwareUploadService.Format5Digits(CabinetSnInput.Text) : "";
        string filename = FirmwareNaming.BuildFirmwareFilename(fwv, ext, reqNum, cabinetSn);

        PreviewLabel.Text = $"{pathStr}\n{filename}";
        UpdateInheritedTagsHint(subtype, mod);
    }

    /// <summary>Подсказка «теги предыдущей версии перенесутся» — считается тем же запросом, что и сама
    /// загрузка (FirmwareUploadService.PreviousVersionTags), поэтому список в подсказке ровно тот,
    /// который потом и допишется. Показывается только то, чего оператор ещё не ввёл сам: набранное им
    /// вручную наследование не трогает.</summary>
    private void UpdateInheritedTagsHint(EquipmentSubType subtype, ControllerModification mod)
    {
        var previous = FirmwareUploadService.PreviousVersionTags(_services.Db, subtype.Id!.Value, mod.ControllerId);
        var own = new HashSet<string>(TagsEditor.Tags, StringComparer.OrdinalIgnoreCase);
        var inherited = TagString.Parse(previous?.Tags ?? "").Where(t => !own.Contains(t)).ToList();

        if (inherited.Count == 0)
        {
            InheritedTagsHint.Visibility = Visibility.Collapsed;
            return;
        }
        InheritedTagsHint.Text = $"Перенесутся теги версии {previous!.Value.DisplayVersion}: {string.Join(", ", inherited)}";
        InheritedTagsHint.Visibility = Visibility.Visible;
    }

    // ── File selection ────────────────────────────────────────────────────────

    private void DropZone_Click(object sender, MouseButtonEventArgs e) => BrowseFile_Click(sender, e);

    private void BrowseFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выбрать файл прошивки",
            Filter = "Файлы прошивок (*.psl;*.lfs;*.kpr;*.kpj;*.dpj)|*.psl;*.lfs;*.kpr;*.kpj;*.dpj|Все файлы (*.*)|*.*",
            // Проект, у которого исполняемый файл и его файлы просто лежат рядом, а не в общей папке,
            // раньше нельзя было выбрать иначе как создав папку руками в проводнике.
            Multiselect = true,
        };
        if (dlg.ShowDialog() != true) return;
        OnFileDropped(dlg.FileNames.Length > 1 ? StageMultiple(dlg.FileNames, "прошивки") : dlg.FileName,
            takeAllByDefault: dlg.FileNames.Length > 1);
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Выбрать папку прошивки" };
        if (dlg.ShowDialog() == true)
            OnFileDropped(dlg.FolderName);
    }

    private void DropZone_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void DropZone_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
            OnFileDropped(paths.Length > 1 ? StageMultiple(paths, "прошивки") : paths[0],
                takeAllByDefault: paths.Length > 1);
    }

    // ── Перетаскивание нескольких файлов сразу ────────────────────────────────

    /// <summary>Временные папки, собранные из наборов перетащенных файлов — удаляются после успешной
    /// загрузки и при очистке формы (см. DropStagingService).</summary>
    private readonly List<string> _stagedPaths = new();

    /// <summary>Несколько файлов складываются в одну временную папку, и дальше это обычная «папка»:
    /// те же проверки, тот же выбор исполняемого файла, то же копирование целиком. Раньше из набора
    /// молча брался первый файл, остальные пропадали без сообщения.</summary>
    private string StageMultiple(string[] paths, string contextLabel)
    {
        try
        {
            var staged = DropStagingService.Stage(paths);
            _stagedPaths.Add(staged);
            _host.ShowStatus($"Выбрано файлов для {contextLabel}: {paths.Length} — будут загружены вместе, одной папкой.",
                category: NotificationCategory.FirmwareCatalogChanged);
            return staged;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppMessageBox.Show($"Не удалось подготовить выбранные файлы: {ex.Message}", "Загрузка",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return paths[0];
        }
    }

    private void CleanupStaged()
    {
        foreach (var path in _stagedPaths) DropStagingService.Cleanup(path);
        _stagedPaths.Clear();
    }

    /// <param name="takeAllByDefault">Папка собрана из НАБОРА выбранных/бро́шенных файлов
    /// (StageMultiple) — там оператор уже перечислил, что берёт, и умолчание «только прошивка» было
    /// бы отменой его же выбора. У обычной папки умолчание остаётся строгим.</param>
    private void OnFileDropped(string path, bool takeAllByDefault = false)
    {
        _srcPath = path;
        IoMapInput.Text = "";
        InstructionsInput.Text = "";
        _executableHint = null;
        _folderMainFile = null;
        _folderExtraFiles = new List<string>();
        StatusLabel.Text = $"Файл: {Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar))}";
        // Подставляем имя принесённого файла или папки: в девяти случаях из десяти это и есть то
        // самое название, а набирать его руками значит плодить опечатки в том, по чему потом ищут.
        SourceNameInput.Text = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        _autoDetectedModId = null;
        DropZoneLabel.Text = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));

        if (!Directory.Exists(path))
        {
            var ext = Path.GetExtension(path);
            if (string.Equals(ext, ".psl", StringComparison.OrdinalIgnoreCase))
                TryPslAutodetect(path);
            else if (FirmwareUploadService.KincoProjectExtensions.Contains(ext))
                TryKincoAutodetect();
        }
        else
        {
            // Папка: спрашиваем не «чем открывать», а «что отсюда взять» — ответ определяет, что
            // реально ляжет на диск (см. FolderContentsDialog). Отменённый выбор отменяет и саму
            // папку: молча скопировать её целиком — ровно то поведение, на которое жаловались.
            var pick = FolderContentsDialog.Pick(Window.GetWindow(this), path, MainExecutableExts, takeAllByDefault,
                "Отметьте, какой файл в папке является прошивкой, и что взять вместе с ним. " +
                "Прошивка ляжет в папку «Прошивка» под именем версии, отмеченные файлы — рядом, " +
                "остальное не поедет.");
            if (pick is null)
            {
                ClearUnifiedPlc();
                return;
            }

            _folderMainFile = pick.MainFile;
            _folderExtraFiles = pick.ExtraFiles;
            _executableHint = pick.MainFile;
            StatusLabel.Text += $"  —  прошивка: {pick.MainFile}" +
                                (pick.ExtraFiles.Count > 0 ? $", файлов рядом: {pick.ExtraFiles.Count}" : "");

            // Папка (в т.ч. собранная из набора перетащенных файлов) с .psl внутри — контроллер
            // определяется по содержимому ровно так же, как у одиночного файла; раньше выбор папки
            // отключал автоопределение целиком, хотя нужный файл уже был известен.
            var hintPath = Path.Combine(path, pick.MainFile);
            if (string.Equals(Path.GetExtension(hintPath), ".psl", StringComparison.OrdinalIgnoreCase)
                && File.Exists(hintPath))
                TryPslAutodetect(hintPath);
        }

        UpdatePreview();
    }

    /// <summary>When a picked FOLDER has no file matching a known extension, content-based/extension
    /// autodetect (TryPslAutodetect/TryKincoAutodetect above) has nothing to go on — this is the
    /// fallback: ask the operator directly which file in the folder is the one to run. Purely a
    /// display hint (FwVersionRecord.ExecutableHint/HmiExecutableHint); the whole folder is always
    /// copied regardless (support files/drivers alongside the executable are often required).
    /// Silent when exactly one candidate matches a known extension — только неоднозначные/пустые
    /// случаи отвлекают оператора.
    ///
    /// И поиск кандидата, и сам выбор теперь идут по ВСЕМУ дереву папки, а не только по верхнему
    /// уровню: проект, у которого .psl/.fsprj лежит во вложенной папке, раньше и не определялся
    /// автоматически, и не мог быть указан руками — в списке были только файлы корня.</summary>
    private string? PromptExecutableHint(string folderPath, string[] knownExts, string contextLabel)
    {
        var auto = ExecutableHintResolver.AutoDetect(folderPath, knownExts);
        if (auto is not null) return auto;
        if (ExecutableHintResolver.ListRelativeFiles(folderPath).Count == 0) return null;

        var folderName = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar));
        return PickFileDialog.Pick(Window.GetWindow(this), "Выбрать исполняемый файл",
            $"В папке «{folderName}» не найден однозначный файл со стандартным расширением для {contextLabel}.\n" +
            "Укажите, какой файл является исполняемым (двойной клик по папке — зайти внутрь) — сама папка будет скопирована целиком в любом случае:",
            folderPath);
    }

    // ── PSL / KINCO auto-detection ────────────────────────────────────────────
    // Actual detection logic lives in FirmwareUploadService (Core, testable) — see
    // AutodetectFromPsl/AutodetectKinco/FindModificationByPslKey there.

    /// <summary>Unlike PSL (which has an inspectable internal format — see PslInspector), .dpj/
    /// .kpr/.kpj don't have a documented structure to parse a model out of, and KINCO has exactly
    /// one modification in the hierarchy (see HierarchyDefaultsData) — so just recognizing the
    /// extension is already an unambiguous match, no file content needs reading.</summary>
    private void TryKincoAutodetect()
    {
        var match = FirmwareUploadService.AutodetectKinco(_mods);
        if (match is null) return;
        ApplyAutoDetectedModification(match);
    }

    private void TryPslAutodetect(string path)
    {
        var result = FirmwareUploadService.AutodetectFromPsl(path, _mods);
        if (result is null || string.IsNullOrEmpty(result.DeviceKey)) return;

        if (result.Modification is null)
        {
            _host.ShowStatus($"Обнаружен контроллер «{result.DeviceKey}» — такой модификации нет в справочнике. Выберите вручную или добавьте её в Настройки → Иерархия.", category: NotificationCategory.UnknownEquipment);
            return;
        }

        ApplyAutoDetectedModification(result.Modification);
    }

    private void ApplyAutoDetectedModification(ControllerModification match)
    {
        _autoDetectedModId = match.Id;
        var idx = _mods.FindIndex(m => m.Id == match.Id);
        if (idx < 0) return;
        if (CtrlCombo.SelectedIndex == idx) OnCtrlChanged();
        else CtrlCombo.SelectedIndex = idx;
    }

    // ── Attachment fields ─────────────────────────────────────────────────────
    // Файл/Папка/Очистить for Карта ВВ/Карта modbus/Инструкция — see the FileSlotController fields
    // (_ioMapSlot/_modbusMapSlot/_instrSlot, constructed once above): each tile wires its own
    // dialogs/drag&drop/clear internally, no separate Click handlers needed here anymore.

    private const string HmiPathPlaceholder = "Перетащите файл, папку или несколько файлов HMI-проекта сюда\nили нажмите для выбора";

    private void HmiCheck_Toggled(object sender, RoutedEventArgs e)
    {
        bool isChecked = HmiCheck.IsChecked == true;
        HmiSection.Visibility = isChecked ? Visibility.Visible : Visibility.Collapsed;
        if (!isChecked) ClearHmi();
    }

    /// <summary>Clicking the drop zone itself (outside a drag&amp;drop) is a shortcut for "Файл..." —
    /// same click-to-browse behavior as the main firmware DropZone above.</summary>
    private void HmiDropZone_Click(object sender, MouseButtonEventArgs e) => _hmiPicker.BrowseFile();

    private void HmiDropZone_DragOver(object sender, DragEventArgs e) => FilePickerRow.HandleDragOver(e);

    private void HmiDropZone_Drop(object sender, DragEventArgs e) => _hmiPicker.HandleDrop(e);

    private void HmiBrowseFile_Click(object sender, RoutedEventArgs e) => _hmiPicker.BrowseFile();
    private void HmiBrowseFolder_Click(object sender, RoutedEventArgs e) => _hmiPicker.BrowseFolder();
    private void HmiClear_Click(object sender, RoutedEventArgs e) => _hmiPicker.Clear();

    private void OnHmiPathPicked(string path)
    {
        // Ровно тот выбор, из-за которого панель открывалась пустой (см. HmiProjectFormat) — сказать
        // об этом надо здесь, а не после загрузки: сейчас человек ещё стоит перед папками и может
        // выбрать правильную.
        if (HmiProjectFormat.SelectionWarning(path) is { } warning)
            AppMessageBox.Show(warning, "HMI-проект", MessageBoxButton.OK, MessageBoxImage.Warning);
        _hmiPath = path;
        _hmiExecutableHint = Directory.Exists(path) ? PromptExecutableHint(path, HmiExecutableExts, "HMI-проекта") : null;
        HmiPathLabel.Text = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
    }

    private void ClearHmi()
    {
        _hmiPath = null;
        _hmiExecutableHint = null;
        HmiPathLabel.Text = HmiPathPlaceholder;
    }

    private void ClearData_Click(object sender, RoutedEventArgs e) => ResetForm();

    // ── Конфигурация исполнения для существующей версии (бета) ───────────────

    /// <summary>Строка списка «Версия, в которую кладём»: подпись для человека и сама запись —
    /// папку на диске берём из неё (DiskPath + FirmwareDiskPresence, папку могли переименовать).</summary>
    private record ExecutionTargetOption(string Label, FwVersionRecord Version);

    /// <summary>Второй режим формы: кладём конфигурацию в существующую версию, новой не заводим.
    /// В рабочей версии недостижим — панели выбора режима там нет вовсе, и
    /// <see cref="ModeExecutionRadio"/> остаётся невыбранным.</summary>
    private bool ExecutionBuildMode => ModeExecutionRadio?.IsChecked == true;

    private void UploadMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        ApplyUploadMode();
    }

    private void ExecutionBuildTarget_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        UpdatePreview();
    }

    /// <summary>Показать ровно те поля, которые относятся к выбранному режиму.
    ///
    /// У конфигурации исполнения нет ни номера версии, ни описания изменений, ни тегов, ни типа
    /// пуска: новой записи не заводится, и всё это уже записано у той версии, в которую кладём.
    /// Оставленные на экране, эти поля обещали бы, что их значения куда-то поедут, — а они бы
    /// молча пропали.</summary>
    private void ApplyUploadMode()
    {
        if (ExecutionBuildPanel is null) return;
        bool exec = ExecutionBuildMode;

        ExecutionBuildPanel.Visibility = exec ? Visibility.Visible : Visibility.Collapsed;
        DescPanel.Visibility = exec ? Visibility.Collapsed : Visibility.Visible;
        ExtrasExpander.Visibility = exec ? Visibility.Collapsed : Visibility.Visible;
        LaunchTypesHeader.Visibility = exec ? Visibility.Collapsed : Visibility.Visible;
        LaunchTypesPanel.Visibility = exec ? Visibility.Collapsed : Visibility.Visible;
        // Исходное название и резерв номера — про ЗАВЕДЕНИЕ версии; здесь версия уже заведена.
        SourceNamePanel.Visibility = exec || !FirmwareUploadService.SourceNameRequired
            ? Visibility.Collapsed : Visibility.Visible;
        ReserveVersionBtn.Visibility = exec ? Visibility.Collapsed : Visibility.Visible;
        // HMI-проект прикладывается к ВЕРСИИ, а конфигурация исполнения версии не заводит — выбранный
        // здесь, он молча никуда бы не уехал. Галочку поэтому убираем, а не оставляем бесполезной.
        HmiCheck.Visibility = exec ? Visibility.Collapsed : Visibility.Visible;
        HmiSection.Visibility = !exec && HmiCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RollbackBtn.Visibility = exec ? Visibility.Collapsed : Visibility.Visible;
        if (exec) ReservationPanel.Visibility = Visibility.Collapsed;

        UploadBtn.Content = exec ? "Положить конфигурацию исполнения" : "Загрузить прошивку";
        UploadBtn.ToolTip = exec
            ? "Скопировать выбранные файлы в папку исполнения выбранной версии. Номер ПО не изменится, новой версии не появится — путь показан в предпросмотре слева."
            : "Скопировать файлы на общий диск и завести версию — путь и имя показаны в предпросмотре выше";

        RefreshExecutionBuildPickers();
        UpdatePreview();
    }

    /// <summary>Версии, в которые можно положить конфигурацию, и справочник исполнений шкафа.
    ///
    /// Версии — те же кандидаты, что у «базовой версии» ОПЦ (Database.GetOpcBaseCandidates): живые,
    /// не-ОПЦ, ровно этой связки «подтип + контроллер + HW», от свежих к старым. По умолчанию самая
    /// свежая: конфигурацию почти всегда собирают под текущую прошивку, а положить её в прошлую —
    /// осознанный выбор, а не промах.</summary>
    private void RefreshExecutionBuildPickers()
    {
        if (ExecutionVersionCombo is null || ExecutionPickCombo is null) return;

        var subtypeId = SubtypesSelect.MainSubtype?.Id;
        var mod = CtrlCombo.SelectedItem as ControllerModification;

        var versions = subtypeId is int sid && mod is not null
            ? _services.Db.GetOpcBaseCandidates(sid, mod.ControllerId, mod.HwVersion)
            : new List<FwVersionRecord>();
        var keepVersionId = (ExecutionVersionCombo.SelectedItem as ExecutionTargetOption)?.Version.Id;
        var options = versions
            .Select((v, i) => new ExecutionTargetOption(i == 0 ? $"{v.DisplayVersion}  —  самая свежая" : v.DisplayVersion, v))
            .ToList();
        ExecutionVersionCombo.ItemsSource = options;
        ExecutionVersionCombo.SelectedItem = options.FirstOrDefault(o => o.Version.Id == keepVersionId)
                                             ?? options.FirstOrDefault();

        var keepExecution = ExecutionPickCombo.SelectedItem as string;
        var catalog = subtypeId is int id ? _services.Db.GetSubtypeExecutions(id) : new List<string>();
        ExecutionPickCombo.ItemsSource = catalog;
        ExecutionPickCombo.SelectedItem = catalog.FirstOrDefault(
            x => string.Equals(x, keepExecution, StringComparison.OrdinalIgnoreCase));

        ExecutionVersionHint.Visibility = Visibility.Collapsed;
        if (!ExecutionBuildMode) return;
        if (options.Count == 0)
        {
            ExecutionVersionHint.Text = subtypeId is null || mod is null
                ? "Укажите тип шкафа, подтип и контроллер — тогда станет видно, в какие версии можно положить конфигурацию."
                : "У этой связки шкаф/контроллер/HW ещё нет ни одной версии — класть конфигурацию некуда. Сначала загрузите саму прошивку новой версией.";
            ExecutionVersionHint.Visibility = Visibility.Visible;
        }
        else if (catalog.Count == 0)
        {
            ExecutionVersionHint.Text = "У этого шкафа пока не заведено ни одного исполнения — заведите кнопкой «+ исполнение».";
            ExecutionVersionHint.Visibility = Visibility.Visible;
        }
    }

    /// <summary>Завести исполнение прямо отсюда — как заводят тег. Оно попадает в справочник ШКАФА
    /// (fw_subtype_executions), то есть сразу становится видно и в карточке, и у коллег после обмена
    /// конфигом. Убирают его в другом месте и другим решением (Настройки → Иерархия): «больше так не
    /// выпускаем» — это не то же самое, что «в этой версии не собрали».</summary>
    private void AddExecution_Click(object sender, RoutedEventArgs e)
    {
        if (SubtypesSelect.MainSubtype?.Id is not int subtypeId)
        {
            AppMessageBox.Show("Сначала выберите тип шкафа и подтип — исполнение заводится у шкафа.",
                ExecutionBuildPlacement.DialogTitle, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var raw = TextPromptDialog.Prompt(Window.GetWindow(this), "Новое исполнение шкафа",
            "Название исполнения (например «3 насоса» или «ПЧ Danfoss»):");
        var name = FwExecution.Normalize(raw);
        if (name.Length == 0) return;

        _services.Db.AddSubtypeExecution(subtypeId, name);
        RefreshExecutionBuildPickers();
        // Выбираем именно ту строку, что лежит в справочнике: повторное заведение в другом регистре
        // ничего не добавляет, и выбрать надо уже существующую (Database.AddSubtypeExecution).
        ExecutionPickCombo.SelectedItem = (ExecutionPickCombo.ItemsSource as IEnumerable<string>)?
            .FirstOrDefault(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
        UpdatePreview();
    }

    /// <summary>Что копируем в папку исполнения. Источник тот же, что и у обычной загрузки
    /// (перетащенный файл, набор файлов или папка), — отдельной зоны для конфигурации нет: это те же
    /// файлы прошивки, просто заранее настроенные.
    ///
    /// Из папки берутся файлы ВЕРХНЕГО уровня: FirmwareExecutionBuild.Place кладёт всё в одну папку,
    /// и утащить туда дерево подпапок значило бы склеить разные файлы с одинаковыми именами в один.
    /// О пропущенных подпапках предупреждаем явно (см. Upload_Click), а не умалчиваем.</summary>
    private IReadOnlyList<string> ExecutionSourceFiles()
    {
        if (string.IsNullOrWhiteSpace(_srcPath)) return Array.Empty<string>();
        try
        {
            if (File.Exists(_srcPath)) return new[] { _srcPath! };
            if (Directory.Exists(_srcPath))
                return Directory.GetFiles(_srcPath!, "*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception) { /* недоступный источник — просто «нечего класть» */ }
        return Array.Empty<string>();
    }

    /// <summary>Папка выбранной версии на диске — та, в которой лежит её базовая сборка. Папку могли
    /// переименовать прямо на диске (откат, правка hw), поэтому не доверяем disk_path вслепую, а
    /// спрашиваем FirmwareDiskPresence — тем же способом, что и карточка в выдаче.</summary>
    private string? ExecutionTargetDir() =>
        (ExecutionVersionCombo?.SelectedItem as ExecutionTargetOption)?.Version is { } v
            ? FirmwareDiskPresence.ResolveVersionDir(v.DiskPath, v.VersionRaw) ?? v.DiskPath
            : null;

    /// <summary>Положить конфигурацию — вторая половина Upload_Click. Ни Prepare, ни Register здесь
    /// нет: записи в базе не появляется (docs/firmware-executions.md, § 6).</summary>
    private void PlaceExecutionBuild()
    {
        var execution = ExecutionPickCombo.SelectedItem as string ?? "";
        var files = ExecutionSourceFiles();
        var plan = FirmwareExecutionBuild.Prepare(ExecutionTargetDir(), execution, files);
        if (!plan.Ok)
        {
            AppMessageBox.Show(plan.Error!, ExecutionBuildPlacement.DialogTitle,
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Подпапки источника молча не теряем: оператор должен знать, что уедет только верхний уровень.
        if (Directory.Exists(_srcPath) && SafeSubfolderCount(_srcPath!) > 0
            && AppMessageBox.Show(
                "В выбранной папке есть вложенные папки — в конфигурацию исполнения уедут только файлы верхнего уровня.\n\n"
                + "Продолжить?", ExecutionBuildPlacement.DialogTitle,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        var outcome = ExecutionBuildPlacement.Place(ExecutionTargetDir(), execution, files);
        if (outcome is null) return; // отказались заменять непустую папку — это не ошибка
        if (!outcome.Ok)
        {
            AppMessageBox.Show(outcome.Error ?? "Не получилось положить конфигурацию.",
                ExecutionBuildPlacement.DialogTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var version = (ExecutionVersionCombo.SelectedItem as ExecutionTargetOption)!.Version;
        _host.RefreshDiskStatus();
        // Карточка выдачи, пока не перестроена, продолжает честно писать «конфигурации нет» — а это
        // уже неправда (тот же порядок, что и в SearchView.PlaceExecutionBuild).
        _host.InvalidateSearchResults();
        AppMessageBox.Show(
            $"Конфигурация «{execution}» положена в версию {version.DisplayVersion}:\n{outcome.Folder}\n\n"
            + $"Файлов: {outcome.Copied.Count}. Номер ПО не изменился, новой версии не заведено.",
            "Готово", MessageBoxButton.OK, MessageBoxImage.Information);
        ResetForm();
    }

    private static int SafeSubfolderCount(string dir)
    {
        try { return Directory.GetDirectories(dir).Length; }
        catch (Exception) { return 0; }
    }

    // ── Upload ────────────────────────────────────────────────────────────────

    /// <summary>Асинхронная: копирование прошивки и вложений на сетевой диск (единственная долгая
    /// часть загрузки — гигабайты по общей шаре) идёт в фоновом потоке, обе БД-фазы остаются здесь,
    /// на потоке интерфейса (см. FirmwareUploadService.Prepare/CopyFiles/Register). Раньше окно
    /// стояло колом всё время копирования, без единого признака, что что-то происходит.</summary>
    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        // Второй режим формы: кладём конфигурацию в существующую версию — ни номера, ни записи, ни
        // копирования гигабайтами, поэтому и асинхронности здесь не нужно.
        if (ExecutionBuildMode)
        {
            PlaceExecutionBuild();
            return;
        }

        if (string.IsNullOrEmpty(_srcPath))
        {
            // HMI is versioned as an attachment to a firmware upload (see the "{fwv.Raw}_hmi" naming
            // below and 2f21975) — there is no standalone "just the HMI project" slot to drop it into,
            // so a user who filled in only the HMI drop zone and left the main one empty needs a
            // specific explanation, not the generic firmware-missing warning: they may not realize HMI
            // rides along with a PLC firmware version rather than replacing it. Filed after a real
            // report of "загрузил папку с HMI, а он просит .psl" — the operator had only used the HMI
            // zone and had no idea the main drop zone was still mandatory.
            var noFwMsg = HmiEnabledEffective && !string.IsNullOrEmpty(_hmiPath)
                ? "HMI-проект не загружается отдельно — он прикладывается к версии прошивки ПЛК.\n\n" +
                  "Выберите файл или папку прошивки ПЛК в верхней области (даже если в этой версии изменился только HMI) — HMI-проект уйдёт вместе с ней."
                : "Выберите файл прошивки.";
            AppMessageBox.Show(noFwMsg, "Загрузка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var request = BuildUploadRequest();
        var shortcuts = new Services.ShortcutCreator();

        // Подготовка (БД + проверки) — на потоке интерфейса; на диск здесь ещё ничего не пишется,
        // поэтому оба подтверждения ниже спрашиваются ДО начала копирования, как и раньше.
        var (plan, failure) = FirmwareUploadService.Prepare(_services.Db, _services.Hierarchy, request);

        // Two checks used to pop a Yes/No MessageBox mid-transaction and either continue in place or
        // abort — the service can't show UI, so it hands back NeedsConfirmation instead and expects
        // the SAME request re-submitted with the matching Confirm* flag once the user agrees (see
        // FirmwareUploadService's doc comment). Looping here reproduces the exact original sequence:
        // unknown-extension prompt first (if any), then the destination-exists prompt (if any).
        while (plan is null && failure!.Outcome == FirmwareUploadOutcome.NeedsConfirmation)
        {
            var title = failure.ConfirmationKind switch
            {
                FirmwareConfirmationKind.UnknownExtension => "Неизвестное расширение",
                FirmwareConfirmationKind.UnknownHmiExtension => "Неизвестное расширение HMI",
                _ => "Версия существует",
            };
            var reply = AppMessageBox.Show(failure.ConfirmationMessage ?? "", title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (reply != MessageBoxResult.Yes) return;

            if (failure.ConfirmationKind == FirmwareConfirmationKind.UnknownExtension)
                request.ConfirmUnknownExtension = true;
            else if (failure.ConfirmationKind == FirmwareConfirmationKind.UnknownHmiExtension)
                request.ConfirmUnknownHmiExtension = true;
            else
                request.ConfirmOverwriteExisting = true;

            (plan, failure) = FirmwareUploadService.Prepare(_services.Db, _services.Hierarchy, request);
        }

        FirmwareUploadResult result;
        if (plan is null)
        {
            result = failure!;
        }
        else
        {
            UploadBtn.IsEnabled = false;
            try
            {
                FirmwareUploadCopyResult copy;
                using (_host.BeginBusy($"Загрузка на диск: {FirmwareNaming.CopyableVersionName(plan.Version.Raw, plan.IsOpc, plan.RequestNum, plan.CabinetSn)}"))
                    copy = await Task.Run(() => FirmwareUploadService.CopyFiles(plan, shortcuts,
                        _services.StubWriter()));

                result = copy.IoErrorMessage is not null
                    ? FirmwareUploadResult.IoFailure(copy.IoErrorMessage)
                    : FirmwareUploadService.Register(_services.Db, _services.Hierarchy, plan, copy, shortcuts);
            }
            finally
            {
                UploadBtn.IsEnabled = true;
            }
        }

        switch (result.Outcome)
        {
            case FirmwareUploadOutcome.ValidationFailed:
                var error = result.Errors.FirstOrDefault() ?? "Не удалось загрузить прошивку.";
                AppMessageBox.Show(error, "Загрузка", MessageBoxButton.OK, MessageBoxImage.Warning);
                if (error == "Укажите описание изменений в этой версии.") DescInput.Focus();
                if (error == FirmwareUploadService.SourceNameMissingError) SourceNameInput.Focus();
                // Оба поля ОПЦ пусты — раскрываем «доп. настройки» (они могут быть свёрнуты) и ставим
                // курсор в серийный номер, а не оставляем оператора искать, где именно не заполнено.
                if (error == OpcFields.BothEmptyError)
                {
                    ExtrasExpander.IsExpanded = true;
                    _opcTouched = true;
                    UpdateOpcValidationUi();
                    CabinetSnInput.Focus();
                }
                return;

            case FirmwareUploadOutcome.IoError:
                AppMessageBox.Show(result.IoErrorMessage ?? "", "Ошибка файла", MessageBoxButton.OK, MessageBoxImage.Error);
                return;

            case FirmwareUploadOutcome.Success:
                // ⚠️ Не просто «Загружено», а РЕГИСТРАЦИЯ правки в накопителе (см.
                // MainWindowViewModel.PushCatalogChange). Строка новой прошивки уезжает к коллегам
                // только полным экспортом администратора, а он по умолчанию не делается вовсе
                // (config_push_interval_min = 0) — узкий канал модерации несёт РЕШЕНИЕ, но не саму
                // запись («версия могла ещё не доехать сюда» — Database.ApplyModerationDecisions).
                // Раньше загрузка в накопитель не попадала, плашка «изменений не отправлено» не
                // появлялась, и человек узнавал о том, что прошивки у коллег нет, через день и три
                // скриншота — дословная жалоба «залил две прошивки, у коллеги их наотрез нет».
                // Текст собирается из того, что уже введено в форме: имена типа/подтипа/контроллера
                // в свежей записи ещё пусты (они подтягиваются join'ом только при поиске). Голый
                // номер версии коллеге ничего не говорит — жалоба «в уведомлении написано только
                // номер прошивки, надо ещё отображать что изменилось, какой тип прошивки и в целом
                // больше инфы». Сам формат — FwChangeAnnouncement, он же покрыт тестами.
                _host.PushCatalogChange(
                    FwChangeAnnouncement.Uploaded(
                        (GroupCombo.SelectedItem as EquipmentGroup)?.Name ?? "",
                        SubtypesSelect.MainSubtype?.Name ?? "",
                        (CtrlCombo.SelectedItem as ControllerModification)?.ControllerName ?? "",
                        result.Record!.VersionRaw,
                        result.Record.Execution,
                        result.Record.Description,
                        result.Record.IsOpc, result.Record.RequestNum, result.Record.CabinetSn),
                    result.Record.Id?.ToString() ?? "", result.Record.Released ? NotificationCategory.FirmwarePublished : NotificationCategory.FirmwareModeration);
                // We just wrote files to the disk — refresh the footer file count now instead of
                // letting it sit stale until the next periodic RunSync tick.
                _host.RefreshDiskStatus();
                // Выдача поиска кэшируется между заходами на вкладку — иначе оператор вернулся бы на
                // «Поиск» и не увидел только что загруженное; помечаем её устаревшей явно.
                _host.InvalidateSearchResults();

                var msg = $"Прошивка загружена:\n{result.DestinationFolder}";
                // Дополнительные подтипы легко потерять из виду: файлов у них на диске нет (только
                // ярлык), поэтому явно говорим, сколько записей завелось помимо основной.
                if (result.ExtraFwVersionIds.Count > 0)
                    msg += $"\n\nТа же версия добавлена ещё для {result.ExtraFwVersionIds.Count} подтип(ов) — ярлыком, без копирования файлов.";
                // Наследование тегов с предыдущей версии — то же правило, что и у подтипов выше: молча
                // дописанный тег легко потерять из виду, поэтому называем и сами теги, и версию-источник.
                if (result.InheritedTags.Count > 0)
                    msg += $"\n\nПеренесены теги версии {result.InheritedTagsFromVersion}: {string.Join(", ", result.InheritedTags)}";
                // Конфигурации шкафов (см. FirmwareConfigService) переезжают на новую версию целиком —
                // говорим об этом прямо, иначе заготовленный ряд комплектаций выглядит как пропавший.
                if (result.CarriedOverConfigs.Count > 0)
                    msg += $"\n\nПеренесены конфигурации шкафов ({result.CarriedOverConfigs.Count}): {string.Join(", ", result.CarriedOverConfigs)}";
                if (result.Warnings.Count > 0)
                    msg += "\n\nПредупреждения:\n" + string.Join("\n", result.Warnings);
                AppMessageBox.Show(msg, "Готово", MessageBoxButton.OK, MessageBoxImage.Information);

                OfferLfsBuild(result);
                ResetForm();
                return;
        }
    }

    /// <summary>Выложили исходник .psl без собранного .lfs — предлагаем собрать его прямо сейчас.
    ///
    /// Жалоба: «если загружают psl, чтобы у наладчика при поиске уже был lfs». Сборка при
    /// заливке в контроллер этого не даёт: она случается позже, на чужой машине, и результат оседает
    /// в её локальной рабочей области. Здесь .lfs собирается изолированным SMLogix (к ПЛК не
    /// подключаемся, см. LfsConversionService) и кладётся в папку версии НА ДИСКЕ — то есть его
    /// сразу видят все.
    ///
    /// Спрашиваем, а не делаем молча: сборка занимает минуты и требует установленного SMLogix,
    /// которого на машине программиста может не быть — в этом случае просто говорим, что LFS можно
    /// собрать позже в модерации, и не мешаем закончить загрузку.</summary>
    private void OfferLfsBuild(FirmwareUploadResult result)
    {
        if (result.Record is not { } record) return;

        // Pixel не грузится через Segnetics Loader — его прошивка это проект .psl, его открывают в
        // SMLogix. Значит .lfs собирать не нужно (и нечем — загрузчика для Pixel нет). Предлагать
        // сборку тут — ровно то, из-за чего «на Pixel зачем-то LFS создали». Имя контроллера берём с
        // формы: в записи после загрузки CtrlName не заполняется.
        var ctrlName = (CtrlCombo.SelectedItem as ControllerModification)?.ControllerName ?? "";
        if (!ControllerLoadMethod.SupportsLoader(ctrlName)) return;

        var decision = LfsConversionService.Decide(result.DestinationFolder, null, record.ExecutableHint, record.VersionRaw);
        if (decision.Need != LfsConversionNeed.Build || decision.Plan is null) return;

        var backend = FirmwareLoaderFactory.Create(_services.Cfg.LoaderExePath());
        if (!backend.IsAvailable)
        {
            _host.ShowStatus(
                "У версии есть только исходник .psl. Собрать .lfs на этой машине нечем — " +
                "Segnetics Loader Automation не найден; сделайте это в «Модерация прошивок».",
                category: NotificationCategory.LoaderBuild);
            return;
        }

        var reply = AppMessageBox.Show(
            "В этой версии выложен исходник .psl, а собранного .lfs нет — наладчик при поиске увидит только исходник.\n\n" +
            "Собрать .lfs сейчас и положить его рядом с .psl в папке версии на диске?\n" +
            "Сборка идёт на этой машине и занимает несколько минут; ПЛК для неё не нужен.",
            "Собрать LFS", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (reply != MessageBoxResult.Yes) return;

        // Сборка идёт минутами и больше не запирает программу: страница загрузки остаётся рабочей,
        // можно сразу готовить следующую версию. Итог придёт уведомлением (см. LoaderDialog).
        LoaderDialog.StartBuild(Window.GetWindow(this), _services.Cfg, new LoaderJob
        {
            VersionName = record.VersionRaw,
            VersionCaption = record.DisplayVersion,
            SourcePath = decision.Plan.PslPath,
            NetworkFolder = decision.Plan.Publish.NetworkFolder ?? "",
        }, _host, _services.Operations, built =>
        {
            if (!built) return;
            _host.ShowStatus($"LFS собран и выложен рядом с исходником: {record.DisplayVersion}",
                category: NotificationCategory.LoaderBuild);
            _host.InvalidateSearchResults();
        });
    }

    private FirmwareUploadRequest BuildUploadRequest()
    {
        var group = GroupCombo.SelectedItem as EquipmentGroup;
        var mod = CtrlCombo.SelectedItem as ControllerModification;
        var launchTypes = _launchChecks.Selected;

        return new FirmwareUploadRequest
        {
            SourcePath = _srcPath ?? "",
            SourceMainFile = _folderMainFile ?? "",
            SourceFolderFiles = _folderExtraFiles.ToList(),
            Group = group,
            Subtype = SubtypesSelect.MainSubtype,
            ExtraSubtypes = SubtypesSelect.ExtraSubtypes,
            Modification = mod,
            LaunchTypes = launchTypes,
            Description = DescInput.Text.Trim(),
            IncludeDateInVersion = IncludeDateCheck.IsChecked == true,
            KeepSwVersion = KeepSwVersionCheck.IsChecked == true,
            SourceNameOverride = SourceNameInput.Text.Trim(),
            OpcEnabled = IsOpc,
            OpcBaseSwVersion = SelectedOpcBaseSw,
            Execution = ExecutionCombo.Text,
            RequestNumRaw = ReqNumInput.Text,
            CabinetSnRaw = CabinetSnInput.Text,
            Reservation = GetSelectedReservation(),
            RootPath = _services.Cfg.RootPath(),
            // Копия инструкции на хостинге — та самая, которую открывает QR-код с наклейки. null,
            // пока не вписаны ключи доступа: загрузка версии от этого не меняется вовсе.
            InstructionPublisher = _services.Publisher(),
            // Новая версия ВСЕГДА заводится с пятью своими папками, а прошивка ложится в «Прошивка».
            // Раньше это зависело от ConfigService.DiskLayoutV2 — флага «диск уже перестроен», — и
            // получалась ловушка: на диске, где перестраивать нечего (все версии заведены программой
            // и уже канонические, либо диск вообще новый), флаг не ставился никогда, и прошивка
            // продолжала ложиться в корень папки версии. Ровно жалоба «кладёт прошивку в корень, а не
            // в папку „Прошивка“». Смешанный диск поддерживается с самого начала (VersionLayout —
            // режим совместимости), так что новые версии могут быть в новой раскладке независимо от
            // того, дошли ли руки перестроить старые.
            NewDiskLayout = true,
            IoMapSourcePath = IoMapInput.Text,
            InstructionsSourcePath = InstructionsInput.Text,
            ModbusMapSourcePath = ModbusMapInput.Text,
            HmiEnabled = HmiEnabledEffective,
            HmiSourcePath = _hmiPath ?? "",
            ExecutableHint = _executableHint ?? "",
            HmiExecutableHint = _hmiExecutableHint ?? "",
            Tags = TagsEditor.Tags.ToList(),
            AuthorUserName = _services.CurrentUserName,
        };
    }

    private void ResetForm()
    {
        // Файлы уже скопированы на диск (или оператор нажал «Очистить данные») — временные папки,
        // собранные из наборов перетащенных файлов, больше не нужны.
        CleanupStaged();
        _srcPath = null;
        _autoDetectedModId = null;
        _executableHint = null;
        _folderMainFile = null;
        _folderExtraFiles = new List<string>();
        _hmiExecutableHint = null;
        DropZoneLabel.Text = "Перетащите файл, папку или несколько файлов сюда\n\nили нажмите для выбора";
        SubtypesSelect.ClearAll();
        GroupCombo.SelectedIndex = -1;
        CtrlCombo.SelectedIndex = -1;
        OpcCheck.IsChecked = false;
        // Исполнение — признак КОНКРЕТНОЙ прошивки, а не привычка оператора: оставленное от прошлой
        // загрузки, оно молча увело бы следующую, ни с чем не связанную версию в чужую линейку (та же
        // причина, что и у KeepSwVersionCheck ниже).
        ExecutionCombo.Text = "";
        ReqNumInput.Text = "";
        CabinetSnInput.Text = "";
        _opcTouched = false;
        UpdateOpcValidationUi();
        // Одноразовый флажок на конкретную загрузку, а не общая привычка (в отличие от IncludeDateCheck,
        // который сознательно НЕ сбрасывается здесь) — оставленный включённым по инерции молча увёл бы
        // sw-номер СЛЕДУЮЩЕЙ, уже не связанной загрузки назад к прежнему значению.
        KeepSwVersionCheck.IsChecked = false;
        // По той же причине, что и галочка выше: номер относится к КОНКРЕТНОЙ сборке, и забытый
        // в поле он молча увёл бы номер следующей, ни с чем не связанной загрузки.
        _launchChecks.ClearAll();
        DescInput.Text = "";
        TagsEditor.Configure(System.Array.Empty<string>(), () => _services.Db.GetAllTags());
        IoMapInput.Text = "";
        InstructionsInput.Text = "";
        ModbusMapInput.Text = "";
        HmiCheck.IsChecked = false;
        HmiSection.Visibility = Visibility.Collapsed;
        _hmiPath = null;
        _hmiExecutableHint = null;
        HmiPathLabel.Text = HmiPathPlaceholder;
        StatusLabel.Text = "";
        RefreshReservationPicker();
        UpdatePreview();
        UpdateUnifiedPreview();
    }

    // ── Rollback ──────────────────────────────────────────────────────────────

    private void Rollback_Click(object sender, RoutedEventArgs e)
    {
        if (SubtypesSelect.MainSubtype is not EquipmentSubType subtype || CtrlCombo.SelectedItem is not ControllerModification mod)
        {
            AppMessageBox.Show("Выберите тип шкафа, подтип и контроллер.", "Откат", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var last = _services.Db.GetLastActiveFwVersion(subtype.Id!.Value, mod.ControllerId, mod.HwVersion);
        if (last is null)
        {
            AppMessageBox.Show("Нет активных версий для отката.", "Откат", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        // Пока в папку версии пишет долгая операция (сборка LFS, заливка), менять каталог
        // нельзя: на диске остался бы файл, которому в базе больше ничего не отвечает.
        if (BusySubjectGuard.Blocked(_services, last.DiskPath, "Откат версии")) return;

        var reply = AppMessageBox.Show(
            $"Откатить версию {last.DisplayVersion}?\n\nЗапись в базе будет помечена как откатанная.\nСледующая загрузка получит тот же SW-номер заново.\nФайлы на диске останутся нетронутыми.",
            "Откат версии", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        _services.Db.RollbackFwVersion(last.Id!.Value);
        UpdatePreview();
        _host.InvalidateSearchResults();
        // Откат меняет то, что коллеги видят в выдаче, — значит это тоже неотправленная правка, а не
        // просто сообщение в статус-строке (см. случай Success выше).
        _host.PushCatalogChange($"Откатана версия {last.DisplayVersion}",
            last.Id?.ToString() ?? "", NotificationCategory.FirmwareCatalogChanged);
    }
}
