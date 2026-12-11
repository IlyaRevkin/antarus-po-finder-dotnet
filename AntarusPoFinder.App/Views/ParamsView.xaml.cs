using System.Collections.Generic;
using System;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

public partial class ParamsView : UserControl
{
    private readonly AppServices _services;
    private readonly IAppHost _host;
    private string? _srcPath;

    /// <summary>Все подтипы справочника вместе с именем своего типа шкафа — пул кандидатов и для
    /// чек-комбобокса загрузки, и для диалога правки подтипов у уже загруженного файла.</summary>
    private List<ParamFileLinkService.SubtypeTarget> _subtypeTargets = new();

    private class ParamFileRow
    {
        public int Id { get; init; }
        public int? SubtypeId { get; init; }
        public string Filename { get; init; } = "";
        public string GroupSubtypeDisplay { get; init; } = "";
        public string Manufacturer { get; init; } = "";
        public string Tags { get; init; } = "";
        public string TagsDisplay => string.IsNullOrWhiteSpace(Tags) ? "—" : Tags;
        public string DateOnly { get; init; } = "";
        public string Description { get; init; } = "";
        public string DiskPath { get; init; } = "";

        /// <summary>Исходная запись целиком — диалогу правки подтипов нужны поля, которых в таблице
        /// нет (дата загрузки в полном виде, описание), а перечитывать её из БД по Id ради этого
        /// незачем: список только что оттуда и прочитан.</summary>
        public ParamFile Source { get; init; } = new();
    }

    public ParamsView(AppServices services, IAppHost host)
    {
        InitializeComponent();
        _services = services;
        _host = host;
        Loaded += (_, _) => PopulateCombos();

        // ПАРАМЕТРЫ — ВСЕГДА ТАБЛИЦА, без файлового пути: «не зависим от файлов, чиста старого
        // диска и тп не нужна». Поэтому карточка загрузки файла скрыта, и разовая чистка двойников
        // на диске не запускается вовсе — чистить нечего, этим путём больше не ходят
        // (CleanDiskDuplicatesOnceAsync остаётся на месте, но отсюда не зовётся).
        UploadCard.Visibility = Visibility.Collapsed;
        TablesCard.Visibility = Visibility.Visible;
        // Карточки файлов нет совсем. Раньше она оставалась «прежним порядком» на тот случай, если
        // .par понадобится вынести наружу, — но сам по себе список файлов на экране означал, что
        // порядка два, и человек честно спрашивал, который из них нынешний. Теперь ответ один:
        // параметры — это таблица, а файл собирается по требованию кнопками экспорта
        // и живёт ровно столько, сколько нужно, чтобы его донести.
        FilesCard.Visibility = Visibility.Collapsed;
        Loaded += (_, _) => ReloadTables();
    }

    // ── ТАБЛИЦЫ ПАРАМЕТРОВ ──────────────────────────────────────────────────────────────────
    //
    // Экран без файла: человек видит СПИСОК ТАБЛИЦ, а не список .par, из которых их когда-то
    // вычитали. Показываются и свободные, и ещё привязанные к файлам — иначе всё накопленное до
    // перехода просто пропало бы с глаз, а перенос («Отвязать от файла») запускать было бы не из чего.

    private sealed class ParamTableRow
    {
        public ParamTable Source { get; init; } = new();
        public string Name => Source.Name;
        public string Manufacturer => string.IsNullOrWhiteSpace(Source.Manufacturer) ? "—" : Source.Manufacturer;
        public string TagsDisplay => string.IsNullOrWhiteSpace(Source.Tags) ? "—" : Source.Tags;
        public bool Standalone => Source.DiskPath.Length == 0 && Source.Filename.Length == 0;

        /// <summary>К каким шкафам таблица относится — одной строкой. Считается при чтении списка
        /// (ParamTableBinding.Of): у свободной таблицы привязка своя, у таблицы при файле выводится
        /// из записей файла, и спрашивать надо одно и то же место, а не разбираться здесь заново.</summary>
        public string Subtypes { get; init; } = "";

        public string SubtypesDisplay => Subtypes.Length == 0 ? "—" : Subtypes;
        public string Origin => Standalone ? "свободная" : Source.Filename;
        public string DateOnly
        {
            get
            {
                var stamp = Source.UpdatedAt.Length > 0 ? Source.UpdatedAt : Source.CreatedAt;
                return stamp.Length >= 10 ? stamp[..10] : stamp;
            }
        }
    }

    private List<ParamTableRow> _tableRows = new();

    private void ReloadTables()
    {
        _tableRows = _services.Db.GetParamTables()
            .Select(t => new ParamTableRow
            {
                Source = t,
                Subtypes = string.Join(", ", ParamTableBinding
                    .Of(_services.Db, t, _services.Hierarchy, _services.Cfg.RootPath())
                    .Links.Select(l => l.Display)),
            })
            .ToList();
        ApplyTableFilter();
    }

