using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

/// <summary>
/// Страница «База знаний» — общая вики предприятия.
///
/// Статьи лежат файлами Markdown на общем диске (<c>Конфиг\База знаний</c>), подпапки — разделы.
/// Пишутся и правятся прямо здесь: лазить в папку руками человек не обязан (решение владельца от
/// 25.12.2026 — «редактор должен быть, не надо прямо в папке править»).
///
/// Самое важное в правке — не затереть чужое. Замков на общем диске нет, двое открывают статью
/// запросто, поэтому при открытии запоминается отметка файла, а при сохранении сверяется; разбор
/// этого живёт в <see cref="KnowledgeEditor"/> и покрыт тестами.
///
/// Страница не падает от недоступного диска: нет папки — пустой список и объяснение, что делать.
/// </summary>
public partial class KnowledgeView : UserControl
{
    private readonly AppServices _services;
    private readonly IAppHost _host;

    private IReadOnlyList<KnowledgeArticle> _all = Array.Empty<KnowledgeArticle>();
    private string? _folder;

    private KnowledgeArticle? _current;
    private bool _editing;

    /// <summary>Новая статья ещё не лежит на диске, и путь у неё появится только при сохранении.</summary>
    private bool _creating;

    /// <summary>Отметка файла на момент открытия в правку — ею проверяется, не поправил ли статью
    /// кто-то другой, пока она была открыта.</summary>
    private long _stamp;

    public KnowledgeView(AppServices services, IAppHost host)
    {
        _services = services;
        _host = host;
        InitializeComponent();
        Loaded += (_, _) => RefreshIfActive();
    }

    public void RefreshIfActive()
    {
        // Во время правки список не перечитываем: он сменил бы выделение под руками, а набранный
        // текст при этом никуда бы не делся — ровно та ситуация, в которой люди теряют работу.
        if (_editing) return;

        _folder = KnowledgeBase.FolderFor(_services.Cfg.RootPath(), _services.Cfg.KnowledgeFolder());
        _all = KnowledgeBase.List(_folder);
        Show(KnowledgeBase.Search(_all, SearchBox.Text));
    }

    private void Show(IReadOnlyList<KnowledgeArticle> articles)
    {
        ArticleTree.Items.Clear();

        foreach (var section in articles.GroupBy(a => a.Section))
        {
            // Статьи в корне папки показываются списком без заголовка раздела: лишний узел
            // «(без раздела)» заставлял бы раскрывать дерево ради одной статьи.
            if (section.Key.Length == 0)
            {
                foreach (var article in section) ArticleTree.Items.Add(Leaf(article));
                continue;
            }

            var node = new TreeViewItem { Header = section.Key, IsExpanded = true };
            foreach (var article in section) node.Items.Add(Leaf(article));
            ArticleTree.Items.Add(node);
        }

        CountText.Text = articles.Count == 0 ? "" : $"Статей: {articles.Count}";
        ShowEmptyNote(articles.Count);
        _current = null;
        UpdateButtons();
    }

    private static TreeViewItem Leaf(KnowledgeArticle article)
        => new() { Header = article.Title, Tag = article };

    private void ShowEmptyNote(int count)
    {
        if (count > 0)
        {
            EmptyNote.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyNote.Visibility = Visibility.Visible;
        ArticleViewer.Document = new FlowDocument();

        if (SearchBox.Text.Trim().Length > 0 && _all.Count > 0)
        {
            EmptyNote.Text = "Ничего не нашлось. Поиск идёт и по названию, и по тексту статьи.";
            return;
        }

        EmptyNote.Text = _folder is null
            ? "Общий диск не настроен, поэтому базу знаний взять неоткуда. Путь к диску задаётся в настройках."
            : "Статей пока нет. Нажмите «Новая статья» — она ляжет на общий диск и сразу станет видна всем.";
    }

    private void ArticleTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not TreeViewItem { Tag: KnowledgeArticle article })
        {
            _current = null;
            ArticleViewer.Document = new FlowDocument();
            UpdateButtons();
            return;
        }

