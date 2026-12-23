using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

/// <summary>Рабочий список инструкций по обычным и нестандартным версиям прошивок.</summary>
public sealed class InstructionQueueView : UserControl
{
    private readonly AppServices _services;
    private readonly IAppHost _host;
    private readonly DataGrid _grid = new() { AutoGenerateColumns = false, IsReadOnly = true,
        SelectionMode = DataGridSelectionMode.Single, CanUserAddRows = false, Margin = new Thickness(0, 10, 0, 10) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly CheckBox _pendingOnly = new() { Content = "Только очередь", IsChecked = true, Margin = new Thickness(0, 8, 0, 0) };
    private readonly ComboBox _kindFilter = new() { Name = "InstructionKindFilter", MinWidth = 160,
        ItemsSource = new[] { "Все прошивки", "Обычные", "ОПЦ" }, SelectedIndex = 0,
        Margin = new Thickness(0, 0, 10, 0), ToolTip = "Выберите обычные прошивки, ОПЦ или все версии." };
    private List<Row> _rows = new();
    private bool _busy;
    private bool _exporting;
    private readonly Button _exportMissing = new() { Name = "ExportMissingInstructionsButton",
        Content = "Без инструкции в CSV…", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6),
        ToolTip = "Выгрузить все обычные версии и ОПЦ без инструкции, включая архивные и откатанные. Фильтры страницы и ручной пропуск не учитываются; шкафы «инструкции не будет» исключены." };

    private sealed record Row(FwVersionRecord Version, string State)
    {
        public string Equipment => $"{Version.GroupName} / {Version.SubtypeName} / {Version.CtrlName}";
        public string Number => Version.DisplayVersion;
        public string Kind => Version.IsOpc ? "ОПЦ" : "Обычная";
        public string Execution => Version.Execution;
    }