    private void ApplyTableFilter()
    {
        var query = (TableSearchInput.Text ?? "").Trim();
        var shown = query.Length == 0
            ? _tableRows
            : _tableRows.Where(r =>
                r.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.Source.Manufacturer.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.Source.Tags.Contains(query, StringComparison.OrdinalIgnoreCase)
                // Тип и подтип шкафа — наравне с названием: таблицу ищут «по ПЖ 2.0», а не по
                // имени документа, которого никто не помнит.
                || r.Subtypes.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        TablesGrid.ItemsSource = shown;
        // Первая строка выбирается сама: кнопки над списком обязаны работать сразу, а не после
        // того, как человек догадается щёлкнуть по строке. Это и есть жалоба «не интуитивно
        // понятно, что нужно кликнуть на сам файл, прежде чем нажать „открыть"».
        if (shown.Count > 0 && TablesGrid.SelectedIndex < 0) TablesGrid.SelectedIndex = 0;
        TablesEmptyHint.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TablesEmptyHint.Text = _tableRows.Count > 0 && shown.Count == 0
            ? "По запросу ничего не нашлось."
            : "Таблиц пока нет. «Новая таблица…» заведёт пустую — строки набиваются вручную, файл для этого не нужен.";
        // Счётчик показывает и сколько ещё не перенесено: пока в списке есть «при файле», переход
        // на свободные таблицы не закончен, и молчать об этом — значит оставить работу незамеченной.
        var attached = _tableRows.Count(r => !r.Standalone);
        DetachAllBtn.Visibility = attached > 0 ? Visibility.Visible : Visibility.Collapsed;
        TablesCountLabel.Text = attached == 0
            ? $"Таблиц: {shown.Count}"
            : $"Таблиц: {shown.Count} · при файлах: {attached}";
    }

    private void TableSearch_Changed(object sender, TextChangedEventArgs e) => ApplyTableFilter();

    private void NewTable_Click(object sender, RoutedEventArgs e)
    {
        OpenTablesWindow(null);
        ReloadTables();
    }

    /// <summary>Завести таблицу сразу из текстового файла. Окно таблиц спрашивает файл само, не
    /// дожидаясь, пока человек найдёт в нём кнопку «Из файла…»: именно её ненаходимость и была
    /// жалобой (тикет от 18.11.2026).</summary>
    private void NewTableFromText_Click(object sender, RoutedEventArgs e)
    {
        new ParamTableWindow(_services, _host, "", "", "", startImport: true)
        {
            Owner = Window.GetWindow(this),
        }.ShowDialog();
        ReloadTables();
    }

    private void OpenTable_Click(object sender, RoutedEventArgs e) => OpenSelectedTable();

    private void TablesGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e) => OpenSelectedTable();

    private void OpenSelectedTable()
    {
        // Ругаться на человека за то, что он не угадал порядок действий, — худший из ответов.
        // Жалоба дословно: «не интуитивно понятно, что нужно кликнуть на сам файл, прежде чем
        // нажать „открыть"». Поэтому: строка выбирается сама при загрузке списка (см. ReloadTables),
        // кнопка гаснет, когда выбирать нечего, а это окно остаётся только на случай, когда список
        // вообще пуст — там и правда открывать нечего.
        if (TablesGrid.SelectedItem is not ParamTableRow row)
        {
            if (TablesGrid.Items.Count > 0) { TablesGrid.SelectedIndex = 0; row = (ParamTableRow)TablesGrid.SelectedItem; }
            else return;
        }

        // Таблица при файле открывается В СВОЁМ, файловом окне: там у неё есть привязка к подтипам
        // шкафов, и показать её «свободной» значило бы спрятать эту привязку до самого переноса.
        if (row.Standalone) OpenTablesWindow(row.Source.Id);
        else new ParamTableWindow(_services, _host, row.Source.DiskPath, row.Source.Filename,
                 row.Source.Filename, row.Source.Id) { Owner = Window.GetWindow(this) }.ShowDialog();

        ReloadTables();
    }

    private void OpenTablesWindow(int? selectId) =>
        new ParamTableWindow(_services, _host, "", "", "", selectId) { Owner = Window.GetWindow(this) }.ShowDialog();

