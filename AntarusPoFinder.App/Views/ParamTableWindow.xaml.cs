using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

/// <summary>Таблица параметров ПЧ/УПП: что выставлять на объекте и что менялось от редакции к
/// редакции.
///
/// Собрано из двух уже работающих образцов, а не придумано заново: список ревизий слева — как в
/// «Истории изменений программы» (AppChangelogWindow), «сверху таблица, снизу разбор через
/// GridSplitter» с подсветкой строк — как в «Истории версий» (HistoryDialog).
///
/// Наладчику здесь чтение и отбор по аппарату; правка — программисту и администратору
/// (ParamTableEditing.CanEdit). Причина не в недоверии: документ ездит в общем конфиге, и правка
/// «по месту, чтобы сходилось» разошлась бы с замыслом программиста молча и сразу у всех.</summary>
public partial class ParamTableWindow : Window
{
    private readonly AppServices _services;
    private readonly IAppHost _host;
    private readonly string _diskPath;
    private readonly string _filename;

    /// <summary>СВОБОДНАЯ ТАБЛИЦА — документ, не привязанный ни к какому файлу параметров.
    ///
    /// Решение Ильи по бете 2.0: «параметры ПЧ УПП всегда таблица, не зависим от файлов, чиста
    /// старого диска и тп не нужна». Наладчику нужны ЗНАЧЕНИЯ, а не то, из какого .par их когда-то
    /// вычитали, и привязка к файлу в этом месте была наследством файлового порядка, а не смыслом.
    ///
    /// Отдельного поля в базе под это нет и не нужно: свободная таблица — запись с пустыми
    /// disk_path/filename, схема это допускала всегда (см. Database.GetStandaloneParamTables).
    /// Поэтому и признак здесь вычисляется, а не передаётся: два источника правды о том, при файле
    /// документ или нет, разъехались бы на первой же правке.</summary>
    private readonly bool _standalone;

    /// <summary>Шкаф, от которого открыли окно (карточка прошивки). Новые свободные таблицы
    /// привязываются к нему сами — см. параметр forSubtypeId у конструктора.</summary>
    private readonly int? _forSubtypeId;

    private List<ParamTableRevision> _revisions = new();
    private List<ParamTableRow> _rows = new();
    private ParamTableDiff.Result? _diff;
    private List<ParamTableColumn> _ownColumns = new();
    private int _builtInColumns;

    /// <summary>К каким типам и подтипам шкафов относится файл документа. Пересчитывается при
    /// открытии и после каждой правки: привязка живёт не в документе, а в записях файла параметров,
    /// и меняют её отсюда же.</summary>
    private ParamTableBinding.Result _binding = new(new(), null);

    /// <summary>Код строки, к которой надо подмотать таблицу при открытии (пришли из поиска).
    /// Гасится после первого показа: дальше человек крутит таблицу сам, и лезть в это уже нельзя.</summary>
    private string _focusCode = "";

    /// <summary>Строка таблицы для показа: сами данные плюс пометка «что с ней стало относительно
    /// предыдущей ревизии».</summary>
    public sealed class RowVm
    {
        public string GroupName { get; init; } = "";

        /// <summary>Блок применимости, в который строка попала: «Только для ПЧ №1», «Для 55 ГЦ».
        /// По нему идёт ВТОРОЙ уровень группировки представления — подзаголовок внутри раздела,
        /// ровно как в исходном txt. Колонок «Только для» и «Когда нужно» из-за этого больше нет:
        /// на живом корпусе они заполнены в 0,2 % и 3 % строк, а ширину занимали всегда и стояли
        /// за правым краем окна (см. Core/Services/ParamTableView.cs).</summary>
        public ParamTableView.Block Block { get; init; } = new(0, "");

        public string Code { get; init; } = "";
        public string Title { get; init; } = "";
        public string Description { get; init; } = "";

        public string ValueDisplay { get; init; } = "";
        public string Factory { get; init; } = "";
        public bool IsNote { get; init; }

        /// <summary>Значения своих столбцов документа ПО МЕСТУ — в том же порядке, в каком колонки
        /// для них заведены в коде (см. ShowOwnColumns). По месту, а не по названию: заголовок
        /// пишет человек, и путь привязки со скобками и пробелами внутри разбирается не так.</summary>
        public List<string> Extras { get; init; } = new();

        /// <summary>Имя изменения ровно как у ParamTableDiff.ChangeKind — по нему подсвечивает
        /// DataGrid.RowStyle. Пусто — строка не менялась.</summary>
        public string Change { get; init; } = "";

        public string ChangeMark { get; init; } = "";

        /// <summary>Назначение строки словом: «наладка», «сервис», «наладка · сервис». Пусто —
        /// не размечена, и такая строка видна при любом отборе (см. ParamPurposes.Filter).</summary>
        public string PurposeLabel { get; init; } = "";
    }

    private sealed class RevisionVm
    {
        public ParamTableRevision Source { get; init; } = new();

        /// <summary>Номер ПОКАЗА, а не хранимый: хранимый присвоила заведшая машина, и после обмена
        /// конфигом «третьих» в одном документе бывает две (см. ParamTableNumbering).</summary>
        public string Header => $"Ревизия {Source.DisplayNumber}";

