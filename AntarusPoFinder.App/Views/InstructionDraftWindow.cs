using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Core.Domain;
using Microsoft.Win32;

namespace AntarusPoFinder.App.Views;

/// <summary>Черновик блоков: отдельный файл, без изменения или публикации инструкции.</summary>
public sealed class InstructionDraftWindow : Window
{
    private InstructionDraft _draft;
    private readonly ListBox _blocks = new() { MinWidth = 210, DisplayMemberPath = "Title" };
    private readonly TextBox _title = new() { Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBox _text = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private InstructionDraft.Block? _selected;
    private bool _changing;
    private bool _dirty;
    private readonly Func<InstructionDraft, string>? _attach;
    private readonly Func<string, string, Task<S3Client.Result>>? _publish;
    private readonly bool _localOnly;
    private string? _attachedPath;

    public InstructionDraftWindow(string equipment, string version, Func<InstructionDraft, string>? attach = null,
        Func<string, string, Task<S3Client.Result>>? publish = null, bool localOnly = false,
        AntarusPoFinder.Core.Domain.FwVersionRecord? record = null)
    {
        if (localOnly && (attach is not null || publish is not null))
            throw new ArgumentException("Локальный черновик нельзя привязать или опубликовать.");
        // WPF ищет неявный стиль по точному типу окна.
        SetResourceReference(StyleProperty, typeof(Window));
        _localOnly = localOnly;
        _attach = attach;
        _publish = publish;
        _draft = InstructionDraft.Create(equipment, version, record);
        Title = localOnly && record is null
            ? "Черновик инструкции без привязки к прошивке"
            : "Черновик инструкции — " + (record?.IsOpc == true
                ? FirmwareNaming.CopyableVersionName(version, true, record.RequestNum, record.CabinetSn)
                : version);
        Width = 900; Height = 650; MinWidth = 600; MinHeight = 430;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new Thickness(14) };
        root.SetResourceReference(Panel.BackgroundProperty, "BgBrush");
        var note = new TextBlock { Text = localOnly
            ? "Локальный черновик без подтверждённой привязки: сохранение и экспорт только в папку черновиков этого профиля. Публикация и изменение файлов прошивки недоступны."
            : "Черновик: блоки и сигналы сохраняются в JSON и выгружаются в DOCX или Markdown. Автоматический PDF и фирменный шаблон пока не подключены; готовый PDF можно опубликовать в тесте.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(note, Dock.Top); root.Children.Add(note);
        var tools = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        AddButton(tools, "Добавить блок", () => { Commit(); _draft.Blocks.Add(new InstructionDraft.Block { Title = "Новый блок" }); _dirty = true; Rebind(_draft.Blocks.Count - 1); });
        AddButton(tools, "Добавить опцию", () => { Commit(); _draft.Blocks.Add(new InstructionDraft.Block { Title = "Опция" }); _dirty = true; Rebind(_draft.Blocks.Count - 1); });
        AddButton(tools, "Конструктор ПЛК и модулей", ConfigureHardware);
        AddButton(tools, "Сигналы ПЛК / FMR", EditSignals);
        AddButton(tools, "Выше", () => Move(-1));
        AddButton(tools, "Ниже", () => Move(1));
        AddButton(tools, "Удалить блок", Delete);
        AddButton(tools, "Открыть", Open);
        AddButton(tools, "Сохранить", Save);
        AddButton(tools, "Экспорт Markdown", Export);
        AddButton(tools, "Экспорт DOCX", ExportDocx);
        if (_attach is not null) AddButton(tools, "Прикрепить в тесте", AttachInSandbox);
        if (_publish is not null) AddButton(tools, "Опубликовать PDF в тесте", () => _ = PublishPdfAsync());
        DockPanel.SetDock(tools, Dock.Top); root.Children.Add(tools);
        _blocks.Margin = new Thickness(0, 0, 12, 0); DockPanel.SetDock(_blocks, Dock.Left); root.Children.Add(_blocks);
        var editor = new DockPanel(); DockPanel.SetDock(_title, Dock.Top); editor.Children.Add(_title); editor.Children.Add(_text); root.Children.Add(editor);
        Content = root;
        _blocks.SelectionChanged += (_, _) => SelectBlock();
        _title.TextChanged += (_, _) => { if (!_changing && _selected is not null) { _selected.Title = _title.Text; _dirty = true; } };
        _text.TextChanged += (_, _) => { if (!_changing && _selected is not null) { _selected.Text = _text.Text; _dirty = true; } };
        Closing += (_, e) => { if (_dirty && MessageBox.Show(this, "Закрыть черновик без сохранения последних изменений?", "Черновик инструкции", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) e.Cancel = true; };
        Rebind(0);
    }

    private static void AddButton(Panel panel, string label, Action action)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(8, 4, 8, 4) };
        button.SetResourceReference(StyleProperty, "SecondaryButton");
        button.Click += (_, _) => action(); panel.Children.Add(button);
    }
    private void Commit()
    {
        if (_selected is null) return;
        _selected.Title = _title.Text; _selected.Text = _text.Text;
    }
    private void Rebind(int index)
    {
        _changing = true; _blocks.ItemsSource = null; _blocks.ItemsSource = _draft.Blocks;
        _blocks.SelectedIndex = index >= 0 && index < _draft.Blocks.Count ? index : -1;
        _selected = _blocks.SelectedItem as InstructionDraft.Block;
        _title.Text = _selected?.Title ?? ""; _text.Text = _selected?.Text ?? ""; _changing = false;
    }
    private void SelectBlock()
    {
        if (_changing) return;
        Commit(); _selected = _blocks.SelectedItem as InstructionDraft.Block;
        _changing = true; _title.Text = _selected?.Title ?? ""; _text.Text = _selected?.Text ?? ""; _changing = false;
    }
    private void Move(int offset)
    {
        Commit(); var from = _blocks.SelectedIndex; var to = from + offset;
        if (from < 0 || to < 0 || to >= _draft.Blocks.Count) return;
        (_draft.Blocks[from], _draft.Blocks[to]) = (_draft.Blocks[to], _draft.Blocks[from]); _dirty = true; Rebind(to);
    }
    private void Delete()
    {
        var index = _blocks.SelectedIndex; if (index < 0) return;
        if (MessageBox.Show(this, "Удалить выбранный блок черновика?", "Черновик инструкции", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _draft.Blocks.RemoveAt(index); _selected = null; _dirty = true; Rebind(Math.Min(index, _draft.Blocks.Count - 1));
    }
    private void Open()
    {
        if (_dirty && MessageBox.Show(this, "Открыть другой черновик без сохранения изменений?", "Черновик инструкции", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var dialog = new OpenFileDialog { Filter = "Черновик инструкции (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        try { var loaded = InstructionDraft.Load(File.ReadAllText(dialog.FileName)); _draft = loaded; _selected = null; _dirty = false; Rebind(0); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось открыть черновик"); }
    }
    private void Save()
    {
        Commit(); var dialog = OutputDialog("Черновик инструкции (*.json)|*.json", "Черновик-инструкции.json");
        if (dialog.ShowDialog(this) != true) return;
        if (!AllowOutput(dialog.FileName)) return;
        try { File.WriteAllText(dialog.FileName, _draft.Save()); _dirty = false; }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось сохранить черновик"); }
    }
    private void Export()
    {
        Commit(); var dialog = OutputDialog("Текст Markdown (*.md)|*.md", "Черновик-инструкции.md");
        if (dialog.ShowDialog(this) != true) return;
        if (!AllowOutput(dialog.FileName)) return;
        try { File.WriteAllText(dialog.FileName, _draft.Markdown()); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось выгрузить черновик"); }
    }
    private void ExportDocx()
    {
        Commit(); var dialog = OutputDialog("Документ Word (*.docx)|*.docx", "Черновик-инструкции.docx");
        if (dialog.ShowDialog(this) != true) return;
        if (!AllowOutput(dialog.FileName)) return;
        try { using var output = File.Create(dialog.FileName); InstructionDraftDocx.Write(output, _draft); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось выгрузить DOCX"); }
    }

    private static string LocalDraftFolder => Path.Combine(ConfigService.AppData, "instruction-drafts");

    private SaveFileDialog OutputDialog(string filter, string fileName)
    {
        var dialog = new SaveFileDialog { Filter = filter, FileName = fileName };
        if (_localOnly)
        {
            try { Directory.CreateDirectory(LocalDraftFolder); dialog.InitialDirectory = LocalDraftFolder; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return dialog;
    }

    private bool AllowOutput(string path)
    {
        if (!_localOnly || IsLocalDraftTarget(path, LocalDraftFolder)) return true;
        MessageBox.Show(this, "Для неподтверждённой версии сохраните черновик в папку этого профиля:\n" + LocalDraftFolder,
            "Локальный черновик", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    internal static bool IsLocalDraftTarget(string path, string folder)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            var target = Path.GetFullPath(path);
            if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
            var current = root;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            foreach (var part in Path.GetRelativePath(root, target).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                if ((File.Exists(current) || Directory.Exists(current)) &&
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }
    private void AttachInSandbox()
    {
        Commit();
        try
        {
            var path = _attach!(_draft);
            _attachedPath = path;
            MessageBox.Show(this, "Добавлена новая инструкция в локальную тестовую копию:\n" + path + "\nПрежние файлы сохранены. Публикация в S3 не выполнялась.", "Тестовая инструкция");
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось прикрепить инструкцию"); }
    }
    private async Task PublishPdfAsync()
    {
        if (string.IsNullOrEmpty(_attachedPath)) { MessageBox.Show(this, "Сначала прикрепите новую редакцию в тесте.", "Тестовая инструкция"); return; }
        var dialog = new OpenFileDialog { Filter = "Готовый PDF (*.pdf)|*.pdf", Title = "Выберите PDF этой редакции" };
        if (dialog.ShowDialog(this) != true) return;
        var result = await _publish!(_attachedPath, dialog.FileName);
        MessageBox.Show(this, result.Ok ? "Тестовый PDF опубликован:\n" + result.Url : "PDF не опубликован: " + result.Error, "Тестовое хранилище");
    }
    private void EditSignals()
    {
        Commit(); if (_selected is null) return;
        var rows = new ObservableCollection<InstructionDraft.Signal>(_selected.Signals.Select(s => new InstructionDraft.Signal { Device = s.Device, Channel = s.Channel, Type = s.Type, Name = s.Name }));
        var window = new Window { Title = "Сигналы — " + _selected.Title, Owner = this, Width = 850, Height = 520, MinWidth = 540, MinHeight = 320, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var root = new DockPanel { Margin = new Thickness(12) };
        var help = new TextBlock { Text = "Укажите устройство (ПЛК/FMR), канал, фактический тип сигнала и назначение. Пустая последняя строка добавляет сигнал.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(help, Dock.Top); root.Children.Add(help);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var ok = new Button { Content = "Сохранить", IsDefault = true, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Отмена", IsCancel = true, Padding = new Thickness(12, 5, 12, 5) };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        buttons.Children.Add(ok); buttons.Children.Add(cancel); DockPanel.SetDock(buttons, Dock.Bottom); root.Children.Add(buttons);
        var table = new DataGrid { ItemsSource = rows, AutoGenerateColumns = false, CanUserAddRows = true, CanUserDeleteRows = true };
        foreach (var column in new[] { ("Устройство", nameof(InstructionDraft.Signal.Device)), ("Канал", nameof(InstructionDraft.Signal.Channel)), ("Тип сигнала", nameof(InstructionDraft.Signal.Type)), ("Назначение", nameof(InstructionDraft.Signal.Name)) })
            table.Columns.Add(new DataGridTextColumn
            {
                Header = column.Item1,
                Binding = new Binding(column.Item2) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                EditingElementStyle = TryFindResource(typeof(TextBox)) as Style,
                Width = new DataGridLength(1, DataGridLengthUnitType.Star)
            });
        root.Children.Add(table); window.Content = root;
        ok.Click += (_, _) => { table.CommitEdit(DataGridEditingUnit.Cell, true); table.CommitEdit(DataGridEditingUnit.Row, true); window.DialogResult = true; };
        if (window.ShowDialog() != true) return;
        _selected.Signals = rows.Where(s => !string.IsNullOrWhiteSpace(s.Device) || !string.IsNullOrWhiteSpace(s.Channel) || !string.IsNullOrWhiteSpace(s.Type) || !string.IsNullOrWhiteSpace(s.Name)).ToList();
        _dirty = true;
    }

    private void ConfigureHardware()
    {
        Commit();
        var index = _draft.Blocks.FindIndex(b => b.Title == "Входы и выходы ПЛК / FMR");
        var block = index >= 0 ? _draft.Blocks[index] : new InstructionDraft.Block { Title = "Входы и выходы ПЛК / FMR" };
        var window = new ControllerConfigurationWindow(_draft.Hardware, block.Signals) { Owner = this };
        if (window.ShowDialog() != true) return;
        _draft.Hardware = window.Configuration;
        block.Signals = window.Signals;
        if (index < 0) { _draft.Blocks.Add(block); index = _draft.Blocks.Count - 1; }
        _dirty = true;
        Rebind(index);
    }
}