    private void DetachTable_Click(object sender, RoutedEventArgs e)
    {
        if (TablesGrid.SelectedItem is not ParamTableRow row || row.Source.Id is not int id)
        {
            AppMessageBox.Show("Выберите таблицу.", "Параметры", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (row.Standalone)
        {
            AppMessageBox.Show("Эта таблица уже свободная.", "Параметры", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!ParamTableEditing.CanEdit(_services.Cfg.CurrentRole()))
        {
            AppMessageBox.Show("Править таблицы параметров может программист или администратор.",
                "Параметры", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var answer = AppMessageBox.Show(
            $"Отвязать «{row.Name}» от файла {row.Source.Filename}?" + Environment.NewLine + Environment.NewLine
            + "Значения, ревизии и теги остаются. Пропадает привязка к файлу на диске, а подтипы "
            + "шкафов, которые из этого файла выводились, запишутся самой таблице — дальше они "
            + "правятся в ней («Свойства…»).",
            "Отвязать от файла", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        // Привязка к шкафам переносится в саму таблицу, а не теряется: до отвязки она выводилась
        // из записей файла, после — выводить не из чего (см. ParamTableBinding.Detach).
        var kept = ParamTableBinding.Detach(_services.Db, row.Source, _services.Hierarchy, _services.Cfg.RootPath());
        _host.PushCatalogChange(kept > 0
            ? $"Таблица параметров «{row.Name}» отвязана от файла, подтипов сохранено: {kept}"
            : $"Таблица параметров «{row.Name}» отвязана от файла", category: NotificationCategory.FirmwareCatalogChanged);
        ReloadTables();
    }

    /// <summary>Перенести ВСЕ таблицы в свободные одним действием.
    ///
    /// Показывается, только пока есть что переносить, и спрашивает ровно один раз — на весь список:
    /// «уходим от файлов» это решение про порядок работы, а не про конкретную таблицу. Отдельная
    /// отмена не нужна — обратный ход есть и так: привязку к файлу заводят заново из окна таблицы,
    /// а сами значения эта операция не трогает вовсе.</summary>
    private void DetachAll_Click(object sender, RoutedEventArgs e)
    {
        if (!ParamTableEditing.CanEdit(_services.Cfg.CurrentRole()))
        {
            AppMessageBox.Show("Править таблицы параметров может программист или администратор.",
                "Параметры", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var attached = _tableRows.Where(r => !r.Standalone && r.Source.Id is int).ToList();
        if (attached.Count == 0) return;

        var answer = AppMessageBox.Show(
            $"Отвязать от файлов все таблицы — их {attached.Count}?" + Environment.NewLine + Environment.NewLine
            + "Значения, ревизии и теги остаются. Пропадает привязка к .par на диске, а подтипы "
            + "шкафов, которые из него выводились, запишутся самим таблицам — дальше они правятся "
            + "в каждой из них («Свойства…»).",
            "Перенести все", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        var root = _services.Cfg.RootPath();
        foreach (var row in attached)
            ParamTableBinding.Detach(_services.Db, row.Source, _services.Hierarchy, root);

        _host.PushCatalogChange($"Таблицы параметров отвязаны от файлов: {attached.Count}", category: NotificationCategory.FirmwareCatalogChanged);
        ReloadTables();
    }

    /// <summary>Разовая чистка файлов-двойников «имя (что-то).ext», уже наплодившихся в папках
    /// параметров (см. ParamFileDuplicateCleanup — там же разбор, почему текущий код приложения их
    /// создать не может и откуда они, скорее всего, взялись). Делается один раз на машину, при
    /// первом открытии страницы «Параметры», и только если сетевой диск сейчас доступен — иначе
    /// флаг не ставится и попытка повторится в следующий раз.
    ///
    /// Обход диска уходит в фон, а вся работа с БД остаётся на UI-потоке: Database — одно соединение
    /// SQLite, и лезть в него из двух потоков одновременно нельзя.</summary>
    private async Task CleanDiskDuplicatesOnceAsync()
    {
        if (_duplicateCleanupStarted) return;
        _duplicateCleanupStarted = true;
        if (_services.Db.GetSetting(ParamFileDuplicateCleanup.DoneFlagKey) == "true") return;

        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return;

        var targets = ParamFileDuplicateCleanup.Targets(_services.Db);
        if (targets.Count == 0)
        {
            _services.Db.SetSetting(ParamFileDuplicateCleanup.DoneFlagKey, "true");
            return;
        }

        var paramsRoot = Path.Combine(root, "Параметры");
        ParamFileDuplicateCleanup.Result result;
        try
        {
            result = await Task.Run(() => ParamFileDuplicateCleanup.CleanFolders(targets, paramsRoot));
        }
        catch
        {
            // Диск отвалился посреди обхода — флаг не ставим, попробуем в следующий раз.
            return;
        }

        ParamFileDuplicateCleanup.ArchiveRemovedRows(_services.Db, result.Removed);
        _services.Db.SetSetting(ParamFileDuplicateCleanup.DoneFlagKey, "true");

        if (result.Removed.Count > 0)
        {
            _host.ShowStatus($"Убраны дубликаты файлов параметров: {result.Removed.Count}",
                category: NotificationCategory.FirmwareCatalogChanged);
            // Записи снятых двойников архивированы — это те же надгробия, что и при удалении вручную,
            // и им нужен тот же толчок к отправке (см. DeleteRow_Click).
            _host.PushCatalogChange($"Убраны дубликаты файлов параметров: {result.Removed.Count}", category: NotificationCategory.FirmwareCatalogChanged);
            ReloadTable();
        }
        // Всё сомнительное — не удалено, а показано человеку: решать ему.
        if (result.Skipped.Count > 0)
            _host.ShowStatus($"Похожие на дубликаты файлы параметров оставлены как есть ({result.Skipped.Count}): "
                + string.Join("; ", result.Skipped.Take(3)), category: NotificationCategory.FirmwareCatalogChanged);
    }

    private bool _duplicateCleanupStarted;

    /// <summary>Та же чистка, но по кнопке и с отчётом: сколько прежних редакций убрано в подпапку,
    /// сколько точных копий удалено, что оставлено «на разбор» и — отдельно — сколько записей
    /// ссылается на файл, которого на диске уже нет.
    ///
    /// Висячие записи здесь только ПОКАЗЫВАЮТСЯ, а не удаляются: ровно так же выглядит временно
    /// отвалившаяся шара, а удалённая запись уедет тумбстоуном ко всем коллегам — цена ошибки
    /// несоразмерна пользе от автоматизма. Убрать их можно построчно, кнопкой «Удалить запись».</summary>
    private async void Tidy_Click(object sender, RoutedEventArgs e)
    {
        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            AppMessageBox.Show("Сетевой диск сейчас недоступен — чистку папок делать не по чему.",
                "Параметры", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var targets = ParamFileDuplicateCleanup.Targets(_services.Db);
        var rows = _services.Db.GetParamFiles();
        var paramsRoot = Path.Combine(root, "Параметры");

        ParamFileDuplicateCleanup.Result result;
        List<string> missing;
        try
        {
            TidyBtn.IsEnabled = false;
            using (_host.BeginBusy("Проверка папок параметров"))
            {
                result = await Task.Run(() => ParamFileDuplicateCleanup.CleanFolders(targets, paramsRoot));
                missing = await Task.Run(() => rows
                    .Where(r => !string.IsNullOrWhiteSpace(r.DiskPath) && !string.IsNullOrWhiteSpace(r.Filename))
                    .Where(r => !File.Exists(Path.Combine(r.DiskPath, r.Filename)))
                    .Select(r => Path.Combine(r.DiskPath, r.Filename))
                    .Distinct()
                    .ToList());
            }
        }
        catch (Exception ex)
        {
            AppMessageBox.Show(ex.Message, "Параметры", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        finally
        {
            TidyBtn.IsEnabled = true;
        }

        ParamFileDuplicateCleanup.ArchiveRemovedRows(_services.Db, result.Removed);
        if (result.Removed.Count > 0)
            _host.PushCatalogChange($"Убраны дубликаты файлов параметров: {result.Removed.Count}", category: NotificationCategory.FirmwareCatalogChanged);
        ReloadTable();

        var report = new List<string>();
        report.Add(result.Tidied.Count > 0
            ? $"Прежних редакций убрано в подпапку «{ParamFileUploadService.ArchiveFolderName}»: {result.Tidied.Count}"
            : "Прежних редакций, лежащих не на своём месте, не нашлось.");
        if (result.Removed.Count > 0) report.Add($"Удалено точных копий-двойников: {result.Removed.Count}");
        if (missing.Count > 0)
            report.Add($"Записей, за которыми на диске нет файла: {missing.Count}. Они не удалены — проверьте и уберите кнопкой «Удалить запись»:"
                + Environment.NewLine + string.Join(Environment.NewLine, missing.Take(10)));
        if (result.Skipped.Count > 0)
            report.Add("Оставлено как есть (отличается от актуального файла либо не прочиталось):"
                + Environment.NewLine + string.Join(Environment.NewLine, result.Skipped.Take(10)));

        AppMessageBox.Show(string.Join(Environment.NewLine + Environment.NewLine, report),
            "Параметры", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>Страница живёт в кэше между переходами (MainWindowViewModel._pageCache), поэтому
    /// справочники в комбобоксах — те, что были на момент её первой отрисовки. Всё, что поменялось
    /// потом (в Настройках или прилетело синхронизацией с другой машины), до неё не доезжало: новый
    /// производитель не появлялся, удалённый тип шкафа продолжал предлагаться.</summary>
    public void RefreshIfActive() => PopulateCombos();

    private void PopulateCombos()
    {
        var prevGroupId = (GroupCombo.SelectedItem as EquipmentGroup)?.Id;
        var prevManuf = ManufCombo.SelectedItem as string;

        var groups = _services.Db.GetAllEquipmentGroups();
        var manufs = _services.Db.GetParamManufacturers();

        // Подтипы — из ВСЕХ типов шкафа сразу, а не только из выбранного: один файл параметров
        // частотника подходит нескольким типам (у прошивки ПЛК так не бывает, поэтому в «Загрузке ПО»
        // список остался в пределах группы). Показывается при этом всё равно выбранный тип — сужением
        // (SetGroupFilter), а не пересборкой списка, иначе отметка подтипа другого типа терялась бы
        // при первом же переключении «Тип шкафа». Остальные типы открывает галочка внутри списка.
        var groupNames = groups.ToDictionary(g => g.Id ?? 0, g => g.Name);
        _subtypeTargets = _services.Db.GetAllEquipmentSubtypes()
            .Where(s => s.Id is not null)
            .Select(s => new ParamFileLinkService.SubtypeTarget(s,
                groupNames.TryGetValue(s.GroupId, out var name) ? name : ""))
            .ToList();

        // Ничего не выбирается автоматически при первом открытии страницы (-1), как и в
        // UploadView.ReloadCombos — молчаливый выбор первого типа/подтипа/производителя делал
        // слишком лёгкой загрузку файла параметров не в тот шкаф незаметно для оператора. При
        // повторном заходе на страницу (RefreshIfActive) прежний выбор восстанавливается, если он
        // всё ещё валиден — иначе он бы сбрасывался на каждый переход между вкладками.
        GroupCombo.ItemsSource = groups;
        GroupCombo.SelectedIndex = prevGroupId is not null
            ? Math.Max(0, groups.FindIndex(g => g.Id == prevGroupId))
            : -1;
        PopulateSubtypes();

        ManufCombo.ItemsSource = manufs;
        ManufCombo.SelectedIndex = prevManuf is not null
            ? Math.Max(0, manufs.FindIndex(m => m == prevManuf))
            : -1;

        var filterGroups = new System.Collections.Generic.List<EquipmentGroup> { new() { Id = null, Name = "Все группы" } };
        filterGroups.AddRange(groups);
        FilterGroupCombo.ItemsSource = filterGroups;
        FilterGroupCombo.SelectedIndex = 0;

        var filterManufs = new System.Collections.Generic.List<string> { "Все производители" };
        filterManufs.AddRange(manufs);
        FilterManufCombo.ItemsSource = filterManufs;
        FilterManufCombo.SelectedIndex = 0;
    }

    private void ShowAllButton_Click(object sender, RoutedEventArgs e)
    {
        var expanding = ListContentPanel.Visibility != Visibility.Visible;
        ListContentPanel.Visibility = expanding ? Visibility.Visible : Visibility.Collapsed;
        ShowAllButton.Content = expanding ? "Свернуть список" : "Все загруженные";
        // Row actions need the table actually open to act on a selection — collapsed together with
        // it, not just left dangling above a hidden grid (see the XAML comment on this StackPanel).
        var rowActionsVisibility = expanding ? Visibility.Visible : Visibility.Collapsed;
        OpenFileBtn.Visibility = rowActionsVisibility;
        ParamTableBtn.Visibility = rowActionsVisibility;
        // Перенос — действие не над строкой, а над всеми файлами сразу, но живёт в том же ряду:
        // раскрытый список и есть то, на что он подействует, и показывать кнопку над свёрнутой
        // таблицей значило бы предлагать перенос вслепую.
        BulkImportBtn.Visibility = rowActionsVisibility;
        TidyBtn.Visibility = rowActionsVisibility;
        OpenFolderBtn.Visibility = rowActionsVisibility;
        EditTagsBtn.Visibility = rowActionsVisibility;
        EditSubtypesBtn.Visibility = rowActionsVisibility;
        DeleteRowBtn.Visibility = rowActionsVisibility;
        if (expanding) ReloadTable();
    }

    /// <summary>Наполняет единый чек-комбобокс подтипов (SubtypesSelect) под текущую группу — как и
    /// в UploadView, раньше это был отдельный ComboBox (основной подтип) плюс SetItems с исключённым
    /// основным для второго контрола, теперь один SetItems на полный список. Текущая отметка
    /// сохраняется по валидности ID (см. SubtypeMultiSelect.SetItems) — первый подтип группы больше
    /// НЕ отмечается автоматически (раньше отмечался, чтобы форма была готова к загрузке без лишнего
    /// клика, но это же незаметно позволяло загрузить файл не в тот подтип): по умолчанию ничего не
    /// выбрано, как и у GroupCombo/ManufCombo (см. PopulateCombos), оператор выбирает подтип явно.</summary>
    private void PopulateSubtypes()
    {
        SubtypesSelect.SetItems(_subtypeTargets.Select(t => t.Subtype),
            groupNamesBySubtypeId: _subtypeTargets.ToDictionary(t => t.Id, t => t.GroupName));
        ApplySubtypeGroupFilter();
    }

    /// <summary>Сужает список подтипов до выбранного типа шкафа — сам набор кандидатов при этом не
    /// меняется, поэтому уже отмеченные подтипы других типов остаются отмеченными и видимыми
    /// (см. SubtypeMultiSelect.SetGroupFilter).</summary>
    private void ApplySubtypeGroupFilter() =>
        SubtypesSelect.SetGroupFilter((GroupCombo.SelectedItem as EquipmentGroup)?.Id);

    private void GroupCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplySubtypeGroupFilter();

    private void BrowseFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Выбрать файл параметров" };
        if (dlg.ShowDialog() == true)
            SetFile(dlg.FileName);
    }

    /// <summary>Клик по самой drag&amp;drop-зоне — то же самое, что нажать кнопку выбора файла (её
    /// саму убрали, см. XAML) — тот же приём, что DropZone_Click в UploadView.</summary>
    private void DropZone_Click(object sender, MouseButtonEventArgs e) => BrowseFile_Click(sender, e);

    private void SetFile(string path)
    {
        _srcPath = path;
        DropZoneLabel.Text = Path.GetFileName(path);
    }

    private void DropZone_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void DropZone_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
            SetFile(files[0]);
    }

    /// <summary>Копирование на сетевой диск — в фоновом потоке, с индикатором внизу окна: файлы
    /// параметров бывают увесистые, а шара компании регулярно отвечает через раз.</summary>
    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_srcPath) || !File.Exists(_srcPath))
        {
            AppMessageBox.Show("Выберите файл параметров.", "Загрузка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (SubtypesSelect.MainSubtype is not EquipmentSubType subtype)
        {
            AppMessageBox.Show("Выберите хотя бы один подтип шкафа.", "Загрузка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var manuf = (ManufCombo.SelectedItem as string)?.Trim();
        if (string.IsNullOrEmpty(manuf))
        {
            AppMessageBox.Show("Выберите производителя.", "Загрузка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var root = _services.Cfg.RootPath();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            AppMessageBox.Show("Путь к диску не задан. Проверьте Настройки.", "Загрузка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // Тип шкафа берётся у ОСНОВНОГО подтипа, а не из GroupCombo: отмеченным основным может
        // оказаться подтип другого типа (список охватывает все типы), и тогда файл ушёл бы в папку
        // чужого типа. GroupCombo — только сужение списка, не адрес на диске.
        var primaryTarget = _subtypeTargets.FirstOrDefault(t => t.Id == subtype.Id);
        if (primaryTarget is null) return;

        var dstFolder = _services.Hierarchy.ParamsPath(root, primaryTarget.GroupName, subtype.Name, manuf);
        var srcPath = _srcPath;
        var now = DateTime.Now;
        // Перезаливка под тем же именем больше НЕ затирает прежний файл: он уезжает в подпапку
        // «Прежние редакции» под именем «имя (до ГГГГ-ММ-ДД).ext», а новый ложится под исходным
        // именем — «Открыть» всегда ведёт на свежий, за старым идут через «Открыть папку»
        // (см. ParamFileUploadService).
        string? archivedPrevious = null;
        try
        {
            UploadBtn.IsEnabled = false;
            using (_host.BeginBusy($"Загрузка параметров: {Path.GetFileName(srcPath)}"))
                await Task.Run(() =>
                {
                    Directory.CreateDirectory(dstFolder);
                    archivedPrevious = ParamFileUploadService.ArchivePreviousOnDisk(dstFolder, Path.GetFileName(srcPath), now);
                    File.Copy(srcPath, Path.Combine(dstFolder, Path.GetFileName(srcPath)), overwrite: true);
                });
        }
        catch (Exception ex)
        {
            AppMessageBox.Show(ex.Message, "Ошибка файла", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        finally
        {
            UploadBtn.IsEnabled = true;
        }

        var record = new ParamFile
        {
            SubtypeId = subtype.Id,
            Manufacturer = manuf,
            Filename = Path.GetFileName(srcPath),
            DiskPath = dstFolder,
            Description = DescInput.Text.Trim(),
        };
        // Заводит новую запись либо ОБНОВЛЯЕТ существующую (свежая дата + дописанная строка-лог в
        // описании) — раньше перезаливка всегда делала новый INSERT, и таблица обрастала дублями.
        var outcome = ParamFileUploadService.SaveRecord(_services.Db, record, archivedPrevious, now);

        var extraIds = SubtypesSelect.ExtraSubtypes.Select(s => s.Id ?? 0).ToHashSet();
        var link = ParamFileLinkService.LinkToExtraSubtypes(_services.Db, _services.Hierarchy, root,
            subtype.Id!.Value, record, _subtypeTargets.Where(t => extraIds.Contains(t.Id)),
            new Services.ShortcutCreator());

        _host.ShowStatus($"Параметры загружены: {Path.GetFileName(srcPath)}", category: NotificationCategory.FirmwarePublished);
        var notes = new List<string>();
        if (outcome.Updated)
            notes.Add(archivedPrevious is null
                ? "Запись обновлена — дата загрузки освежена, изменение записано в описание."
                : $"Файл перезалит. Прежняя редакция убрана в подпапку: «{archivedPrevious}».");
        if (link.CreatedIds.Count > 0)
            notes.Add($"Тот же файл добавлен ещё для {link.CreatedIds.Count} подтип(ов) — ярлыком, без копирования.");
        if (link.Warnings.Count > 0)
            notes.Add("Предупреждения:\n" + string.Join("\n", link.Warnings));
        if (notes.Count > 0)
            AppMessageBox.Show(string.Join("\n\n", notes), "Готово", MessageBoxButton.OK, MessageBoxImage.Information);

        DescInput.Text = "";
        _srcPath = null;
        // Основной подтип оставляем как есть — как правило дальше грузят следующий файл в тот же
        // шкаф/подтип; дополнительные почти всегда другие или их вовсе нет у следующего файла.
        SubtypesSelect.ClearExtras();
        DropZoneLabel.Text = "Перетащите файл сюда, или нажмите для выбора";

        // См. DeleteRow_Click: без этого загруженный файл параметров лежал в базе, но плашка
        // «готово к отправке» о нём не знала, и до коллег он доезжал только попутно — с ближайшей
        // отправкой, вызванной чем-нибудь другим.
        _host.PushCatalogChange($"Файл параметров загружен: {Path.GetFileName(srcPath)}", category: NotificationCategory.FirmwarePublished);

        ReloadTable();
    }

    private void Filter_Changed(object sender, RoutedEventArgs e) => ReloadTable();
    private void Refresh_Click(object sender, RoutedEventArgs e) => ReloadTable();

    private void ReloadTable()
    {
        if (FilterGroupCombo.SelectedItem is not EquipmentGroup filterGroup) return;
        var manufFilter = FilterManufCombo.SelectedIndex > 0 ? FilterManufCombo.SelectedItem as string : null;
        var searchText = SearchInput.Text.Trim();

        System.Collections.Generic.List<int>? subtypeIds = null;
        if (filterGroup.Id is not null)
            subtypeIds = _services.Db.GetSubtypesForGroup(filterGroup.Id.Value).Select(s => s.Id!.Value).ToList();

        var files = _services.Db.GetParamFiles(manufacturer: manufFilter);
        if (subtypeIds is not null)
            files = files.Where(f => f.SubtypeId is not null && subtypeIds.Contains(f.SubtypeId.Value)).ToList();
        if (!string.IsNullOrEmpty(searchText))
            files = files.Where(f =>
                f.Filename.Contains(searchText, StringComparison.OrdinalIgnoreCase) ||
                f.Description.Contains(searchText, StringComparison.OrdinalIgnoreCase) ||
                f.Tags.Contains(searchText, StringComparison.OrdinalIgnoreCase)).ToList();

        // Пути к параметрам приводим к корню ЭТОЙ машины. В базе disk_path абсолютный, с
        // буквой диска заливавшей машины, и общий конфиг разносит её по всем. Прошивки этим
        // уже занимаются (FirmwarePathLocalizer в поиске, истории, карточке), а параметры — нет:
        // отсюда «прошивки открываются, а параметры лезут в чужой Z».
        // Source остаётся исходной записью — в базу уезжает именно он, не наш локальный путь.
        var localRoot = _services.Cfg.RootPath();

        var rows = files.Select(f => new ParamFileRow
        {
            Id = f.Id ?? 0,
            SubtypeId = f.SubtypeId,
            Filename = f.Filename,
            GroupSubtypeDisplay = string.IsNullOrEmpty(f.SubtypeName) || f.SubtypeName == "—"
                ? f.GroupName
                : $"{f.GroupName} / {f.SubtypeName}",
            Manufacturer = f.Manufacturer,
            Tags = f.Tags,
            DateOnly = f.UploadDate.Length >= 10 ? f.UploadDate[..10] : f.UploadDate,
            Description = f.Description,
            DiskPath = FirmwarePathLocalizer.Localize(f.DiskPath, localRoot),
            Source = f,
        }).ToList();

        FilesGrid.ItemsSource = rows;
        CountLabel.Text = $"Записей: {rows.Count}";
    }

    /// <summary>Двойной клик по строке = «Открыть файл». Через DataGridClickGuard, иначе двойной
    /// клик по заголовку колонки (сортировка) открывал бы файл, выделенный когда-то раньше.</summary>
    private void FilesGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!DataGridClickGuard.IsOverDataRow(e)) return;
        OpenSelectedFile();
    }

    private void OpenFile_Click(object sender, RoutedEventArgs e) => OpenSelectedFile();

    /// <summary>Файла может не быть на месте (запись есть, а на диске уже нет — типовая ситуация
    /// после ручной чистки папки): тогда открываем хотя бы папку, как это делает то же действие в
    /// окне параметров карточки, и только если и её нет — сообщаем.</summary>
    private void OpenSelectedFile()
    {
        if (FilesGrid.SelectedItem is not ParamFileRow row)
        {
            AppMessageBox.Show("Выберите строку.", "Параметры", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var full = Path.Combine(row.DiskPath, row.Filename);
        if (File.Exists(full)) Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
        else if (Directory.Exists(row.DiskPath)) Process.Start(new ProcessStartInfo(row.DiskPath) { UseShellExecute = true });
        else AppMessageBox.Show($"Файл не найден:\n{full}", "Параметры", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (FilesGrid.SelectedItem is not ParamFileRow row)
        {
            AppMessageBox.Show("Выберите строку.", "Параметры", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!Directory.Exists(row.DiskPath))
        {
            AppMessageBox.Show($"Папка не найдена:\n{row.DiskPath}", "Параметры", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Process.Start(new ProcessStartInfo(row.DiskPath) { UseShellExecute = true });
    }

    /// <summary>Таблица параметров выбранного файла — задание на настройку ПЧ/УПП с ревизиями.
    ///
    /// Ключ у неё — сам ФАЙЛ (папка + имя), а не строка param_files: у одного файла в таблице по
    /// записи на каждый привязанный подтип шкафа, и открывшись «по строке», документ размножился бы
    /// по числу подтипов, а копии разошлись бы при первой же правке (см. Domain/ParamTable.cs).
    /// Поэтому окну передаются путь и имя, а не row.Id.</summary>
    /// <summary>Собрать файл с выбранной таблицей и положить в указанную папку.
    ///
    /// Файл здесь — средство переноса, а не хранения: его отдают коллеге, кладут на флешку,
    /// вкладывают в письмо. Поэтому ничего не записывается в базу, путь не запоминается, и
    /// выгрузка не делает таблицу «файловой» обратно.
    ///
    /// CSV — с разделителем «точка с запятой», TXT — с табами, оба UTF-8 с BOM (см.
    /// Core/Services/ParamTableExport).</summary>
    private void ExportTable_Click(object sender, RoutedEventArgs e) => ExportTable(ParamTableExportFormat.Csv);

    private void ExportTableText_Click(object sender, RoutedEventArgs e) => ExportTable(ParamTableExportFormat.Txt);

    private void ExportTable(ParamTableExportFormat format)
    {
        if (TablesGrid.SelectedItem is not ParamTableRow row || row.Source.Id is null)
        {
            _host.ShowStatus("Выберите таблицу, которую нужно выгрузить");
            return;
        }

        var revisions = _services.Db.GetParamTableRevisions(row.Source.Id.Value);
        var current = revisions.FirstOrDefault();
        if (current?.Id is null)
        {
            _host.ShowStatus("У этой таблицы ещё нет ни одной сохранённой ревизии");
            return;
        }

        var picker = new Microsoft.Win32.OpenFolderDialog
        {
            Title = $"Куда положить файл с таблицей ({format.ToString().ToUpperInvariant()})",
            Multiselect = false,
        };
        if (picker.ShowDialog() != true) return;

        try
        {
            var rows = _services.Db.GetParamTableRows(current.Id.Value);
            var path = ParamTableExport.Write(picker.FolderName, row.Source, rows, format);
            _host.ShowStatus($"Таблица выгружена: {path}");
        }
        catch (Exception ex)
        {
            // Чужая папка, флешка вынута, нет прав — всё это житейское, и падать тут не на чем.
            AppMessageBox.Show($"Не удалось выгрузить таблицу.{Environment.NewLine}{ex.Message}",
                "Выгрузка таблицы", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ParamTable_Click(object sender, RoutedEventArgs e)
    {
        if (FilesGrid.SelectedItem is not ParamFileRow row)
        {
            AppMessageBox.Show("Выберите строку.", "Параметры", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var window = new ParamTableWindow(_services, _host, row.DiskPath, row.Filename, row.Filename)
        {
            Owner = Window.GetWindow(this),
        };
        window.ShowDialog();
    }

    /// <summary>Разовый перенос всех накопленных текстовых заданий в документы-таблицы. Само окно
    /// ничего не пишет, пока человек не посмотрит на разбор и не нажмёт кнопку, а после записи даёт
    /// её отменить — см. ParamTableBulkImportDialog.</summary>
    private void BulkImport_Click(object sender, RoutedEventArgs e)
    {
        if (!ParamTableEditing.CanEdit(_services.Cfg.CurrentRole()))
        {
            AppMessageBox.Show("Заводить таблицы параметров может программист или администратор.",
                "Перенос", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new ParamTableBulkImportDialog(_services) { Owner = Window.GetWindow(this) };
        dialog.ShowDialog();
        // Окно пишет СРАЗУ, а закрывают его и крестиком — смотрим на Changed, а не на DialogResult.
        if (!dialog.Changed) return;

        _host.PushCatalogChange("Задания на настройку ПЧ/УПП перенесены в таблицы параметров", category: NotificationCategory.FirmwareCatalogChanged);
        ReloadTable();
    }

    private void EditTags_Click(object sender, RoutedEventArgs e)
    {
        if (FilesGrid.SelectedItem is not ParamFileRow row)
        {
            AppMessageBox.Show("Выберите строку.", "Параметры", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new EditParamTagsDialog(_services.Db, row.Tags, row.Filename) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;

        _services.Db.UpdateParamFileTags(row.Id, dlg.ResultTags);

        // Перечислением, а не просто «теги обновлены»: по одному имени файла невозможно понять,
        // что именно уедет коллегам (тикет — «какие теги и куда добавились»).
        var change = Services.TagChangeText.Describe(
            Core.Services.TagString.Parse(row.Tags),
            Core.Services.TagString.Parse(dlg.ResultTags));
        var what = change.Length == 0
            ? $"«{row.Filename}»: теги без изменений"
            : $"«{row.Filename}»: {change}";

        _host.ShowStatus(what, category: NotificationCategory.FirmwareCatalogChanged);
        // См. DeleteRow_Click: правки параметров тоже обязаны поднимать плашку «готово к отправке».
        _host.PushCatalogChange($"Файл параметров {what}", $"param:{row.Id}", NotificationCategory.FirmwareCatalogChanged);
        ReloadTable();
    }

    /// <summary>Правка набора подтипов у уже загруженного файла — те же операции, что при загрузке
    /// (запись + ярлык на общий файл), только применяются к существующей записи.</summary>
    private void EditSubtypes_Click(object sender, RoutedEventArgs e)
    {
        if (FilesGrid.SelectedItem is not ParamFileRow row)
        {
            AppMessageBox.Show("Выберите строку.", "Параметры", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (row.SubtypeId is null || string.IsNullOrWhiteSpace(row.DiskPath))
        {
            AppMessageBox.Show("У этой записи нет подтипа или папки на диске — привязывать нечего.",
                "Подтипы", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new EditParamSubtypesDialog(_services, row.Source, row.Filename) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;

        var result = dlg.Result;
        if (result is not null)
        {
            var parts = new List<string>();
            if (result.Added.Count > 0) parts.Add("добавлено: " + string.Join(", ", result.Added));
            if (result.Removed.Count > 0) parts.Add("убрано: " + string.Join(", ", result.Removed));
            if (parts.Count > 0)
                _host.ShowStatus($"Подтипы файла {row.Filename} — {string.Join("; ", parts)}",
                    category: NotificationCategory.FirmwareCatalogChanged);
            if (result.Warnings.Count > 0)
                AppMessageBox.Show(string.Join("\n", result.Warnings), "Предупреждения",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            // См. DeleteRow_Click: набор подтипов у файла — это записи параметров, они уезжают
            // синхронизацией и обязаны поднимать плашку «готово к отправке».
            if (result.Added.Count > 0 || result.Removed.Count > 0)
                _host.PushCatalogChange($"Подтипы файла параметров «{row.Filename}» изменены", $"param:{row.Id}", NotificationCategory.FirmwareCatalogChanged);
        }
        ReloadTable();
    }

    private void DeleteRow_Click(object sender, RoutedEventArgs e)
    {
        if (FilesGrid.SelectedItem is not ParamFileRow row)
        {
            AppMessageBox.Show("Выберите строку.", "Параметры", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var result = AppMessageBox.Show(
            $"Удалить запись о файле «{row.Filename}»?\nФайл на диске НЕ удаляется.",
            "Удалить запись", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (result != MessageBoxResult.Yes) return;

        _services.Db.DeleteParamFile(row.Id);
        // Удаление записи параметров — такое же изменение справочника, как удаление типа шкафа, и
        // обязано попасть в накопитель «готово к отправке». Пока этого вызова здесь не было,
        // происходило вот что: запись архивировалась (надгробие для коллег в базе уже лежало), но
        // плашка не поднималась, автоотправка (config_push_interval_min = 0 по умолчанию) не
        // срабатывала, и на диск ничего не уезжало — «у себя почистил, у коллеги всё осталось, как
        // будто синхрон не идёт». Само надгробие работало исправно, не хватало ровно толчка.
        _host.PushCatalogChange($"Запись параметров удалена: {row.Filename}", $"param:{row.Id}", NotificationCategory.FirmwareCatalogChanged);
        ReloadTable();
    }
}
