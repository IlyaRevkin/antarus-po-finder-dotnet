using System.Text;
using AntarusPoFinder.Core.Services;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace AntarusPoFinder.Tests;

/// <summary>Превращение обычной инструкции в интерактивную страницу: разбор .docx и сборка HTML.
///
/// Главная проверка здесь одна и она же — последняя в каждом случае: собранная страница обязана
/// проходить <see cref="InstructionHtmlPolicy.IsAllowed"/>. Страница, которую нельзя выложить,
/// бесполезна, а нарушить самодостаточность в генераторе легче лёгкого — хватит одного url() в
/// стилях или «//» в скрипте.</summary>
public class InstructionPageBuildTests
{
    private static byte[] Bytes(string html) => new UTF8Encoding(false).GetBytes(html);

    private static void AssertAllowed(string html)
    {
        Assert.True(InstructionHtmlPolicy.IsAllowed(Bytes(html), out var reason), reason);
    }

    private static InstructionPage.Document Sample(int rows)
    {
        var doc = new InstructionPage.Document { Title = "Инструкция по настройке", Version = "4.36.4", Tool = "тест" };
        var section = new InstructionPage.Section { Heading = "Состав и настройки", Id = InstructionPage.Anchor("Состав и настройки", 1) };
        section.Blocks.Add(new InstructionPage.Block { Kind = InstructionPage.BlockKind.Paragraph, Text = "Текст абзаца." });
        section.Blocks.Add(new InstructionPage.Block { Kind = InstructionPage.BlockKind.Subheading, Text = "Параметры" });
        var grid = new InstructionPage.Table();
        grid.Headers.AddRange(new[] { "Параметр", "Значение" });
        for (var i = 0; i < rows; i++) grid.Rows.Add(new List<string> { "Параметр " + i, i.ToString() });
        section.Blocks.Add(new InstructionPage.Block { Kind = InstructionPage.BlockKind.Table, Grid = grid });
        doc.Sections.Add(section);
        return doc;
    }

    [Fact]
    public void Якорь_раздела_только_латиница_и_цифры()
    {
        var anchor = InstructionPage.Anchor("Карта Modbus", 3);
        Assert.Matches("^[a-z0-9-]+$", anchor);
        Assert.EndsWith("-3", anchor);
        // Заголовок без единой буквы, которую можно передать латиницей, всё равно даёт якорь.
        Assert.Equal("r7", InstructionPage.Anchor("…", 7));
    }

    [Fact]
    public void Собранная_страница_проходит_проверку_самодостаточности()
    {
        var html = InstructionPage.Build(Sample(20));
        AssertAllowed(html);
        Assert.Contains("<nav", html);
        Assert.Contains("#" + InstructionPage.Anchor("Состав и настройки", 1), html);
        Assert.Contains("<h2>Состав и настройки</h2>", html);
        Assert.Contains("<h3>Параметры</h3>", html);
        Assert.Contains("<th scope=\"col\">Параметр</th>", html);
    }

    [Fact]
    public void Фильтр_появляется_только_у_длинной_таблицы()
    {
        Assert.DoesNotContain("<div class=\"tools\">", InstructionPage.Build(Sample(InstructionPage.FilterFromRows - 1)));
        var big = InstructionPage.Build(Sample(InstructionPage.FilterFromRows));
        Assert.Contains("<div class=\"tools\">", big);
        Assert.Contains("data-table=\"t1\"", big);
        AssertAllowed(big);
    }

    [Fact]
    public void Угловая_скобка_рядом_с_адресом_не_ломает_проверку()
    {
        // Проверка самодостаточности раскодирует сущности обратно, и «<» из текста склеивается со
        // следующим настоящим тегом в мнимый тег — вместе с адресом из того же абзаца.
        var doc = Sample(2);
        doc.Sections[0].Blocks.Insert(0, new InstructionPage.Block
        {
            Kind = InstructionPage.BlockKind.Paragraph,
            Text = "При P < 2 бар смотрите http://example.invalid/doc",
        });
        var html = InstructionPage.Build(doc);
        AssertAllowed(html);
        Assert.Contains("example.invalid", html);
    }

    [Fact]
    public void Картинка_вкладывается_как_data_и_проверку_проходит()
    {
        var doc = Sample(2);
        // Наименьший корректный GIF — важно не содержимое, а то, что data: с ним допускается.
        doc.Sections[0].Blocks.Add(new InstructionPage.Block
        {
            Image = "data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7",
            ImageAlt = "Экран",
        });
        var html = InstructionPage.Build(doc);
        Assert.Contains("<img src=\"data:image/gif;base64,", html);
        AssertAllowed(html);
    }

