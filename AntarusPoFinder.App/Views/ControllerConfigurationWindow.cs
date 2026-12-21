using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using AntarusPoFinder.Core.Services;
using Microsoft.Win32;

namespace AntarusPoFinder.App.Views;

/// <summary>Редактор устройств и сигналов; не подключается к ПЛК и не угадывает параметры.</summary>
public sealed class ControllerConfigurationWindow : Window
{
    private ObservableCollection<ControllerConfiguration.Device> _devices = new();
    private ObservableCollection<InstructionDraft.Signal> _signals = new();
    private readonly DataGrid _deviceGrid = new() { AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = true, HeadersVisibility = DataGridHeadersVisibility.Column, EnableColumnVirtualization = false };
    private readonly DataGrid _signalGrid = new() { AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false, HeadersVisibility = DataGridHeadersVisibility.Column, EnableColumnVirtualization = false };
    public ControllerConfiguration Configuration { get; private set; } = new();
    public List<InstructionDraft.Signal> Signals { get; private set; } = new();

    public ControllerConfigurationWindow(ControllerConfiguration? configuration, IEnumerable<InstructionDraft.Signal> signals)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "Конструктор ПЛК и модулей"; Width = 1040; Height = 680; MinWidth = 640; MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new Thickness(12) };
        root.SetResourceReference(Panel.BackgroundProperty, "BgBrush");
        var help = new TextBlock { Text = "Укажите ПЛК и модули, затем сформируйте каналы. Тип сигнала и источник или приёмник заполняются вручную; шаблон можно сохранить и повторно использовать.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        help.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        DockPanel.SetDock(help, Dock.Top); root.Children.Add(help);
        var controls = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        Button(controls, "Добавить модуль", () => _devices.Add(new ControllerConfiguration.Device()));
        Button(controls, "Удалить устройство", () => { if (_deviceGrid.SelectedItem is ControllerConfiguration.Device d) _devices.Remove(d); });
        Button(controls, "Сформировать каналы", Generate);
        Button(controls, "Открыть шаблон", OpenTemplate);
        Button(controls, "Модули из шаблона", AddTemplateModules);
        Button(controls, "Сохранить шаблон", SaveTemplate);
        DockPanel.SetDock(controls, Dock.Top); root.Children.Add(controls);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        Button(footer, "Применить", Apply, primary: true);
        var cancel = new Button { Content = "Отмена", IsCancel = true, Padding = new Thickness(12, 5, 12, 5) };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        footer.Children.Add(cancel);
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        var tabs = new TabControl();
        tabs.SetResourceReference(BackgroundProperty, "BgCardBrush");
        tabs.SetResourceReference(BorderBrushProperty, "BorderBrush2");
        var checkStyle = TryFindResource("InstructionCheckBox") as Style;
        var displayCheck = new Style(typeof(CheckBox), checkStyle);
        displayCheck.Setters.Add(new Setter(IsHitTestVisibleProperty, false));
        displayCheck.Setters.Add(new Setter(FocusableProperty, false));
        displayCheck.Setters.Add(new Setter(HorizontalAlignmentProperty, HorizontalAlignment.Center));
        _deviceGrid.Columns.Add(new DataGridCheckBoxColumn
        {
            Header = "ПЛК", Binding = Bind(nameof(ControllerConfiguration.Device.IsController)), Width = 65,
            ElementStyle = displayCheck, EditingElementStyle = checkStyle
        });
        _deviceGrid.Columns.Add(new DataGridTextColumn { Header = "Название ПЛК / модуля", Binding = Bind(nameof(ControllerConfiguration.Device.Name)), Width = 210 });
        foreach (var (title, path) in new[] { ("AI", nameof(ControllerConfiguration.Device.AnalogInputs)), ("AO", nameof(ControllerConfiguration.Device.AnalogOutputs)), ("DI", nameof(ControllerConfiguration.Device.DigitalInputs)), ("DO", nameof(ControllerConfiguration.Device.DigitalOutputs)), ("COM", nameof(ControllerConfiguration.Device.ComPorts)) })
            _deviceGrid.Columns.Add(new DataGridTextColumn { Header = title, Binding = Bind(path), Width = title == "COM" ? 70 : 55 });
        foreach (var (title, path) in new[] { ("Устройство", nameof(InstructionDraft.Signal.Device)), ("Канал", nameof(InstructionDraft.Signal.Channel)) })
            _signalGrid.Columns.Add(new DataGridTextColumn { Header = title, Binding = Bind(path), Width = 130, IsReadOnly = true });
        var typeEditor = new FrameworkElementFactory(typeof(ComboBox));
        typeEditor.SetValue(ComboBox.IsEditableProperty, true);
        typeEditor.SetValue(ItemsControl.ItemsSourceProperty, new[] { "4–20 мА", "0–20 мА", "0–10 В", "сухой контакт", "другой" });
        typeEditor.SetBinding(ComboBox.TextProperty, Bind(nameof(InstructionDraft.Signal.Type)));
        var typeTemplate = new DataTemplate { VisualTree = typeEditor };
        _signalGrid.Columns.Add(new DataGridTemplateColumn { Header = "Тип сигнала", CellTemplate = typeTemplate, CellEditingTemplate = typeTemplate, Width = 160 });
        _signalGrid.Columns.Add(new DataGridTextColumn { Header = "Источник / приёмник", Binding = Bind(nameof(InstructionDraft.Signal.Name)), Width = 220 });
        // Стандартный редактор столбца переопределяет неявный стиль TextBox.
        foreach (var column in _deviceGrid.Columns.Concat(_signalGrid.Columns).OfType<DataGridTextColumn>())
            column.EditingElementStyle = TryFindResource(typeof(TextBox)) as Style;
        tabs.Items.Add(Tab("ПЛК и модули", _deviceGrid));
        tabs.Items.Add(Tab("Каналы и сигналы", _signalGrid));
        root.Children.Add(tabs); Content = root;
        var devices = configuration?.Devices;
        if (devices is null || devices.Count == 0) devices = ControllerConfiguration.Create().Devices;
        SetRows(devices.Select(CloneDevice), signals.Select(CloneSignal));
    }

    private static Binding Bind(string property) => new(property) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged, ValidatesOnExceptions = true, NotifyOnValidationError = true };
    private static TabItem Tab(string title, object content)
    {
        var tab = new TabItem { Header = title, Content = content };
        tab.SetResourceReference(StyleProperty, "ControllerTab");
        return tab;
    }
    private static void Button(Panel parent, string caption, Action action, bool primary = false)
    {
        var button = new Button { Content = caption, Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 6, 6) };
        button.SetResourceReference(StyleProperty, primary ? "PrimaryButton" : "SecondaryButton");
        button.Click += (_, _) => action(); parent.Children.Add(button);
    }
    private static ControllerConfiguration.Device CloneDevice(ControllerConfiguration.Device d) => new() { Name = d.Name, IsController = d.IsController, AnalogInputs = d.AnalogInputs, AnalogOutputs = d.AnalogOutputs, DigitalInputs = d.DigitalInputs, DigitalOutputs = d.DigitalOutputs, ComPorts = d.ComPorts };
    private static InstructionDraft.Signal CloneSignal(InstructionDraft.Signal s) => new() { Device = s.Device, Channel = s.Channel, Type = s.Type, Name = s.Name };
    private void SetRows(IEnumerable<ControllerConfiguration.Device> devices, IEnumerable<InstructionDraft.Signal> signals)
    {
        _devices = new ObservableCollection<ControllerConfiguration.Device>(devices); _deviceGrid.ItemsSource = _devices;
        _signals = new ObservableCollection<InstructionDraft.Signal>(signals); _signalGrid.ItemsSource = _signals;
    }
    private bool CommitRows()
    {
        if (!_deviceGrid.CommitEdit(DataGridEditingUnit.Cell, true) || !_deviceGrid.CommitEdit(DataGridEditingUnit.Row, true) ||
            !_signalGrid.CommitEdit(DataGridEditingUnit.Cell, true) || !_signalGrid.CommitEdit(DataGridEditingUnit.Row, true))
        { MessageBox.Show(this, "Проверьте значения в таблице: количество каналов задаётся целым числом.", Title); return false; }
        return true;
    }
    private ControllerConfiguration Current() => new() { Devices = _devices.Select(CloneDevice).ToList() };
    private static string TemplateDirectory()
    {
        var path = Path.Combine(ConfigService.AppData, "controller-templates");
        Directory.CreateDirectory(path);
        return path;
    }
    private void Generate()
    {
        if (!CommitRows()) return;
        SynchronizeChannels();
    }
    private bool SynchronizeChannels()
    {
        try
        {
            var generated = Current().MakeSignals(_signals);
            var removed = _signals.Where(s => !generated.Any(n => string.Equals(n.Device, s.Device, StringComparison.OrdinalIgnoreCase) && string.Equals(n.Channel, s.Channel, StringComparison.OrdinalIgnoreCase)) && (!string.IsNullOrWhiteSpace(s.Type) || !string.IsNullOrWhiteSpace(s.Name))).ToList();
            if (removed.Count > 0 && MessageBox.Show(this, $"Будут удалены заполненные данные каналов: {removed.Count}. Продолжить?", Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return false;
            _signals = new ObservableCollection<InstructionDraft.Signal>(generated); _signalGrid.ItemsSource = _signals;
            return true;
        }
        catch (ArgumentException ex) { MessageBox.Show(this, ex.Message, Title); return false; }
    }
    private void Apply()
    {
        if (!CommitRows() || !SynchronizeChannels()) return;
        try { var value = Current(); value.Validate(); Configuration = value; Signals = _signals.Select(CloneSignal).ToList(); DialogResult = true; }
        catch (ArgumentException ex) { MessageBox.Show(this, ex.Message, Title); }
    }
    private void SaveTemplate()
    {
        if (!CommitRows()) return;
        try
        {
            var json = new ControllerTemplate { Configuration = Current(), Signals = _signals.Select(CloneSignal).ToList() }.Save();
            var dialog = new SaveFileDialog { Filter = "Шаблон оборудования (*.json)|*.json", FileName = "Шаблон-оборудования.json", InitialDirectory = TemplateDirectory() };
            if (dialog.ShowDialog(this) == true) File.WriteAllText(dialog.FileName, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { MessageBox.Show(this, ex.Message, Title); }
    }
    private void OpenTemplate()
    {
        try
        {
            var dialog = new OpenFileDialog { Filter = "Шаблон оборудования (*.json)|*.json", InitialDirectory = TemplateDirectory() };
            if (dialog.ShowDialog(this) != true) return;
            if (MessageBox.Show(this, "Заменить текущую конфигурацию и сигналы выбранным шаблоном?", Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var value = ControllerTemplate.Load(File.ReadAllText(dialog.FileName)); SetRows(value.Configuration.Devices.Select(CloneDevice), value.Signals.Select(CloneSignal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException or System.Text.Json.JsonException) { MessageBox.Show(this, ex.Message, Title); }
    }
    private void AddTemplateModules()
    {
        if (!CommitRows()) return;
        try
        {
            var dialog = new OpenFileDialog { Filter = "Шаблон оборудования (*.json)|*.json", InitialDirectory = TemplateDirectory() };
            if (dialog.ShowDialog(this) != true) return;
            var value = ControllerTemplate.Load(File.ReadAllText(dialog.FileName));
            var modules = value.Configuration.Devices.Where(d => !d.IsController).ToList();
            if (modules.Count == 0) { MessageBox.Show(this, "В шаблоне нет модулей расширения.", Title); return; }
            if (modules.Any(m => _devices.Any(d => string.Equals(d.Name.Trim(), m.Name.Trim(), StringComparison.OrdinalIgnoreCase))))
            { MessageBox.Show(this, "Устройство с таким названием уже есть. Переименуйте его перед добавлением модулей.", Title); return; }
            foreach (var module in modules) _devices.Add(CloneDevice(module));
            foreach (var signal in value.Signals.Where(s => modules.Any(m => string.Equals(m.Name, s.Device, StringComparison.OrdinalIgnoreCase)))) _signals.Add(CloneSignal(signal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException or System.Text.Json.JsonException) { MessageBox.Show(this, ex.Message, Title); }
    }
}
