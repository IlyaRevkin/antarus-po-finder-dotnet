using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

/// <summary>Правка таблицы параметров — и разбор только что выбранного txt, и правка уже
/// сохранённого документа. ОДНО окно на оба случая намеренно: и там и там человек делает ровно одно
/// и то же — смотрит на строки, поправляет, пишет «зачем» и сохраняет. Разница только в том, откуда
/// пришли строки, и ради неё второе такое же окно заводить незачем.
///
/// Импорт вслепую («выбрал файл — что-то записалось») бесполезен: разбор чужого текста ошибается, и
/// увидеть это надо ДО того, как документ уедет к коллегам общим конфигом.
///
/// Само окно ничего не решает и в базу не пишет — оно отдаёт наружу название, строки и «зачем»,
/// а записывает их ParamTableEditing (он под тестами).</summary>
public partial class ParamTableEditorDialog : Window
{
    /// <summary>Как показать «чем задано значение» человеку. Три состояния, и пустая ячейка без
    /// пометки врёт: наладчик не отличит «здесь ноль» от «здесь надо посмотреть на шильдик».</summary>
    private static readonly (string Label, string State)[] States =
    {
        ("Значение", ParamValueState.Set),
        ("Уточнить по ПЛК", ParamValueState.Ask),
        ("Снимается по месту", ParamValueState.OnSite),
    };

    /// <summary>Назначение строки для показа в ячейке. Список, а не две галочки: галочки заняли бы
    /// две колонки там, где смысл один («на каком этапе это выставляют»), а сочетание «и то и то»
    /// всё равно пришлось бы объяснять словами.</summary>
    private static readonly (string Label, string Purpose)[] Purposes =
    {
        ("—", ""),
        ("Наладка", ParamRowPurpose.Commissioning),
        ("Сервис", ParamRowPurpose.Service),
        ("Наладка и сервис", ParamRowPurpose.Commissioning + "," + ParamRowPurpose.Service),
    };

    private static string PurposeLabelOf(string? purpose)
    {
        var normalized = ParamPurposes.Normalize(purpose);
        return Purposes.FirstOrDefault(p => p.Purpose == normalized).Label ?? Purposes[0].Label;
    }

    public sealed class RowVm
    {
        public RowVm(IReadOnlyList<string> groups, IReadOnlyList<string> extraKeys)
        {
            Groups = groups;
            ExtraKeys = extraKeys;
            Extras = extraKeys.Select(_ => "").ToList();
        }

        /// <summary>Справочник групп — общий список на все строки, у каждой строки свой выпадающий
        /// список из него же.</summary>
        public IReadOnlyList<string> Groups { get; }

        /// <summary>Ключи своих столбцов документа — по одному на каждую ячейку в
        /// <see cref="Extras"/>, в том же порядке.</summary>
        public IReadOnlyList<string> ExtraKeys { get; }

        /// <summary>Значения своих столбцов ПО МЕСТУ, а не словарём: столбцы для них заводятся в
        /// коде (их число известно только на открытии окна), и привязка к «Extras[0]» ловит любой
        /// заголовок — в том числе с пробелами и скобками, на которых путь привязки со словарём
        /// разбирается неверно.</summary>
        public List<string> Extras { get; }

        public IReadOnlyList<string> StateChoices => States.Select(s => s.Label).ToList();

        public string GroupName { get; set; } = ParamGroupCatalog.Main;
        public string Code { get; set; } = "";
        public string Title { get; set; } = "";
        public string Value { get; set; } = "";
        public string Factory { get; set; } = "";
        public string Unit { get; set; } = "";
        public string Description { get; set; } = "";
        public string Applicability { get; set; } = "";
        public string AppliesWhen { get; set; } = "";

        public string StateLabel { get; set; } = States[0].Label;

        public IReadOnlyList<string> PurposeChoices => Purposes.Select(p => p.Label).ToList();

        /// <summary>Назначение строки подписью из <see cref="Purposes"/>. Подписью, а не токеном:
        /// ячейка сетки показывает то, что в ней выбрано, и токен «commissioning» человек читал бы
        /// глазами прямо в таблице.</summary>
        public string PurposeLabel { get; set; } = Purposes[0].Label;