    [Fact]
    public void Разбор_docx_даёт_разделы_подзаголовки_списки_и_таблицы()
    {
        using var stream = BuildDocx();
        var read = DocxInstructionReader.Read(stream);

        Assert.Equal(new[] { "Состав", "Алгоритм" }, read.Page.Sections.Select(s => s.Heading).ToArray());
        var first = read.Page.Sections[0];
        Assert.Contains(first.Blocks, b => b.Kind == InstructionPage.BlockKind.Paragraph && b.Text == "Вводный абзац.");
        Assert.Contains(first.Blocks, b => b.Kind == InstructionPage.BlockKind.Table && b.Grid!.Headers.Count == 2);
        var table = first.Blocks.First(b => b.Kind == InstructionPage.BlockKind.Table).Grid!;
        Assert.Equal(new[] { "Параметр", "Значение" }, table.Headers.ToArray());
        Assert.Equal(2, table.Rows.Count);

        var second = read.Page.Sections[1];
        Assert.Contains(second.Blocks, b => b.Kind == InstructionPage.BlockKind.Subheading && b.Text == "Подраздел");
        // Два соседних пункта списка склеиваются в один <ul>, а не в два.
        var lists = second.Blocks.Where(b => b.Kind == InstructionPage.BlockKind.List).ToList();
        Assert.Single(lists);
        Assert.Equal(new[] { "Первый пункт", "Второй пункт" }, lists[0].Items.ToArray());

        AssertAllowed(InstructionPage.Build(read.Page));
    }

    [Fact]
    public void Единственный_заголовок_первого_уровня_считается_названием_документа()
    {
        using var stream = BuildDocx();
        var read = DocxInstructionReader.Read(stream);
        // «Инструкция» — единственный «Заголовок 1», поэтому разделами стали «Заголовки 2».
        Assert.Equal("Инструкция", read.Page.Title);
        Assert.DoesNotContain(read.Page.Sections, s => s.Heading == "Инструкция");
    }

    /// <summary>Синтетический .docx вместо файла с конкретной машины: заголовки двух уровней,
    /// абзац, таблица с жирной шапкой и два пункта нумерованного списка.</summary>
    private static MemoryStream BuildDocx()
    {
        var stream = new MemoryStream();
        using (var word = WordprocessingDocument.Create(stream, DocumentFormat.OpenXml.WordprocessingDocumentType.Document, true))
        {
            var main = word.AddMainDocumentPart();
            var styles = main.AddNewPart<StyleDefinitionsPart>();
            styles.Styles = new Styles(
                Style("H1", "heading 1"), Style("H2", "heading 2"), Style("H3", "heading 3"));
            var body = new Body();
            body.Append(Heading("H1", "Инструкция"));
            body.Append(Heading("H2", "Состав"));
            body.Append(Plain("Вводный абзац."));
            body.Append(Grid());
            body.Append(Heading("H2", "Алгоритм"));
            body.Append(Heading("H3", "Подраздел"));
            body.Append(Item("Первый пункт"));
            body.Append(Item("Второй пункт"));
            main.Document = new Document(body);
            word.PackageProperties.Title = "Инструкция";
        }
        stream.Position = 0;
        return stream;
    }

    private static Style Style(string id, string name) => new()
    {
        StyleId = id,
        Type = StyleValues.Paragraph,
        StyleName = new StyleName { Val = name },
    };

    private static Paragraph Heading(string style, string text) => new(
        new ParagraphProperties(new ParagraphStyleId { Val = style }),
        new Run(new W.Text(text)));

    private static Paragraph Plain(string text) => new(new Run(new W.Text(text)));

    private static Paragraph Item(string text) => new(
        new ParagraphProperties(new NumberingProperties(
            new NumberingLevelReference { Val = 0 }, new NumberingId { Val = 1 })),
        new Run(new W.Text(text)));

    private static W.Table Grid()
    {
        var table = new W.Table();
        table.Append(Row(bold: true, "Параметр", "Значение"));
        table.Append(Row(bold: false, "Насосов", "2"));
        table.Append(Row(bold: false, "Задвижек", "1"));
        return table;
    }

    private static TableRow Row(bool bold, params string[] cells)
    {
        var row = new TableRow();
        foreach (var cell in cells)
        {
            var run = new Run(new W.Text(cell));
            if (bold) run.RunProperties = new RunProperties(new Bold());
            row.Append(new TableCell(new Paragraph(run)));
        }
        return row;
    }
}