        _current = article;
        EmptyNote.Visibility = Visibility.Collapsed;
        ArticleViewer.Document = Render(KnowledgeBase.Read(article.Path));
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        EditButton.IsEnabled = !_editing && _current is not null;
        DeleteButton.IsEnabled = !_editing && _current is not null;
        NewButton.IsEnabled = !_editing && _folder is not null;
        SaveButton.Visibility = _editing ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Visibility = _editing ? Visibility.Visible : Visibility.Collapsed;
        EditorPanel.Visibility = _editing ? Visibility.Visible : Visibility.Collapsed;
        ArticleViewer.Visibility = _editing ? Visibility.Collapsed : Visibility.Visible;
        ArticleTree.IsEnabled = !_editing;
        SearchBox.IsEnabled = !_editing;
    }

    // ── Правка ────────────────────────────────────────────────────────────────

    private void NewButton_Click(object sender, RoutedEventArgs e)
    {
        if (_folder is null)
        {
            AppMessageBox.Show("Общий диск не настроен, складывать статью некуда. Путь к диску задаётся в настройках.",
                "База знаний", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _creating = true;
        _editing = true;
        _stamp = 0;
        FillSections(_current?.Section ?? "");
        TitleBox.Text = "";
        TextBox.Text = "";
        EmptyNote.Visibility = Visibility.Collapsed;
        UpdateButtons();
        TitleBox.Focus();
    }

    private void EditButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;

        _creating = false;
        _editing = true;
        _stamp = KnowledgeEditor.Stamp(_current.Path);
        FillSections(_current.Section);
        TitleBox.Text = _current.Title;
        TextBox.Text = KnowledgeBase.Read(_current.Path);
        UpdateButtons();
        TextBox.Focus();
    }

    private void FillSections(string selected)
    {
        SectionBox.Items.Clear();
        SectionBox.Items.Add("");
        foreach (var section in KnowledgeEditor.Sections(_all)) SectionBox.Items.Add(section);
        SectionBox.Text = selected;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        _editing = false;
        _creating = false;
        UpdateButtons();
        RefreshIfActive();
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_folder is null) return;

        var title = TitleBox.Text.Trim();
        if (title.Length == 0)
        {
            AppMessageBox.Show("У статьи должно быть название — по нему её будут искать.",
                "База знаний", MessageBoxButton.OK, MessageBoxImage.Information);
            TitleBox.Focus();
            return;
        }

        var section = SectionBox.Text.Trim();
        var path = _current is not null && !_creating
            ? _current.Path
            : KnowledgeEditor.FreePath(KnowledgeEditor.PathFor(_folder, section, title));

        // Переименование и переезд в другой раздел — это новый файл: старый остаётся, пока человек
        // не удалит его сам. Молча переносить чужую статью по диску программа не станет.
        if (!_creating && _current is not null
            && (!string.Equals(_current.Title, title, StringComparison.Ordinal)
                || !string.Equals(_current.Section, section, StringComparison.CurrentCultureIgnoreCase)))
        {
            var answer = AppMessageBox.Show(
                "Название или раздел изменились. Статья будет сохранена как новая, старая останется на месте — удалить её можно отдельно.\n\nПродолжить?",
                "База знаний", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK) return;

            path = KnowledgeEditor.FreePath(KnowledgeEditor.PathFor(_folder, section, title));
            _stamp = 0;
        }

        var text = TextBox.Text;
        // Заголовок внутри файла — то, по чему статья потом называется в списке. Если человек его
        // не написал, ставим сами: иначе название из поля потеряется при первом же переименовании
        // файла.
        if (!text.TrimStart().StartsWith("#", StringComparison.Ordinal))
            text = "# " + title + Environment.NewLine + Environment.NewLine + text;

        var result = KnowledgeEditor.Save(path, text, _stamp);
        if (result.State == KnowledgeSaveState.Conflict)
        {
            var answer = AppMessageBox.Show(
                result.Problem + "\n\nСохранить ваш текст рядом, отдельной статьёй?",
                "База знаний", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.OK) return;

            result = KnowledgeEditor.SaveBeside(path, text, _services.CurrentUserName);
        }

        if (!result.Ok)
        {
            AppMessageBox.Show("Сохранить не удалось: " + result.Problem,
                "База знаний", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _editing = false;
        _creating = false;
        UpdateButtons();
        RefreshIfActive();
        Select(result.Path);
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;

        var answer = AppMessageBox.Show(
            $"Удалить статью «{_current.Title}»? Она пропадёт у всех.",
            "База знаний", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK) return;

        var result = KnowledgeEditor.Delete(_current.Path);
        if (!result.Ok)
        {
            AppMessageBox.Show("Удалить не удалось: " + result.Problem,
                "База знаний", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _current = null;
        ArticleViewer.Document = new FlowDocument();
        RefreshIfActive();
    }

    /// <summary>Выделить статью по пути — чтобы после сохранения человек видел то, что написал, а
    /// не пустой экран.</summary>
    private void Select(string path)
    {
        foreach (var item in ArticleTree.Items.OfType<TreeViewItem>())
        {
            if (item.Tag is KnowledgeArticle leaf && string.Equals(leaf.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                item.IsSelected = true;
                return;
            }

            foreach (var child in item.Items.OfType<TreeViewItem>())
            {
                if (child.Tag is KnowledgeArticle article && string.Equals(article.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    item.IsExpanded = true;
                    child.IsSelected = true;
                    return;
                }
            }
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        => Show(KnowledgeBase.Search(_all, SearchBox.Text));

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => RefreshIfActive();

    // ── Отрисовка ─────────────────────────────────────────────────────────────

    /// <summary>Собрать документ из разобранной статьи. Разбор живёт в Core и покрыт тестами
    /// (<see cref="MarkdownOutline"/>); здесь остаётся только вид.</summary>
    private static FlowDocument Render(string markdown)
    {
        var document = new FlowDocument
        {
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 14,
            PagePadding = new Thickness(0),
            TextAlignment = TextAlignment.Left,
        };
        document.SetResourceReference(FlowDocument.ForegroundProperty, "TextBrush");

        List? list = null;
        var numbered = false;

        foreach (var block in MarkdownOutline.Blocks(markdown))
        {
            if (block.Kind != MarkdownBlockKind.ListItem) { list = null; }

            switch (block.Kind)
            {
                case MarkdownBlockKind.Heading:
                    document.Blocks.Add(new Paragraph(new Run(block.Text))
                    {
                        FontSize = block.Level switch { 1 => 22, 2 => 18, 3 => 16, _ => 14 },
                        FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(0, block.Level == 1 ? 0 : 14, 0, 6),
                    });
                    break;

                case MarkdownBlockKind.ListItem:
                    if (list is null || numbered != block.Numbered)
                    {
                        numbered = block.Numbered;
                        list = new List
                        {
                            MarkerStyle = block.Numbered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                            Margin = new Thickness(block.Level * 18, 2, 0, 2),
                            Padding = new Thickness(18, 0, 0, 0),
                        };
                        document.Blocks.Add(list);
                    }
                    list.ListItems.Add(new ListItem(Line(block.Text)));
                    break;

                case MarkdownBlockKind.Code:
                    var code = new Paragraph(new Run(block.Text))
                    {
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 13,
                        Padding = new Thickness(10),
                        Margin = new Thickness(0, 6, 0, 10),
                    };
                    code.SetResourceReference(Paragraph.BackgroundProperty, "CardBrush");
                    document.Blocks.Add(code);
                    break;

                case MarkdownBlockKind.Quote:
                    var quote = Line(block.Text);
                    quote.Margin = new Thickness(14, 6, 0, 10);
                    quote.FontStyle = FontStyles.Italic;
                    quote.BorderThickness = new Thickness(3, 0, 0, 0);
                    quote.Padding = new Thickness(10, 0, 0, 0);
                    quote.SetResourceReference(Paragraph.BorderBrushProperty, "AccentBrush");
                    document.Blocks.Add(quote);
                    break;

                case MarkdownBlockKind.Rule:
                    var rule = new Paragraph { Margin = new Thickness(0, 10, 0, 10), BorderThickness = new Thickness(0, 1, 0, 0) };
                    rule.SetResourceReference(Paragraph.BorderBrushProperty, "CardBorderBrush");
                    document.Blocks.Add(rule);
                    break;

                default:
                    document.Blocks.Add(Line(block.Text));
                    break;
            }
        }

        return document;
    }

    private static Paragraph Line(string text)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
        foreach (var span in MarkdownOutline.Spans(text))
        {
            switch (span.Kind)
            {
                case MarkdownSpanKind.Bold:
                    paragraph.Inlines.Add(new Run(span.Text) { FontWeight = FontWeights.SemiBold });
                    break;
                case MarkdownSpanKind.Italic:
                    paragraph.Inlines.Add(new Run(span.Text) { FontStyle = FontStyles.Italic });
                    break;
                case MarkdownSpanKind.Code:
                    paragraph.Inlines.Add(new Run(span.Text) { FontFamily = new FontFamily("Consolas"), FontSize = 13 });
                    break;
                case MarkdownSpanKind.Link:
                    paragraph.Inlines.Add(Link(span));
                    break;
                default:
                    paragraph.Inlines.Add(new Run(span.Text));
                    break;
            }
        }
        return paragraph;
    }

    /// <summary>Ссылка из статьи. Открывается только то, что похоже на адрес или путь, и только
    /// оболочкой: статью пишет коллега, но прочитать её может кто угодно, и запускать из неё
    /// произвольную строку как команду нельзя.</summary>
    private static Inline Link(MarkdownSpan span)
    {
        var link = new Hyperlink(new Run(span.Text)) { NavigateUri = null };
        link.Click += (_, _) =>
        {
            var target = span.Target;
            var looksSafe = Uri.TryCreate(target, UriKind.Absolute, out var uri)
                            && uri.Scheme is "http" or "https" or "file";
            if (!looksSafe && !Path.IsPathFullyQualified(target))
            {
                AppMessageBox.Show("Эта ссылка ведёт не на адрес и не на файл, поэтому не открыта:\n" + target,
                    "База знаний", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
            catch (Exception ex)
            {
                AppMessageBox.Show("Ссылку открыть не удалось: " + ex.Message,
                    "База знаний", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        return link;
    }
}
