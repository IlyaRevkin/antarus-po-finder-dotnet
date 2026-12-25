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
/// Правка идёт не отсюда, а прямо в папке: файл открывается тем, чем человек привык, и правка
/// сразу видна всем. Своего редактора здесь намеренно нет — он потребовал бы блокировок, прав и
/// разбора одновременной записи, а статья «где брать прошивки» всего этого не стоит.
///
/// Страница не падает от недоступного диска: нет папки — пустой список и объяснение, что делать.
/// </summary>
public partial class KnowledgeView : UserControl
{
    private readonly AppServices _services;
    private readonly IAppHost _host;

    private IReadOnlyList<KnowledgeArticle> _all = Array.Empty<KnowledgeArticle>();
    private string? _folder;

    public KnowledgeView(AppServices services, IAppHost host)
    {
        _services = services;
        _host = host;
        InitializeComponent();
        Loaded += (_, _) => RefreshIfActive();
    }

    public void RefreshIfActive()
    {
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
            : $"Статей пока нет. Положите файлы .md или .txt в папку «{_folder}» — подпапки станут разделами, "
              + "а числовой префикс в имени («10 Начало работы.md») задаст порядок.";
    }

    private void ArticleTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not TreeViewItem { Tag: KnowledgeArticle article })
        {
            ArticleViewer.Document = new FlowDocument();
            return;
        }

        EmptyNote.Visibility = Visibility.Collapsed;
        ArticleViewer.Document = Render(KnowledgeBase.Read(article.Path));
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        => Show(KnowledgeBase.Search(_all, SearchBox.Text));

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => RefreshIfActive();

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_folder is null || !Directory.Exists(_folder))
        {
            AppMessageBox.Show(_folder is null
                    ? "Общий диск не настроен — открывать нечего."
                    : $"Папки «{_folder}» нет или она недоступна.",
                "База знаний", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try { Process.Start(new ProcessStartInfo(_folder) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            AppMessageBox.Show("Папку открыть не удалось: " + ex.Message,
                "База знаний", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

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