        /// <summary>Дата, автор и — если номера разошлись — под каким номером ревизию завели.
        /// Молчать об этом нельзя: под старым номером она названа в чужих Summary и в разговоре.</summary>
        public string Subheader => string.Join(" · ", new[]
        {
            DateOnly(Source.CreatedAt),
            Source.Author,
            Source.Number > 0 && Source.Number != Source.DisplayNumber ? $"заведена как {Source.Number}" : "",
        }.Where(s => s.Length > 0));

        private static string DateOnly(string iso) =>
            iso.Length >= 10 ? iso[..10] : iso;
    }

    /// <param name="selectTableId">Какой документ раскрыть сразу. Нужен поиску: он находит
    /// КОНКРЕТНЫЙ документ, а у файла их бывает несколько, и открыть первый попавшийся значило бы
    /// показать не то, что нашлось.</param>
    /// <param name="focusCode">Код настройки, из-за которого документ нашёлся. Таблица подматывается
    /// к этой строке и выделяет её: иначе человек, искавший «P0-10», получает полсотни строк и ищет
    /// нужную глазами заново.</param>
    /// <param name="forSubtypeId">Подтип шкафа, ОТ КОТОРОГО открыли окно, — когда сюда пришли с
    /// карточки прошивки. Каждая заведённая здесь свободная таблица сразу привязывается к нему:
    /// шкаф в этот момент известен, и спрашивать его отдельным окном значит заставить человека
    /// повторить то, что он только что сделал кнопкой (тикет от 18.11.2026 про параметры ПЧ).</param>
    /// <param name="startImport">Сразу открыть выбор текстового файла. С карточки прошивки нажимают
    /// «Добавить параметры из файла…» — показывать после этого пустой список и ещё одну кнопку с тем
    /// же названием незачем.</param>
    public ParamTableWindow(AppServices services, IAppHost host, string diskPath, string filename, string fileLabel,
        int? selectTableId = null, string? focusCode = null, int? forSubtypeId = null, bool startImport = false)
    {
        InitializeComponent();
        _services = services;
        _host = host;
        _diskPath = diskPath;
        _filename = filename;
        _standalone = diskPath.Trim().Length == 0 && filename.Trim().Length == 0;
        _forSubtypeId = forSubtypeId;
        MakeEditPencil();

        FileLabel.Text = _standalone
            ? "Свободные таблицы — не привязаны к файлу параметров"
            : "Файл параметров: " + fileLabel;
        if (_standalone)
        {
            // У свободной таблицы привязку выводить НЕ ИЗ ЧЕГО (файла нет), поэтому она живёт своим
            // полем документа и правится здесь же — кнопкой «Свойства…», вместе с производителем.
            // Кнопка «Подтипы…» рядом не нужна и даже вредна: она правит подтипы ФАЙЛА параметров,
            // то есть другой записи, которой у свободной таблицы не существует.
            //
            // Раньше строка привязки у свободных таблиц была скрыта вовсе — «показывать нечего». Из
            // этого и выросла жалоба: указать, к каким шкафам относится таблица, было негде, и
            // найти её там, где ищут, не получалось.
            SubtypesBtn.Visibility = Visibility.Collapsed;
            PropsBtn.Visibility = Visibility.Visible;
            ImportBtn.Content = "Из файла…";
            NewBtn.Visibility = Visibility.Visible;
        }
        // Сколько колонок задано в XAML — до них своих столбцов не бывает, и при перестроении
        // трогать их нельзя. Считаем один раз здесь, а не числом в коде: добавится встроенный
        // столбец — и число молча разошлось бы с разметкой.
        _builtInColumns = RowsGrid.Columns.Count;
        var canEdit = ParamTableEditing.CanEdit(_services.Cfg.CurrentRole());
        NewBtn.IsEnabled = canEdit;
        EditBtn.IsEnabled = canEdit;
        RenameBtn.IsEnabled = canEdit;
        DeleteBtn.IsEnabled = canEdit;
        ImportBtn.IsEnabled = canEdit;
        ColumnsBtn.IsEnabled = canEdit;
        if (!canEdit)
        {
            var hint = "Правка таблицы — у программиста и администратора. Здесь можно смотреть и отбирать строки по аппарату.";
            EditBtn.ToolTip = hint;
            ImportBtn.ToolTip = hint;
        }

        // Отбор по назначению (наладка/сервис). Данные пишутся и ездят в конфиге с 1.75, показ
        // обкатывался в бете и выпущен в 2.2.
        PurposeCombo.Visibility = Visibility.Visible;
        PurposeCombo.ItemsSource = ParamPurposes.Options();
        PurposeCombo.SelectedIndex = 0;

        _focusCode = (focusCode ?? "").Trim();
        LoadDocuments(selectTableId);
        ShowBinding();

        // Пришли с карточки прошивки по кнопке «из файла» — сразу и спрашиваем файл. Loaded, а не
        // прямо здесь: модальный выбор файла из конструктора окна открылся бы раньше самого окна.
        if (startImport)
            Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => Import_Click(this, new RoutedEventArgs())));
    }

    private ParamTable? Current => DocumentCombo.SelectedItem as ParamTable;

    private void LoadDocuments(int? selectId)
    {
        var documents = _standalone
            ? _services.Db.GetStandaloneParamTables()
            : _services.Db.GetParamTablesForFile(_diskPath, _filename);
        DocumentCombo.ItemsSource = documents;
        if (documents.Count == 0)
        {
            DocumentCombo.SelectedIndex = -1;
            ShowEmpty();
            return;
        }

        DocumentCombo.SelectedItem = documents.FirstOrDefault(d => d.Id == selectId) ?? documents[0];
    }

    private void ShowEmpty()
    {
        _rows.Clear();
        RefreshExportButtons();
        RevisionsList.ItemsSource = null;
        RowsGrid.ItemsSource = null;
        ApplicabilityCombo.ItemsSource = null;
        ShowTags();
        ReasonText.Text = _standalone
            ? "Свободных таблиц пока нет."
            : "У этого файла параметров таблицы ещё нет.";
        RevisionReasonBtn.Visibility = Visibility.Collapsed;
        AuthorText.Text = ParamTableEditing.CanEdit(_services.Cfg.CurrentRole())
            ? (_standalone
                ? "«Новая таблица…» заведёт пустую — строки набиваются руками. «Из файла…» разберёт накопленный txt."
                : "«Новый документ из файла…» разберёт накопленный txt в таблицу — с предпросмотром и правкой до сохранения.")
            : "Завести её может программист или администратор.";
        SummaryText.Text = "";
    }

    private void Document_Changed(object sender, SelectionChangedEventArgs e)
    {
        // WPF поднимает SelectionChanged ПОСРЕДИ InitializeComponent — раньше, чем присвоены поля
        // окна (тот же случай, что у Purpose_Changed ниже).
        if (!IsInitialized) return;
        LoadRevisions();
        ShowTags();
        // Привязка к шкафам у свободной таблицы — СВОЯ у каждого документа, а не общая для окна:
        // переключились на другой документ — и показывать надо его привязку, а не прежнюю.
        ShowBinding();
    }

    private void LoadRevisions()
    {
        if (Current?.Id is not int tableId)
        {
            ShowEmpty();
            return;
        }

        // Список ревизий — через ParamTableNumbering: номер показа считается по времени заведения,
        // а не берётся из чужой базы, иначе после обмена конфигом в списке бывают две «третьих».
        _revisions = ParamTableNumbering.LiveRevisions(_services.Db, tableId);
        RevisionsList.ItemsSource = _revisions.Select(r => new RevisionVm { Source = r }).ToList();
        if (_revisions.Count > 0) RevisionsList.SelectedIndex = 0;
        else ShowEmpty();
    }

    private void Revision_Changed(object sender, SelectionChangedEventArgs e)
    {
        RefreshExportButtons();
        if (RevisionsList.SelectedItem is not RevisionVm selected || selected.Source.Id is not int revisionId)
            return;

        _rows = _services.Db.GetParamTableRows(revisionId);

        // Сравниваем с ревизией, идущей СЛЕДОМ в списке, а не с самой свежей: список отсортирован от
        // новых к старым, поэтому «предыдущая» — это соседняя снизу. Смотрят обычно не последнюю
        // ревизию, а ту, по которой шкаф настраивали, и «что изменилось» ей нужно своё.
        var at = RevisionsList.SelectedIndex;
        var previous = at >= 0 && at + 1 < _revisions.Count ? _revisions[at + 1] : null;
        var before = previous?.Id is int previousId ? _services.Db.GetParamTableRows(previousId) : null;
        _diff = previous is null ? null : ParamTableDiff.Compare(before, _rows);

        ReasonText.Text = selected.Source.Reason.Length > 0
            ? "Зачем: " + selected.Source.Reason
            : "Зачем правили — не записано.";
        RevisionReasonBtn.Visibility = selected.Source.Reason.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AuthorText.Text = string.Join(" · ", new[]
        {
            "Ревизия " + ParamTableNumbering.Label(selected.Source),
            selected.Source.CreatedAt,
            selected.Source.Author.Length > 0 ? "автор: " + selected.Source.Author : "",
        }.Where(s => s.Length > 0));

        SummaryText.Text = previous is null
            ? selected.Source.Summary.Length > 0 ? selected.Source.Summary : "Первая редакция документа — сравнивать не с чем."
            : $"Изменения относительно ревизии {previous.DisplayNumber}. " + ParamTableDiff.Describe(_diff!);

        var applicabilities = ParamTableEditing.Applicabilities(_rows);
        var wanted = ApplicabilityCombo.SelectedItem as string;
        ApplicabilityCombo.ItemsSource = applicabilities;
        ApplicabilityCombo.SelectedItem = applicabilities.Contains(wanted ?? "") ? wanted : applicabilities[0];

        ShowRows();
    }

    private void RevisionReason_Click(object sender, RoutedEventArgs e)
    {
        if (RevisionsList.SelectedItem is not RevisionVm selected || string.IsNullOrWhiteSpace(selected.Source.Reason)) return;
        var text = new TextBox
        {
            Text = selected.Source.Reason,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(12),
        };
        new Window { Owner = this, Title = "История и пояснения", Width = 680, Height = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = text }.ShowDialog();
    }

    private void Applicability_Changed(object sender, SelectionChangedEventArgs e) => ShowRows();

    private void Purpose_Changed(object sender, SelectionChangedEventArgs e)
    {
        // WPF поднимает SelectionChanged ПОСРЕДИ InitializeComponent — раньше, чем присвоены поля
        // окна. Без этой проверки первый же показ таблицы падал бы на ещё пустом _services.
        if (!IsInitialized) return;
        ShowRows();
    }

    private void ShowRows()
    {
        if (RowsGrid is null) return;

        var shown = ParamTableEditing.FilterByApplicability(_rows, ApplicabilityCombo.SelectedItem as string);
        // Второй отбор — по назначению. В рабочей версии список скрыт и ничего не выбрано, а
        // ParamPurposes.Filter без выбора отдаёт всё как есть: отдельной развилки здесь не нужно.
        var purposeOption = PurposeCombo?.SelectedItem as string;
        shown = ParamPurposes.Filter(shown, purposeOption);
        var ordered = ParamTableEditing.Ordered(shown, _services.Db.GetParamGroupOrder());
        ShowPurposeHint(purposeOption);
        ShowOwnColumns();

        // Применимость и условие — не поля строки, а ПОДЗАГОЛОВКИ блока: так они записаны в
        // исходном txt, так их и показываем. Раскладка по блокам идёт по порядку показа, поэтому
        // считается здесь, а не в разметке (правило под тестами — ParamTableView.Blocks).
        var blocks = ParamTableView.Blocks(ordered);

        var shownRows = ordered.Select((row, at) =>
        {
            var change = _diff?.KindOf(row)?.ToString() ?? "";
            var extra = ParamRowExtra.Parse(row.Extra);

            return new RowVm
            {
                Extras = _ownColumns.Select(c => extra.TryGetValue(c.Key, out var value) ? value : "").ToList(),
                GroupName = row.GroupName,
                Block = blocks[at],
                Code = row.Code,
                Title = row.Title,
                Description = row.Description,
                ValueDisplay = row.Kind == ParamRowKind.Note ? "" : row.ValueDisplay,
                Factory = row.Factory,
                IsNote = row.Kind == ParamRowKind.Note,
                PurposeLabel = ParamPurposes.Label(row.Purpose),
                Change = change,
                ChangeMark = change switch
                {
                    nameof(ParamTableDiff.ChangeKind.Added) => "новая",
                    nameof(ParamTableDiff.ChangeKind.ValueChanged) => "значение",
                    nameof(ParamTableDiff.ChangeKind.ExtraChanged) => "свой столбец",
                    nameof(ParamTableDiff.ChangeKind.Edited) => "правка",
                    _ => "",
                },
            };
        }).ToList();

        // Встроенные колонки, которые показываются ПО ФАКТУ СОДЕРЖИМОГО. Приём не новый — так же
        // ведут себя свои столбцы документа (ShowOwnColumns ниже); здесь он просто распространён на
        // встроенные. Гасим Visibility, а не удаляем колонку: удаление сбило бы счёт _builtInColumns,
        // по которому ShowOwnColumns отличает свои столбцы от встроенных.
        FactoryColumn.Visibility = ParamTableView.NeedsFactory(ordered) ? Visibility.Visible : Visibility.Collapsed;
        // Колонка назначения — ПО ФАКТУ РАЗМЕТКИ: у накопленных таблиц она пустая, и пустой
        // столбец отнимал бы ширину у названия параметра.
        PurposeColumn.Visibility = ordered.Any(r => ParamPurposes.Label(r.Purpose).Length > 0)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ChangeColumn.Visibility = ParamTableView.NeedsChange(_diff, ordered) ? Visibility.Visible : Visibility.Collapsed;

        // Разделы таблицы — группировкой представления, а не своими строками-врезками в списке:
        // врезка была бы обычной строкой, и её пришлось бы прятать от отбора, от подсветки
        // изменений и от выделения. Порядок разделов при этом остаётся тем, в котором строки
        // пришли (см. ParamTableEditing.Ordered) — своих SortDescriptions у представления нет.
        //
        // ⚠️ Уровней два, и порядок здесь тот же, что у GroupStyle в разметке: раздел, потом блок
        // применимости внутри него. Переставишь местами — полосы поменяются ролями.
        var view = new ListCollectionView(shownRows);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(RowVm.GroupName)));
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(RowVm.Block)));
        RowsGrid.ItemsSource = view;

        FocusFoundRow(shownRows);
    }

    /// <summary>Сказать, сколько строк документа ещё не размечено. Молчать об этом нельзя:
    /// человек, выбравший «для сервиса» и увидевший почти всю таблицу, решит, что отбор сломан, —
    /// а на деле неразмеченные строки показываются намеренно, чтобы на объекте ничего не пропало.</summary>
    private void ShowPurposeHint(string? option)
    {
        if (PurposeHint is null) return;

        var unmarked = ParamPurposes.Unmarked(_rows);
        var show = ParamPurposes.TokenOf(option).Length > 0 && unmarked > 0;
        PurposeHint.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PurposeHint.Text = show ? $"без разметки: {unmarked} — показаны тоже" : "";
    }

    /// <summary>Подмотать таблицу к строке, из-за которой документ нашёлся поиском, и выделить её.
    /// Ровно один раз: дальше человек крутит таблицу сам.</summary>
    private void FocusFoundRow(List<RowVm> shown)
    {
        if (_focusCode.Length == 0) return;

        var found = shown.FirstOrDefault(r => string.Equals(r.Code, _focusCode, System.StringComparison.OrdinalIgnoreCase));
        _focusCode = "";
        if (found is null) return;

        RowsGrid.SelectedItem = found;
        // Через Dispatcher: строки ещё не построены (группировка отключает виртуализацию не сразу),
        // и ScrollIntoView прямо здесь промахивается на первый экран.
        Dispatcher.BeginInvoke(new System.Action(() => RowsGrid.ScrollIntoView(found)),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    // ── Привязка к типам и подтипам шкафов ───────────────────────────────────────────────────

    /// <summary>Показать, к каким шкафам относится документ. Привязка ВЫВОДИТСЯ из записей файла
    /// параметров (см. Core/Services/ParamTableBinding.cs) — своей у документа нет и быть не
    /// должно.</summary>
    private void ShowBinding()
    {
        var canEdit = ParamTableEditing.CanEdit(_services.Cfg.CurrentRole());

        // СВОБОДНАЯ ТАБЛИЦА — привязка её собственная, из поля документа, а не из записей файла
        // (см. ParamTableBinding.Of). Пока документа не выбрано, показывать нечего: привязка живёт
        // у документа, а не у окна.
        if (_standalone)
        {
            _binding = Current is null
                ? new ParamTableBinding.Result(new(), null)
                : new ParamTableBinding.Result(ParamTableBinding.Own(_services.Db, Current), null);

            BindingLabel.Visibility = Current is null ? Visibility.Collapsed : Visibility.Visible;
            BindingLabel.Text = _binding.Links.Count == 0
                ? "Шкафы не указаны — «Свойства…»"
                : _binding.Describe();
            // ⚠️ SetResourceReference, а не FindResource: присвоенная кисть перестала бы меняться
            // со сменой темы.
            BindingLabel.SetResourceReference(ForegroundProperty,
                _binding.Links.Count == 0 ? "WarningBrush" : "TextBrush");
            BindingLabel.ToolTip = _binding.Links.Count == 0
                ? "К каким шкафам относится таблица, не указано — поиском по типу шкафа она не найдётся. Укажите в «Свойствах…»"
                : _binding.Describe();

            PropsBtn.IsEnabled = Current is not null && canEdit;
            return;
        }

        _binding = ParamTableBinding.For(_services.Db, _diskPath, _filename,
            _services.Hierarchy, _services.Cfg.RootPath());

        BindingLabel.Text = _binding.Describe();
        // Непривязанный документ — не мелочь: наладчик не поймёт, к какому шкафу таблица. Поэтому
        // строка не просто «пустая», а помечена цветом предупреждения.
        //
        // ⚠️ SetResourceReference, а не FindResource: присвоенная кисть перестала бы меняться со
        // сменой темы — ровно то, от чего в этом коде и уходят к DynamicResource.
        BindingLabel.SetResourceReference(ForegroundProperty,
            _binding.Links.Count == 0 ? "WarningBrush" : "TextBrush");
        BindingLabel.ToolTip = _binding.Links.Count == 0
            ? "Файл параметров в базе не значится: он есть на диске, но программа не знает, к какому шкафу он относится. «Подтипы…» это исправит."
            : _binding.Describe();

        SubtypesBtn.IsEnabled = canEdit;
    }

    private void ShowTags()
    {
        var tags = TagString.Parse(Current?.Tags);
        TagsBtn.IsEnabled = Current is not null && ParamTableEditing.CanEdit(_services.Cfg.CurrentRole());
        TagsLabel.Text = Current is null
            ? ""
            : tags.Count == 0 ? "Тегов нет — по словам этот документ не найдётся"
                              : "Теги: " + string.Join(", ", tags);
    }

    private void Subtypes_Click(object sender, RoutedEventArgs e)
    {
        var primary = _binding.Primary;
        if (primary is null)
        {
            primary = RegisterFile();
            if (primary is null) return;
        }

        var dialog = new EditParamSubtypesDialog(_services, primary, _filename) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        var result = dialog.Result;
        if (result is not null)
        {
            if (result.Warnings.Count > 0)
                AppMessageBox.Show(string.Join("\n", result.Warnings), "Подтипы",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            var parts = new List<string>();
            if (result.Added.Count > 0) parts.Add("добавлено: " + string.Join(", ", result.Added));
            if (result.Removed.Count > 0) parts.Add("убрано: " + string.Join(", ", result.Removed));
            if (parts.Count > 0) Announce($"Подтипы файла {_filename} — {string.Join("; ", parts)}");
        }

        ShowBinding();
    }

    /// <summary>Завести запись файла параметров для документа, у которого её нет.
    ///
    /// Такое бывает: файл на диске лежит, а в базе не значится — запись удалили, либо документ
    /// приехал с машины, где диск смонтирован иначе. Пока записи нет, привязывать нечего: подтипы
    /// живут именно на ней (см. ParamTableBinding). Спрашиваем ОСНОВНОЙ подтип — тот, в чьей папке
    /// файл считается лежащим, — и заводим запись; остальные подтипы добавляются потом обычным
    /// окном, вместе с ярлыками в их папках.</summary>
    private ParamFile? RegisterFile()
    {
        if (Current is null)
        {
            AppMessageBox.Show("Сначала заведите документ — привязывать пока нечего.", "Подтипы",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }

        var candidates = ParamTableBinding.Candidates(_services.Db);
        if (candidates.Count == 0)
        {
            AppMessageBox.Show("В справочнике нет ни одного подтипа шкафа — заводить привязку не к чему.",
                "Подтипы", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        var answer = AppMessageBox.Show(
            $"Файл «{_filename}» в базе не значится — программа не знает, к какому шкафу он относится.\n\n"
            + "Завести для него запись? Сам файл на диске не тронется: он уже там, копировать нечего.",
            "Подтипы", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return null;

        var options = candidates
            .OrderBy(c => c.GroupName, System.StringComparer.CurrentCulture)
            .ThenBy(c => c.Display, System.StringComparer.CurrentCulture)
            .Select(c => new PickOptionDialog.Option(c.Id, c.FullDisplay))
            .ToList();
        var pick = PickOptionDialog.Pick(this, "Основной подтип",
            "В папке какого подтипа лежит этот файл параметров:", options, options[0].Id);
        if (pick is not int subtypeId) return null;

        var file = ParamTableBinding.Register(_services.Db, Current, subtypeId);
        Announce($"Файл параметров {_filename} заведён в базе");
        ShowBinding();
        return file;
    }

    /// <summary>Свойства свободной таблицы — производитель ПЧ/УПП и подтипы шкафов.
    ///
    /// Жалоба Ильи: «загружаю из файла таблицу ПЧ/УПП, но не могу указать производителя и к какому
    /// типу шкафов привязать». Поле производителя у документа было всегда, но заполнялось только
    /// копией из записи файла параметров — у свободной таблицы файла нет, и спросить его было негде.
    ///
    /// Новой ревизии это НЕ заводит: ревизия — снимок значений, а здесь правится шапка.</summary>
    private void Props_Click(object sender, RoutedEventArgs e) => EditProps(Current);

    /// <summary>Спросить свойства у указанной таблицы и записать их. Отдельным методом, потому что
    /// зовут его из трёх мест: кнопка «Свойства…» и оба способа завести таблицу — пустую и из
    /// файла. Спрашивать СРАЗУ ПРИ ЗАВЕДЕНИИ важно: шапка, которую предложат заполнить потом,
    /// остаётся пустой навсегда — именно так производитель и не заполнялся.</summary>
    private void EditProps(ParamTable? table)
    {
        if (table?.Id is not int tableId) return;
        if (!ParamTableEditing.CanEdit(_services.Cfg.CurrentRole())) return;

        var dialog = new ParamTablePropsDialog(_services.Db, table.Name, table.Manufacturer,
            ParamTableBinding.ParseIds(table.SubtypeIds)) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        var subtypes = ParamTableBinding.FormatIds(dialog.ResultSubtypeIds);
        if (dialog.ResultManufacturer != table.Manufacturer)
            _services.Db.UpdateParamTable(tableId, table.Name, dialog.ResultManufacturer);
        if (subtypes != table.SubtypeIds)
            _services.Db.UpdateParamTableSubtypes(tableId, subtypes);

        LoadDocuments(tableId);
        ShowBinding();

        var parts = new List<string>();
        if (dialog.ResultManufacturer.Length > 0) parts.Add("производитель: " + dialog.ResultManufacturer);
        parts.Add(_binding.Links.Count == 0
            ? "шкафы не указаны"
            : "шкафы: " + string.Join(", ", _binding.Links.Select(l => l.Display)));
        Announce($"Свойства таблицы «{table.Name}» — {string.Join("; ", parts)}");
    }

    private void Tags_Click(object sender, RoutedEventArgs e)
    {
        if (Current?.Id is not int tableId) return;

        var dialog = new EditParamTagsDialog(_services.Db, Current.Tags, Current.Name, "Документ") { Owner = this };
        if (dialog.ShowDialog() != true) return;

        _services.Db.UpdateParamTableTags(tableId, dialog.ResultTags);
        var at = DocumentCombo.SelectedIndex;
        LoadDocuments(tableId);
        if (at >= 0 && DocumentCombo.Items.Count > at && DocumentCombo.SelectedIndex < 0)
            DocumentCombo.SelectedIndex = at;
        Announce($"Теги документа «{Current?.Name}» изменены");
    }

    private void Description_Click(object sender, RoutedEventArgs e)
    {
        if (RowsGrid.SelectedItem is not RowVm row) return;
        new ParamDescriptionDialog($"{row.Code} {row.Title}".Trim(), row.Description, true) { Owner = this }.ShowDialog();
    }

    /// <summary>Свои столбцы документа — колонками справа от встроенных, заново под каждую
    /// показанную ревизию.
    ///
    /// Заново, а не один раз при открытии, потому что набор зависит от РЕВИЗИИ: снятый столбец,
    /// по которому в этой редакции осталось содержимое, показывать надо (иначе человек увидит
    /// меньше, чем в редакции записано, и не узнает об этом), а в редакции, где его не заполняли, —
    /// не надо. Правило считает ParamTableColumnEditing.Visible, оно под тестами.</summary>
    private void ShowOwnColumns()
    {
        var all = Current?.Id is int tableId
            ? _services.Db.AllParamTableColumnsIncludingDeleted(tableId)
            : new List<ParamTableColumn>();
        _ownColumns = ParamTableColumnEditing.Visible(all, _rows);

        while (RowsGrid.Columns.Count > _builtInColumns)
            RowsGrid.Columns.RemoveAt(RowsGrid.Columns.Count - 1);

        var cellStyle = (Style)FindResource("DataGridCellText");
        for (var i = 0; i < _ownColumns.Count; i++)
            RowsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = _ownColumns[i].Title,
                Binding = new System.Windows.Data.Binding($"Extras[{i}]"),
                Width = new DataGridLength(1, DataGridLengthUnitType.Star),
                MinWidth = 110,
                ElementStyle = cellStyle,
            });
    }

    // ── Действия ─────────────────────────────────────────────────────────────────────────────

    private void RefreshExportButtons()
    {
        var canExport = ParamTableExport.CanExport(Current, (RevisionsList.SelectedItem as RevisionVm)?.Source);
        ProtocolBtn.IsEnabled = canExport;
        ExportCsvBtn.IsEnabled = canExport;
        ExportTxtBtn.IsEnabled = canExport;
    }

    private void ToProtocol_Click(object sender, RoutedEventArgs e) => Export(ParamTableExportFormat.Txt, toProtocol: true);
    private void ExportCsv_Click(object sender, RoutedEventArgs e) => Export(ParamTableExportFormat.Csv);
    private void ExportTxt_Click(object sender, RoutedEventArgs e) => Export(ParamTableExportFormat.Txt);

    private void Export(ParamTableExportFormat format, bool toProtocol = false)
    {
        var revision = (RevisionsList.SelectedItem as RevisionVm)?.Source;
        if (!ParamTableExport.CanExport(Current, revision)) return;

        var folder = toProtocol ? _services.Cfg.Get("inspection_folder") : "";
        if (string.IsNullOrWhiteSpace(folder))
        {
            var picker = new Microsoft.Win32.OpenFolderDialog
            {
                Title = toProtocol ? "Выберите папку осмотра" : "Куда выгрузить таблицу параметров",
            };
            if (picker.ShowDialog() != true) return;
            folder = picker.FolderName;
            if (toProtocol) _services.Cfg.SetInspectionFolder(folder);
        }

        try
        {
            // Выгружаем всю ВЫБРАННУЮ ревизию, включая свои столбцы: отбор на экране не должен
            // незаметно превращать протокол в неполную копию задания на настройку.
            var path = ParamTableExport.WriteRevision(folder, _services.Db, Current!.Id!.Value, revision!.Id, format);
            FlashNote.Show(this, $"Таблица выгружена: {path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            AppMessageBox.Show($"Не удалось выгрузить таблицу:\n{ex.Message}",
                "Таблица параметров", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Пустая таблица с нуля. Тот же редактор, что и у правки существующей, только список
    /// строк пустой: заводить ради этого отдельное окно незачем, а расхождение двух окон в том, как
    /// выглядит и проверяется строка, человек заметил бы сразу.</summary>
    private void New_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ParamTableEditorDialog(_services.Db.GetParamGroups(),
            new List<ParamTableColumn>(), "Новая таблица", new List<ParamTableRow>()) { Owner = this };
        // Окно правки говорит про «новую ревизию прежнего документа» — здесь прежнего нет, и
        // оставить тот текст значило бы соврать на первом же экране.
        dialog.Title = "Новая таблица параметров";
        dialog.Intro.Text = "Пустая таблица: строки добавляются кнопкой ниже. Документ уедет к коллегам общим конфигом, "
                            + "так что название стоит писать так, чтобы его понял не только автор.";
        dialog.NameInput.Text = "";
        if (dialog.ShowDialog() != true) return;

        var (tableId, _) = ParamTableEditing.CreateFromImport(_services.Db, new ParamTable
        {
            DiskPath = "",
            Filename = "",
            Name = dialog.ResultName,
            Manufacturer = "",
        }, dialog.ResultRows, dialog.ResultReason, _services.CurrentUserName);

        LoadDocuments(tableId);
        Announce($"Заведена таблица параметров «{dialog.ResultName}»: строк {dialog.ResultRows.Count}");
        AskPropsOnCreate(tableId);
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выбрать текстовый файл параметров",
            Filter = "Текстовые файлы (*.txt)|*.txt|Все файлы|*.*",
        };
        if (picker.ShowDialog() != true) return;

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(picker.FileName);
        }
        catch (IOException ex)
        {
            AppMessageBox.Show("Не удалось прочитать файл: " + ex.Message, "Таблица параметров",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dialog = new ParamTableEditorDialog(_services.Db.GetParamGroups(), bytes,
            Path.GetFileName(picker.FileName)) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        var (tableId, _) = ParamTableEditing.CreateFromImport(_services.Db, new ParamTable
        {
            DiskPath = _diskPath,
            Filename = _filename,
            Name = dialog.ResultName,
            // Производитель наследуется от уже открытого документа ТОЛЬКО при файле: там он и
            // берётся от файла, общего для всех его документов. У свободной таблицы наследовать
            // нечего — её производителя спрашивают сразу после заведения (AskPropsOnCreate), а
            // подставить сюда чужой значило бы записать за человека не глядя.
            Manufacturer = _standalone ? "" : Current?.Manufacturer ?? "",
        }, dialog.ResultRows, dialog.ResultReason, _services.CurrentUserName);

        LoadDocuments(tableId);
        Announce($"Заведена таблица параметров «{dialog.ResultName}»: строк {dialog.ResultRows.Count}");
        AskPropsOnCreate(tableId);
    }

    /// <summary>Спросить шапку у только что заведённой СВОБОДНОЙ таблицы — производителя и шкафы.
    ///
    /// Сразу после заведения, а не «когда-нибудь потом из кнопки»: именно так эти поля и оставались
    /// пустыми. У таблицы при файле не спрашивается вовсе — там и производитель, и шкафы берутся от
    /// самого файла.</summary>
    private void AskPropsOnCreate(int tableId)
    {
        if (!_standalone) return;
        var table = _services.Db.GetParamTable(tableId);
        // Шкаф, с карточки которого пришли, проставляется САМ и до вопроса про шапку: он уже
        // известен, а незаполненная привязка — это ровно то, из-за чего таблицу потом не находят
        // там, где ищут. Остальное (производитель, прочие шкафы) по-прежнему спрашиваем.
        if (SubtypeParams.BindTo(_services.Db, table, _forSubtypeId))
            Announce("Таблица привязана к шкафу, с прошивки которого её завели");
        EditProps(table);
    }

    /// <summary>«Править…» показывается карандашом, а не подписью.
    ///
    /// Тикет: «в интерфейсе параметров добавить иконку карандаша для возможности редактирования».
    /// Ряд из четырёх кнопок с длинными подписями занимал всю ширину под таблицей, а нажимают из
    /// него чаще всего одну. Подпись не выбрасывается, а уезжает в подсказку и в имя для экранного
    /// диктора: кнопка без текста обязана остаться понятной тому, кто её не видит.</summary>
    private void MakeEditPencil()
    {
        if (TryFindResource("Icon.Edit") is not Geometry pencil) return;

        var tip = EditBtn.ToolTip as string ?? "Править таблицу";
        EditBtn.Content = new System.Windows.Shapes.Path
        {
            Data = pencil,
            Stroke = (Brush)FindResource("TextBrush"),
            StrokeThickness = 1.6,
            Stretch = Stretch.Uniform,
            Width = 16,
            Height = 16,
        };
        EditBtn.Style = (Style)FindResource("IconButton");
        // Ширину задаём ПОСЛЕ стиля: IconButton ставит свою, и присвоение до него просто затёрлось бы.
        EditBtn.Width = 36;
        EditBtn.ToolTip = "Править таблицу. " + tip;
        System.Windows.Automation.AutomationProperties.SetName(EditBtn, "Править таблицу");
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (Current?.Id is not int tableId) return;

        var dialog = new ParamTableEditorDialog(_services.Db.GetParamGroups(),
            _services.Db.GetParamTableColumns(tableId), Current.Name, _rows) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        if (!string.Equals(dialog.ResultName, Current.Name, System.StringComparison.Ordinal))
            _services.Db.UpdateParamTable(tableId, dialog.ResultName, Current.Manufacturer);

        var (_, diff) = ParamTableEditing.SaveRevision(_services.Db, tableId, dialog.ResultRows,
            dialog.ResultReason, _services.CurrentUserName);

        LoadDocuments(tableId);
        Announce(diff.Any
            ? $"Новая ревизия таблицы «{dialog.ResultName}»: " + ParamTableDiff.Describe(diff)
            : $"Новая ревизия таблицы «{dialog.ResultName}» — строки не изменились");
    }

    private void Columns_Click(object sender, RoutedEventArgs e)
    {
        if (Current?.Id is not int tableId) return;

        var dialog = new ParamTableColumnsDialog(_services.Db, tableId, Current.Name) { Owner = this };
        dialog.ShowDialog();
        // Правки в том окне записываются сразу, поэтому смотрим на его Changed, а не на
        // DialogResult: окно закрывают и крестиком тоже.
        if (!dialog.Changed) return;

        var at = RevisionsList.SelectedIndex;
        LoadRevisions();
        if (at >= 0 && at < _revisions.Count) RevisionsList.SelectedIndex = at;

        // Свои столбцы встают ПОСЛЕДНИМИ, а встроенных девять — на обычном экране только что
        // заведённый столбец оказывается за правым краем, и выглядит это как «кнопка ничего не
        // сделала». Подматываем таблицу к нему один раз, сразу после действия человека: дальше он
        // крутит её сам, и лезть в это уже нельзя.
        if (RowsGrid.Items.Count > 0 && RowsGrid.Columns.Count > _builtInColumns)
            RowsGrid.ScrollIntoView(RowsGrid.Items[0], RowsGrid.Columns[^1]);

        Announce($"Поправлены свои столбцы документа «{Current.Name}»");
    }

    private void EditReason_Click(object sender, RoutedEventArgs e)
    {
        if (RevisionsList.SelectedItem is not RevisionVm selected || selected.Source.Id is not int revisionId) return;

        var text = TextPromptDialog.Prompt(this, "Зачем правили",
            $"Ревизия {selected.Source.DisplayNumber} — одна строка о том, зачем её завели:", selected.Source.Reason);
        if (text is null) return;

        // Правится ТОЛЬКО «зачем». Строки ревизии — снимок: переписать их задним числом значит
        // рассказать про прошлое неправду.
        _services.Db.UpdateParamTableRevisionReason(revisionId, text);
        var at = RevisionsList.SelectedIndex;
        LoadRevisions();
        if (at >= 0 && at < _revisions.Count) RevisionsList.SelectedIndex = at;
        Announce("Поправлено «зачем» у ревизии " + selected.Source.DisplayNumber);
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Current?.Id is not int tableId) return;
        var name = Current.Name;

        var answer = AppMessageBox.Show(
            $"Убрать таблицу «{name}» вместе со всеми её ревизиями?\n\n"
            + "Файл параметров на диске останется как есть — убирается только документ программы.",
            "Таблица параметров", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        _services.Db.TombstoneParamTable(tableId);
        LoadDocuments(null);
        Announce($"Таблица параметров «{name}» убрана");
    }

    /// <summary>Сказать вслух и подтолкнуть отправку конфига. Второе обязательно: документ живёт в
    /// общем конфиге, и без толчка правка ждала бы ближайшей плановой отправки — то есть у коллеги
    /// на объекте её сегодня не было бы.</summary>
    private void Announce(string message)
    {
        _host.ShowStatus(message, category: NotificationCategory.FirmwareCatalogChanged);
        _host.PushCatalogChange(message, category: NotificationCategory.FirmwareCatalogChanged);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