        public ParamTableRow ToRow() => new()
        {
            GroupName = GroupName,
            Code = Code,
            Title = Title,
            Value = Value,
            ValueState = States.FirstOrDefault(s => s.Label == StateLabel).State ?? ParamValueState.Set,
            Factory = Factory,
            Unit = Unit,
            Description = Description,
            Applicability = Applicability,
            AppliesWhen = AppliesWhen,
            Purpose = Purposes.FirstOrDefault(p => p.Label == PurposeLabel).Purpose ?? "",
            // Своё содержимое строки собирается заново из ячеек. Значения столбцов, которых в этом
            // окне не показывали (снятые), при этом теряются намеренно: сохранение заводит НОВУЮ
            // редакцию, и тащить в неё то, чего человек не видел, значит записать за него.
            Extra = ParamRowExtra.Format(BuildExtra()),
        };

        private Dictionary<string, string> BuildExtra()
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < ExtraKeys.Count && i < Extras.Count; i++)
                values[ExtraKeys[i]] = Extras[i] ?? "";
            return values;
        }

        public static RowVm From(ParamTableRow row, IReadOnlyList<string> groups, IReadOnlyList<string> extraKeys)
        {
            var vm = new RowVm(groups, extraKeys)
            {
                GroupName = row.GroupName,
                Code = row.Code,
                Title = row.Title,
                Value = row.Value,
                Factory = row.Factory,
                Unit = row.Unit,
                Description = row.Description,
                Applicability = row.Applicability,
                AppliesWhen = row.AppliesWhen,
                StateLabel = States.First(s => s.State == ParamValueState.Normalize(row.ValueState)).Label,
                PurposeLabel = PurposeLabelOf(row.Purpose),
            };

            var stored = ParamRowExtra.Parse(row.Extra);
            for (var i = 0; i < extraKeys.Count; i++)
                vm.Extras[i] = stored.TryGetValue(extraKeys[i], out var value) ? value : "";
            return vm;
        }
    }

    private readonly List<string> _groups;
    private readonly List<ParamTableColumn> _columns;
    private readonly List<string> _extraKeys;
    private readonly ObservableCollection<RowVm> _rows = new();

    /// <summary>Байты выбранного файла — их приходится держать при себе на всё время окна: смена
    /// кодировки перечитывает ТЕ ЖЕ байты заново, а не открывает файл ещё раз (файл мог лежать на
    /// шаре, которая успела отвалиться).</summary>
    private readonly byte[]? _bytes;
    private readonly string _fileName = "";
    private string _sourceText = "";

    /// <summary>Как таблица выглядела, когда окно открыли. Нужен ровно для одного вопроса: правили
    /// её или просто посмотрели. Сравнение по содержимому, а не флажок «что-то трогали»: человек
    /// вписывает значение, потом стирает обратно — и спрашивать его на выходе не за что.</summary>
    private string _openedAs = "";

    public string ResultName => NameInput.Text.Trim();
    public string ResultReason => ReasonInput.Text.Trim();
    public List<ParamTableRow> ResultRows { get; private set; } = new();

    /// <summary>Чем кончилась правка: true — сохранили, false — ушли без сохранения, null — ещё
    /// не решили. Отдельно от <see cref="Window.DialogResult"/> намеренно: DialogResult WPF
    /// разрешает трогать ТОЛЬКО у окна, открытого через ShowDialog, а у показанного обычным Show
    /// (и у не показанного вовсе — так окно живёт в тестах) присваивание бросает
    /// InvalidOperationException и валит приложение. По этому падению у нас уже есть
    /// автоматический отчёт, поэтому исход держим у себя, а наружу отдаём, только когда окно
    /// действительно модальное.</summary>
    internal bool? Outcome { get; private set; }

    private bool _modal;
    private bool _closing;

    /// <summary>Единственный поддерживаемый способ открыть окно. Прячет <see cref="Window.ShowDialog"/>
    /// ради одной строки — отметки «нас открыли модально», без которой окно не знает, можно ли ему
    /// писать DialogResult.</summary>
    public new bool? ShowDialog()
    {
        _modal = true;
        return base.ShowDialog();
    }

    private void SetOutcome(bool saved)
    {
        Outcome = saved;
        if (_modal) DialogResult = saved;
        else if (!_closing) Close();
    }

    private ParamTableEditorDialog(IEnumerable<string> groups, IEnumerable<ParamTableColumn>? columns)
    {
        InitializeComponent();
        _groups = groups.ToList();
        _columns = (columns ?? Enumerable.Empty<ParamTableColumn>()).ToList();
        _extraKeys = _columns.Select(c => c.Key).ToList();
        AddOwnColumns();
        RowsGrid.ItemsSource = _rows;
        Closing += Editor_Closing;
        KeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Escape) return;
            e.Handled = true;
            ConfirmExit();
        };
        foreach (var choice in TextFileEncoding.Choices) EncodingCombo.Items.Add(choice);
        EncodingCombo.SelectedIndex = 0;
        // Назначение строки (наладка/сервис). Столбец объявлен в разметке скрытым и открывается
        // здесь: до 2.2 он показывался только в бете, пока разметку обкатывали. Данные в базе были
        // всегда, поэтому уже проставленная разметка никуда не делась.
        PurposeColumn.Visibility = Visibility.Visible;
        GuessPurposeBtn.Visibility = Visibility.Visible;
    }

    /// <summary>Свои столбцы документа — колонками справа от встроенных. В коде, а не в XAML, по
    /// единственной причине: сколько их и как они называются, известно только на открытии окна.
    /// Привязка идёт по МЕСТУ («Extras[0]»), а не по названию столбца: заголовок пишет человек, и
    /// в нём бывают пробелы, точки и скобки, на которых путь привязки разбирается не так.</summary>
    private void AddOwnColumns()
    {
        var cellStyle = (Style)FindResource("DataGridCellText");
        for (var i = 0; i < _columns.Count; i++)
            RowsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = _columns[i].Title,
                Binding = new System.Windows.Data.Binding($"Extras[{i}]")
                {
                    Mode = System.Windows.Data.BindingMode.TwoWay,
                    UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged,
                },
                Width = new DataGridLength(1, DataGridLengthUnitType.Star),
                MinWidth = 110,
                ElementStyle = cellStyle,
            });
    }

    /// <summary>Импорт: разбор только что выбранного текстового файла.</summary>
    public ParamTableEditorDialog(IEnumerable<string> groups, byte[] bytes, string fileName)
        : this(groups, null)
    {
        _bytes = bytes;
        _fileName = fileName;
        Title = "Импорт таблицы параметров: " + fileName;
        Intro.Text = "Так разобрался выбранный файл. Поправьте, что разобралось не так, — и только после этого сохраняйте: "
                     + "документ уедет к коллегам общим конфигом, и вслепую его туда отправлять нечего.";
        ReasonInput.Text = "перенесено из " + fileName;
        Reparse();
    }

    /// <summary>Правка уже сохранённого документа: строки берутся из его последней ревизии.</summary>
    public ParamTableEditorDialog(IEnumerable<string> groups, IEnumerable<ParamTableColumn> columns,
        string documentName, IEnumerable<ParamTableRow> rows)
        : this(groups, columns)
    {
        Title = "Правка таблицы параметров: " + documentName;
        Intro.Text = "Правка сохранится НОВОЙ ревизией: прежняя останется как была, и переключаться между ними можно будет "
                     + "в окне документа. Что именно изменилось, программа посчитает сама — от вас нужно только «зачем».";
        NameInput.Text = documentName;
        EncodingLabel.Visibility = Visibility.Collapsed;
        EncodingCombo.Visibility = Visibility.Collapsed;
        ShowSourceBtn.Visibility = Visibility.Collapsed;
        Fill(rows);
    }

    private void Fill(IEnumerable<ParamTableRow> rows)
    {
        _rows.Clear();
        foreach (var row in rows) _rows.Add(RowVm.From(row, _groups, _extraKeys));
        _openedAs = Snapshot();
        RefreshCount();
    }

    private void RefreshCount() => CountLabel.Text = $"Строк: {_rows.Count}";

    /// <summary>Перечитать те же байты выбранной кодировкой и разобрать заново. Правки, сделанные
    /// руками, при этом теряются — но смена кодировки означает, что разбор был мусорным целиком, и
    /// сохранять из него нечего.</summary>
    private void Reparse()
    {
        if (_bytes is null) return;

        var choice = EncodingCombo.SelectedItem as string;
        var preview = ParamTableEditing.Preview(_bytes, _fileName, choice);
        _sourceText = preview.Text;
        if (NameInput.Text.Trim().Length == 0) NameInput.Text = preview.SuggestedName;
        // Разметка «наладка/сервис» переживает перечитывание: в исходном txt её нет и разбор её
        // не придумает, а терять руками проставленное молча нельзя (ParamPurposes.CarryOver
        // сопоставляет строки тем же ключом, что и разбор изменений).
        ParamPurposes.CarryOver(_rows.Select(r => r.ToRow()).ToList(), preview.Rows);
        Fill(preview.Rows);

        WarningsText.Text = string.Join("\n", preview.Warnings);
        WarningsBox.Visibility = preview.Warnings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Encoding_Changed(object sender, SelectionChangedEventArgs e) => Reparse();

    private void ShowSource_Click(object sender, RoutedEventArgs e)
    {
        // Исходный текст рядом с таблицей — то, с чем сверяют разбор. Отдельным окном, а не панелью
        // в этом же: сверяются один раз, а место на строки таблицы нужно всегда.
        TextViewDialog.Show(this, "Исходный текст: " + _fileName, _sourceText);
    }

    private void AddRow_Click(object sender, RoutedEventArgs e)
    {
        var at = RowsGrid.SelectedIndex;
        var fresh = new RowVm(_groups, _extraKeys)
        {
            // Новая строка наследует группу и условия соседа: её заводят, чтобы дописать параметр
            // РЯДОМ с выделенным, а не в другой конец таблицы.
            GroupName = at >= 0 ? _rows[at].GroupName : ParamGroupCatalog.Main,
            Applicability = at >= 0 ? _rows[at].Applicability : "",
            AppliesWhen = at >= 0 ? _rows[at].AppliesWhen : "",
        };
        if (at >= 0) _rows.Insert(at + 1, fresh);
        else _rows.Add(fresh);
        RowsGrid.SelectedItem = fresh;
        RefreshCount();
    }

    private void Description_Click(object sender, RoutedEventArgs e)
    {
        RowsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        RowsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (RowsGrid.SelectedItem is not RowVm row) return;
        var dialog = new ParamDescriptionDialog($"{row.Code} {row.Title}".Trim(), row.Description, false) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        row.Description = dialog.Description;
        // Модель строки не уведомляет о правках: после отдельного окна обновляем ячейку явно.
        RowsGrid.Items.Refresh();
    }

    private void RemoveRow_Click(object sender, RoutedEventArgs e)
    {
        if (RowsGrid.SelectedItem is not RowVm row) return;
        _rows.Remove(row);
        RefreshCount();
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e) => Move(-1);

    private void MoveDown_Click(object sender, RoutedEventArgs e) => Move(+1);

    private void Move(int delta)
    {
        var at = RowsGrid.SelectedIndex;
        var to = at + delta;
        if (at < 0 || to < 0 || to >= _rows.Count) return;
        _rows.Move(at, to);
        RowsGrid.SelectedIndex = to;
    }

    /// <summary>Разметить строки по их же содержимому. Заполняет ТОЛЬКО пустые назначения: кнопку
    /// жмут на полуразмеченной таблице, и переписать ручную разметку регулярками значит обесценить
    /// уже сделанную работу. Сколько строк осталось человеку — говорим числом, иначе он решит, что
    /// кнопка разметила всё.</summary>
    private void GuessPurpose_Click(object sender, RoutedEventArgs e)
    {
        RowsGrid.CommitEdit(DataGridEditingUnit.Row, true);

        var rows = _rows.Select(r => r.ToRow()).ToList();
        var marked = ParamPurposes.GuessAll(rows);
        for (var i = 0; i < rows.Count; i++)
            _rows[i].PurposeLabel = PurposeLabelOf(rows[i].Purpose);
        // RowVm об изменениях не извещает (обычная модель строки этого окна), поэтому сетку
        // перерисовываем сами — иначе разметка появилась бы только после прокрутки.
        RowsGrid.Items.Refresh();

        var left = rows.Count(r => r.Kind != ParamRowKind.Note && ParamPurposes.Normalize(r.Purpose).Length == 0);
        AppMessageBox.Show(
            marked == 0
                ? "Угадать ничего не удалось — назначения проставляются в столбце «Назначение» вручную."
                : $"Размечено строк: {marked}. Осталось без назначения: {left} — их видно при любом отборе, но наладчику они ничего не подсказывают.",
            "Назначение строк", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (TrySave()) SetOutcome(true);
    }

    private bool TrySave()
    {
        // Правка ячейки, из которой ещё не вышли, иначе в объект не попадёт: человек дописал
        // значение и сразу нажал «Сохранить», а сохранилось бы прежнее.
        RowsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        RowsGrid.CommitEdit(DataGridEditingUnit.Row, true);

        if (ResultName.Length == 0)
        {
            AppMessageBox.Show("У документа должно быть название — по нему его находят в списке.",
                "Таблица параметров", MessageBoxButton.OK, MessageBoxImage.Warning);
            NameInput.Focus();
            return false;
        }

        var rows = ParamTableEditing.Tidy(_rows.Select(r => r.ToRow()), _groups);
        if (rows.Count == 0)
        {
            AppMessageBox.Show("В таблице не осталось ни одной строки — сохранять нечего.",
                "Таблица параметров", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        ResultRows = rows;
        return true;
    }

    /// <summary>Строки и название одной строкой текста — этого достаточно, чтобы понять, изменилось
    /// ли что-нибудь. Сравнивать объекты попарно здесь незачем: нам нужен ответ «да/нет», а не что
    /// именно поменялось (это посчитает ParamTableDiff уже при сохранении).</summary>
    private string Snapshot()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(NameInput.Text.Trim()).Append('\u0001');
        foreach (var row in _rows.Select(r => r.ToRow()))
        {
            sb.Append(row.Kind).Append('\u0002').Append(row.GroupName).Append('\u0002')
              .Append(row.Code).Append('\u0002').Append(row.Title).Append('\u0002')
              .Append(row.Value).Append('\u0002').Append(row.ValueState).Append('\u0002')
              .Append(row.Factory).Append('\u0002').Append(row.Unit).Append('\u0002')
              .Append(row.Description).Append('\u0002').Append(row.Applicability).Append('\u0002')
              .Append(row.AppliesWhen).Append('\u0002').Append(row.Purpose).Append('\u0002')
              .Append(row.Extra).Append('\u0001');
        }
        return sb.ToString();
    }

    private bool HasUnsavedChanges => !string.Equals(Snapshot(), _openedAs, StringComparison.Ordinal);

    /// <summary>Уход из редактора с несохранёнными правками.
    ///
    /// Тикет дословно: «после выхода из интерфейса параметров, в случае изменения выводить окно
    /// сохранять ли изменение или нет, и комментарий что поменялось». До этого «Отмена» и крестик
    /// молча выбрасывали работу — а в таблице на полсотни строк это полчаса, которых уже не вернуть.
    ///
    /// Вопрос задаётся ТОЛЬКО когда правки есть. Лишний вопрос на выходе приучает жать «да» не
    /// глядя, и тогда он перестаёт защищать в тот единственный раз, когда это важно.
    ///
    /// «Нет» означает потерю правок, и в тексте это сказано прямо, а не намёком: кнопка, после
    /// которой работа исчезает, обязана называть последствие.</summary>
    private bool ConfirmExit()
    {
        // Завершаем активную ячейку ДО сравнения: крестик и Escape не обязаны уводить из неё фокус.
        RowsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        RowsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var outcome = ParamTableEditorExit.Resolve(HasUnsavedChanges, () =>
        {
            var answer = AppMessageBox.Show(
                "В таблице есть несохранённые правки." + Environment.NewLine + Environment.NewLine +
                "«Да» — сохранить их новой ревизией." + Environment.NewLine +
                "«Нет» — закрыть и потерять правки." + Environment.NewLine +
                "«Отмена» — вернуться к правке.",
                "Таблица параметров", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

            return answer switch
            {
                MessageBoxResult.Yes => ParamTableEditorExit.Choice.Save,
                MessageBoxResult.No => ParamTableEditorExit.Choice.Discard,
                _ => ParamTableEditorExit.Choice.Cancel,
            };
        }, TrySave);
        if (outcome == ParamTableEditorExit.Outcome.Stay) return false;
        // Один и тот же путь проверок для кнопки сохранения и ухода. Успех возвращаем владельцу,
        // который записывает ревизию, а не заменяем его отказом после ответа «Да».
        SetOutcome(outcome == ParamTableEditorExit.Outcome.Saved);
        return true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        ConfirmExit();
    }

    /// <summary>Крестик окна — тот же выход, и обходить вопрос он не имеет права: закрывают окно
    /// крестиком ничуть не реже, чем кнопкой.</summary>
    private void Editor_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // Сохранение и отказ уже прошли через вопрос — второй раз спрашивать не за что.
        if (Outcome is not null) return;
        _closing = true;
        try
        {
            if (!ConfirmExit()) e.Cancel = true;
        }
        finally
        {
            if (e.Cancel) _closing = false;
        }
    }
}