    public InstructionQueueView(AppServices services, IAppHost host)
    {
        SetResourceReference(BackgroundProperty, "BgBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        _services = services;
        _host = host;
        var root = new DockPanel { Margin = new Thickness(20) };
        var top = new StackPanel();
        top.Children.Add(new TextBlock { Text = "Инструкции", FontSize = 23, FontWeight = FontWeights.SemiBold });
        top.Children.Add(new TextBlock { Text = "Выберите обычную прошивку или ОПЦ и нажмите «Создать инструкцию». Без выбора откроется черновик без привязки. Снимите «Только очередь», чтобы увидеть готовые и пропущенные инструкции.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        var createRow = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        createRow.Children.Add(_kindFilter);
        var create = new Button { Name = "CreateInstructionButton", Content = "Создать инструкцию", Padding = new Thickness(12, 6, 12, 6),
            ToolTip = "Создать черновик из блоков для выбранной обычной прошивки или ОПЦ." };
        createRow.Children.Add(create);
        top.Children.Add(createRow);
        _pendingOnly.SetResourceReference(StyleProperty, "InstructionCheckBox");
        top.Children.Add(_pendingOnly);
        top.Children.Add(_status);
        DockPanel.SetDock(top, Dock.Top); root.Children.Add(top);
        var actions = new WrapPanel();
        var refresh = new Button { Content = "Обновить", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 6, 12, 6) };
        var edit = new Button { Content = "Открыть редактирование", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 6, 12, 6) };
        var history = new Button { Content = "История ссылок", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 6, 12, 6) };
        var skip = new Button { Content = "Пропустить / вернуть", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        // Работа с САМИМ документом переехала сюда из карточки прошивки: там она стояла вперемешку
        // с тем, чем пользуются каждый день (загрузить, открыть HMI), а нужна автору инструкции —
        // то есть ровно тому, кто и так на этой странице. В карточке осталось одно «Открыть
        // инструкцию»; печать наклейки с QR там же, отдельной кнопкой — это другое действие.
        var openDoc = new Button { Content = "Открыть документ", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 6, 12, 6),
            ToolTip = "Открыть инструкцию выбранной версии" };
        var openFolder = new Button { Content = "Папка инструкции", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 6, 12, 6),
            ToolTip = "Папка, где лежат исходный документ (docx) и PDF для печати" };
        var editDoc = new Button { Content = "Править docx", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 6, 12, 6),
            ToolTip = "Открыть исходный документ Word. После сохранения PDF для печати соберётся заново" };
        var print = new Button { Content = "Печать инструкции", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 6, 12, 6),
            ToolTip = "Двусторонняя печать PDF (пересоберётся из docx, если тот правили)" };
        actions.Children.Add(refresh); actions.Children.Add(edit); actions.Children.Add(history); actions.Children.Add(skip);
        actions.Children.Add(openDoc); actions.Children.Add(openFolder); actions.Children.Add(editDoc); actions.Children.Add(print);
        foreach (var action in new[] { refresh, edit, history, skip, openDoc, openFolder, editDoc, print, _exportMissing })
            action.SetResourceReference(StyleProperty, "SecondaryButton");
        System.Windows.Automation.AutomationProperties.SetAutomationId(_exportMissing, _exportMissing.Name);
        actions.Children.Add(_exportMissing);
        DockPanel.SetDock(actions, Dock.Bottom); root.Children.Add(actions);
        AddColumn("Оборудование", nameof(Row.Equipment), 3);
        AddColumn("Версия", nameof(Row.Number), null);
        AddColumn("Вид", nameof(Row.Kind), 1);
        AddColumn("Исполнение", nameof(Row.Execution), 1.2);
        AddColumn("Инструкция", nameof(Row.State), 1.5);
        root.Children.Add(_grid); Content = root;
        refresh.Click += async (_, _) => await RefreshAsync();
        _exportMissing.Click += async (_, _) => await ExportMissingAsync();
        edit.Click += (_, _) => EditSelected();
        create.Click += async (_, _) => {
            if (_grid.SelectedItem is not Row row || row.Version.Id is null)
            {
                var version = (_grid.SelectedItem as Row)?.Version;
                var draft = CreateLocalDraft(version);
                draft.Owner = Window.GetWindow(this);
                draft.ShowDialog();
                return;
            }
            Func<InstructionDraft, string>? attach = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX") == "1" && row.Version.Id is { } id
                ? d => InstructionSandboxAttach.Attach(_services.Db, id, d, row.Version.DiskPath) : null;
            Func<string, string, Task<S3Client.Result>>? publish = attach is null ? null :
                async (docx, pdf) => {
                    if (string.IsNullOrWhiteSpace(row.Version.SyncId))
                        return S3Client.Result.Fail("У версии нет переносимого идентификатора: история ссылки не может быть сохранена.");
                    var result = await InstructionSandboxPublish.PublishPdfAsync(_services.InstructionS3(), docx, pdf);
                    if (!result.Ok || string.IsNullOrWhiteSpace(result.Url)) return result;
                    try { _services.Db.RecordInstructionSnapshot(row.Version.SyncId, result.Url, docx, DateTimeOffset.UtcNow); }
                    catch (Exception ex) { return S3Client.Result.Fail("PDF опубликован по адресу " + result.Url + ", но ссылка не записана в историю: " + ex.Message); }
                    return result;
                };
            new InstructionDraftWindow(row.Equipment, row.Version.VersionRaw, attach, publish, record: row.Version) { Owner = Window.GetWindow(this) }.ShowDialog();
            await RefreshAsync();
        };
        skip.Click += async (_, _) => await ToggleSkipAsync();
        history.Click += (_, _) => ShowHistory();
        openDoc.Click += (_, _) => { if (SelectedDoc() is { } d) OpenPath(d.PathForViewing(_services.Cfg.InteractiveInstructions())); };
        openFolder.Click += (_, _) => { if (SelectedDoc() is { } d) OpenPath(d.Folder); };
        editDoc.Click += (_, _) => {
            if (SelectedDoc() is not { } d) return;
            if (d.Docx is null) { _status.Text = "Исходного документа (docx) у этой инструкции нет — править нечего."; return; }
            OpenPath(d.Docx);
        };
        print.Click += async (_, _) => await PrintSelectedAsync();
        _pendingOnly.Checked += (_, _) => Filter();
        _pendingOnly.Unchecked += (_, _) => Filter();
        _kindFilter.SelectionChanged += (_, _) => Filter();
        Loaded += async (_, _) => await RefreshAsync();
    }

    private void AddColumn(string label, string property, double? width) =>
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = label, Binding = new Binding(property),
            MinWidth = 140,
            Width = width.HasValue ? new DataGridLength(width.Value, DataGridLengthUnitType.Star) : DataGridLength.Auto
        });

    private void Filter()
    {
        IEnumerable<Row> visible = _rows;
        if (_pendingOnly.IsChecked == true)
            visible = visible.Where(r => r.State == "Нужно написать" || r.State == "Диск недоступен" || r.State == InstructionUnverifiedSource.State);
        if (_kindFilter.SelectedIndex == 1) visible = visible.Where(r => !r.Version.IsOpc);
        if (_kindFilter.SelectedIndex == 2) visible = visible.Where(r => r.Version.IsOpc);
        _grid.ItemsSource = visible.ToList();
    }

    private async Task RefreshAsync()
    {
        if (_busy || _exporting) return;
        _busy = true;
        _exportMissing.IsEnabled = false;
        try
        {
            var versions = _services.Db.GetAllFwVersionsWithNames(includeArchived: true);
            var root = _services.Cfg.RootPath();
            var skipped = versions.ToDictionary(v => v, v => InstructionQueue.SkipKey(v) is { } key && _services.Cfg.Get(key) == "true");
            _status.Text = "Проверяем документы на диске…";
            _rows = await Task.Run(() => {
                var diskAvailable = !string.IsNullOrWhiteSpace(root) && Directory.Exists(root);
                return versions.Select(v => {
                    if (!diskAvailable) return new Row(v, InstructionQueue.State(false, false, skipped[v]));
                    var path = FirmwarePathLocalizer.Localize(v.DiskPath, root);
                    if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                        return new Row(v, InstructionQueue.State(false, false, skipped[v]));
                    var stored = FirmwarePathLocalizer.Localize(v.InstructionsPath, root);
                    var folder = VersionDocFolders.ReadFolderFor(path, v.GroupName, v.SubtypeName, v.CtrlName, "Инструкция");
                    var doc = InstructionDocResolver.Resolve(stored, folder, versionRaw: v.VersionRaw);
                    return new Row(v, InstructionQueue.State(true, doc.HasAny, skipped[v]));
                }).ToList();
            });
            if (Services.FirmwareSandboxGuard.Active)
            {
                var path = Path.Combine(ConfigService.AppData, "sandbox-unverified.json");
                if (File.Exists(path))
                    AddUnverifiedRows(await File.ReadAllTextAsync(path));
            }
            Filter();
            _status.Text = $"Всего: {_rows.Count}; в очереди: {_rows.Count(r => r.State == "Нужно написать")}; пропущено: {_rows.Count(r => r.State == "Пропущено")}." +
                (_rows.Any(r => r.State == InstructionUnverifiedSource.State) ? $" Неподтверждённых: {_rows.Count(r => r.State == InstructionUnverifiedSource.State)} — только локальный черновик." : "") +
                (_rows.Any(r => r.State == "Диск недоступен") ? " Диск недоступен: наличие инструкций не определено." : "");
        }
        catch (Exception ex) { _status.Text = "Не удалось проверить инструкции: " + ex.Message; }
        finally { _busy = false; _exportMissing.IsEnabled = true; }
    }

    private async Task ExportMissingAsync()
    {
        if (_busy || _exporting) return;
        // CSV таблиц параметров тоже сохраняется через OpenFolderDialog, не через выбор формата.
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Куда выгрузить прошивки без инструкции (локальная папка)" };
        if (picker.ShowDialog() != true) return;
        _exporting = true;
        _exportMissing.IsEnabled = false;
        try
        {
            // Снимок БД читаем в том же потоке, что и RefreshAsync. Весь обход диска и запись — в фоне.
            var versions = _services.Db.GetAllFwVersionsWithNames(includeArchived: true);
            var excluded = versions.Select(v => v.SubtypeId).Distinct()
                .Where(_services.Db.SubtypeHasNoInstruction).ToHashSet();
            var root = _services.Cfg.RootPath();
            var outputFolder = picker.FolderName;
            _status.Text = "Проверяем все версии и собираем таблицу без инструкций…";
            var result = await Task.Run(() => {
                var entries = MissingInstructionExport.Collect(versions, excluded, root);
                var now = DateTime.Now;
                var path = MissingInstructionExport.Write(outputFolder, entries, root, now);
                // ВТОРЫМ ФАЙЛОМ — сводка объединёнными диапазонами (просьба Ильи 21.12.2026:
                // «выгрузку таблицей… чтобы отправить руководителю… нужно объединить»). Оба файла
                // сразу и за один обход диска: обход долгий, а выбирать вид таблицы ДО него —
                // значит гонять его дважды и заставлять человека угадывать, что ему понадобится.
                var summary = InstructionRangeSummary.Write(outputFolder, entries, root, now);
                return (Path: path, Summary: summary,
                    Count: entries.Count, Documents: InstructionRangeSummary.Group(entries).Count);
            });
            _status.Text = $"Таблица сохранена: {result.Path}. Прошивок без инструкции: {result.Count}. " +
                $"Сводка по диапазонам (для руководителя): {result.Summary}. Инструкций написать: {result.Documents}.";
            _host.ShowStatus(_status.Text);
        }
        catch (Exception ex)
        {
            _status.Text = "Не удалось выгрузить прошивки без инструкции: " + ex.Message;
            AppMessageBox.Show(_status.Text, "Прошивки без инструкции", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _exporting = false; _exportMissing.IsEnabled = true; }
    }

    internal void AddUnverifiedRows(string json)
    {
        _rows.AddRange(InstructionUnverifiedSource.Parse(json)
            .Select(v => new Row(v, InstructionUnverifiedSource.State)));
        Filter();
    }

    private async Task ToggleSkipAsync()
    {
        if (_grid.SelectedItem is not Row row) return;
        if (row.Version.Id is null) { _status.Text = "Статус версии не подтверждён: пропуск пока нельзя сохранить."; return; }
        var key = InstructionQueue.SkipKey(row.Version);
        if (key is null) { _status.Text = "У версии нет переносимого идентификатора; пропуск не сохранён."; return; }
        var next = _services.Cfg.Get(key) != "true";
        _services.Cfg.Set(key, next ? "true" : "false");
        _services.Cfg.MarkEditedHere(new[] { key });
        await RefreshAsync();
    }

    private void EditSelected()
    {
        if (_grid.SelectedItem is not Row row) { _status.Text = "Выберите версию в списке."; return; }
        if (row.Version.Id is not { } id) { _status.Text = "Статус версии не подтверждён: доступен только локальный черновик."; return; }
        var dialog = new EditFirmwareDialog(_services, row.Version, $"{row.Equipment} {row.Number}", _host)
            { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        EditFirmwareDialog.ApplyResult(dialog, _services, _host, id);
        _ = RefreshAsync();
    }

    /// <summary>Файлы инструкции выбранной строки. Путь версии приводится к корню ЭТОЙ машины — тем
    /// же способом, что и при построении списка (см. RefreshAsync).</summary>
    private InstructionDoc? SelectedDoc()
    {
        if (_grid.SelectedItem is not Row row) { _status.Text = "Выберите версию в списке."; return null; }
        var root = _services.Cfg.RootPath();
        var path = FirmwarePathLocalizer.Localize(row.Version.DiskPath, root);
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            _status.Text = "Папка версии недоступна — возможно, отвалился сетевой диск.";
            return null;
        }
        var stored = FirmwarePathLocalizer.Localize(row.Version.InstructionsPath, root);
        var folder = VersionDocFolders.ReadFolderFor(path, row.Version.GroupName, row.Version.SubtypeName,
            row.Version.CtrlName, "Инструкция");
        var doc = InstructionDocResolver.Resolve(stored, folder, versionRaw: row.Version.VersionRaw);
        if (!doc.HasAny) { _status.Text = "У этой версии инструкции на диске нет."; return null; }
        return doc;
    }

    private void OpenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) { _status.Text = "Открывать нечего."; return; }
        if (Directory.Exists(path)) PrintableDocActions.Reveal(Path.Combine(path, "."));
        else ShellOpen.File(path, "Инструкция");
    }

    private async Task PrintSelectedAsync()
    {
        if (SelectedDoc() is not { } doc) return;
        var pdf = await PrintableDocActions.EnsurePdfAsync(doc, _host, "Инструкция", "инструкции",
            "AntarusInstr", "кнопкой «Править docx»");
        if (pdf is null) return;
        // Обычный лист с двусторонней печатью (переворот по длинному краю), не буклет-паспорт —
        // см. DuplexPrinting.
        var outcome = DuplexPrinting.PrintInstructionDuplex(pdf);
        _host.ShowStatus(outcome.DuplexApplied
            ? "Инструкция отправлена на печать (двусторонняя)"
            : "Инструкция отправлена на печать — двустороннюю печать выставить не удалось, проверьте настройки принтера");
    }

    private async void ShowHistory()
    {
        if (_grid.SelectedItem is not Row row) return;
        if (row.Version.Id is null) { _status.Text = "Статус версии не подтверждён: история ссылок недоступна."; return; }
        var syncError = await Services.InstructionHistorySync.SyncAsync(_services, _services.Cfg.SharedDataSource().RootPath);
        var history = _services.Db.GetInstructionSnapshots(row.Version.SyncId ?? "");
        var bindings = _services.Db.GetInstructionBindings(row.Version.SyncId ?? "");
        string Label(AntarusPoFinder.Core.Data.Database.InstructionSnapshot h) =>
            $"{h.PublishedAt}   {(h.Evidence == "qr_candidate" ? "QR сформирован, печать неизвестна" : "Публикация подтверждена")}   {h.Url}";
        var list = new ListBox { ItemsSource = history.Select(Label).ToList(), MinHeight = 170, Margin = new Thickness(0, 8, 0, 8) };
        var content = new DockPanel { Margin = new Thickness(16) };
        var note = new TextBlock { Text = "История синхронизируется через общий диск. Ранее сформированный QR не доказывает печать, а старые ссылки, которых нет в базе, здесь отсутствуют." +
            (syncError is null ? "" : "\n" + syncError), TextWrapping = TextWrapping.Wrap };
        DockPanel.SetDock(note, Dock.Top); content.Children.Add(note);
        var buttons = new WrapPanel();
        var linked = new TextBlock { Text = "Шкафы: неизвестно", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(linked, Dock.Bottom); content.Children.Add(linked);
        var copy = new Button { Content = "Копировать ссылку", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 0) };
        var bind = new Button { Content = "Указать шкаф", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 0) };
        var correct = new Button { Content = "Исправить по этой ссылке", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 0),
            Visibility = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX") == "1" ? Visibility.Visible : Visibility.Collapsed };
        var close = new Button { Content = "Закрыть", Padding = new Thickness(10, 5, 10, 5) };
        buttons.Children.Add(copy); buttons.Children.Add(bind); buttons.Children.Add(correct); buttons.Children.Add(close); DockPanel.SetDock(buttons, Dock.Bottom); content.Children.Add(buttons);
        content.Children.Add(list);
        var window = new Window { Title = "История ссылок инструкции", Width = 760, Height = 420, MinWidth = 480, MinHeight = 260,
            Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = content };
        copy.Click += (_, _) => { if (list.SelectedIndex >= 0 && list.SelectedIndex < history.Count) Clipboard.SetText(history[list.SelectedIndex].Url); };
        void ShowBindings()
        {
            if (list.SelectedIndex < 0 || list.SelectedIndex >= history.Count) { linked.Text = "Шкафы: выберите ссылку."; return; }
            var url = history[list.SelectedIndex].Url;
            var names = bindings.Where(b => b.Url == url).Select(b => b.CabinetId).Distinct().ToList();
            linked.Text = names.Count == 0 ? "Шкафы: неизвестно." : "Указаны вручную: " + string.Join(", ", names) + ". Печать не подтверждена автоматически.";
        }
        list.SelectionChanged += (_, _) => ShowBindings();
        bind.Click += async (_, _) => {
            if (list.SelectedIndex < 0 || list.SelectedIndex >= history.Count) return;
            var selected = history[list.SelectedIndex];
            var input = new TextBox { Margin = new Thickness(0, 8, 0, 8), MaxLength = 256 };
            var accept = new Button { Content = "Сохранить", Padding = new Thickness(12, 6, 12, 6), IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right };
            var body = new StackPanel { Margin = new Thickness(16) };
            body.Children.Add(new TextBlock { Text = "Идентификатор или адрес шкафа (вводится вручную):", TextWrapping = TextWrapping.Wrap });
            body.Children.Add(input); body.Children.Add(accept);
            var dialog = new Window { Title = "Связь инструкции со шкафом", Owner = window, Width = 480, Height = 190,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = body };
            accept.Click += (_, _) => { if (!string.IsNullOrWhiteSpace(input.Text)) dialog.DialogResult = true; };
            if (dialog.ShowDialog() != true) return;
            try
            {
                _services.Db.RecordInstructionBinding(selected.VersionSyncId, selected.Url, input.Text, DateTimeOffset.UtcNow);
                bindings = _services.Db.GetInstructionBindings(row.Version.SyncId ?? ""); ShowBindings();
                var error = await Services.InstructionHistorySync.SyncAsync(_services, _services.Cfg.SharedDataSource().RootPath);
                if (error is not null) MessageBox.Show(window, error);
            }
            catch (Exception ex) { MessageBox.Show(window, "Связь не сохранена: " + ex.Message); }
        };
        correct.Click += async (_, _) => {
            if (list.SelectedIndex < 0 || list.SelectedIndex >= history.Count) return;
            var snapshot = history[list.SelectedIndex];
            var settings = _services.InstructionS3();
            var key = InstructionSnapshotCorrection.KeyForPublicUrl(settings, snapshot.Url);
            if (key is null) { MessageBox.Show(window, "Ссылка не относится к текущему тестовому хранилищу."); return; }
            var choose = new Microsoft.Win32.OpenFileDialog { Filter = "PDF (*.pdf)|*.pdf", Title = "Выберите исправленную инструкцию" };
            if (choose.ShowDialog(window) != true) return;
            if (MessageBox.Show(window, "Исправить PDF по ранее напечатанному адресу? Прежняя версия сначала будет сохранена отдельным снимком.",
                    "Исправление инструкции", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            correct.IsEnabled = false;
            try
            {
                if (settings.HardSizeLimit && new FileInfo(choose.FileName).Length > settings.MaxFileBytes)
                    throw new InvalidOperationException("PDF превышает допустимый размер хранилища.");
                var bytes = await File.ReadAllBytesAsync(choose.FileName);
                var result = await InstructionSnapshotCorrection.CorrectAsync(new InstructionSnapshotCorrection.SandboxS3Store(settings), key, bytes);
                if (result.BackupVerified && result.BackupKey is not null)
                {
                    var backupUrl = S3Client.PublicUrl(settings, result.BackupKey);
                    try { _services.Db.RecordInstructionSnapshot(snapshot.VersionSyncId, backupUrl, snapshot.SourcePath, DateTimeOffset.UtcNow); }
                    catch (Exception ex) { MessageBox.Show(window, $"Снимок сохранён по адресу {backupUrl}, но не записан в историю: {ex.Message}. Результат исправления: {(result.Ok ? "успешно" : result.Error)}"); return; }
                    history = _services.Db.GetInstructionSnapshots(row.Version.SyncId ?? "");
                    list.ItemsSource = history.Select(Label).ToList();
                }
                MessageBox.Show(window, result.Ok ? (result.BackupVerified ? "Инструкция по старой ссылке исправлена. Прежняя версия сохранена в истории." : "По ссылке уже находится такой же PDF; изменений не требуется.") : result.Error ?? "Не удалось исправить инструкцию.");
            }
            catch (Exception ex) { MessageBox.Show(window, "Не удалось исправить инструкцию: " + ex.Message); }
            finally { correct.IsEnabled = true; }
        };
        close.Click += (_, _) => window.Close();
        window.ShowDialog();
    }

    internal static InstructionDraftWindow CreateLocalDraft(FwVersionRecord? version)
    {
        var equipment = version is null ? "Без привязки к прошивке" : $"{version.GroupName} / {version.SubtypeName} / {version.CtrlName}";
        var number = version is null ? "Версия не выбрана" : $"{version.VersionRaw} — статус не подтверждён";
        return new InstructionDraftWindow(equipment, number, localOnly: true, record: version);
    }
}
