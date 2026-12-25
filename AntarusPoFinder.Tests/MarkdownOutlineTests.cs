using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

public class MarkdownOutlineTests
{
    [Fact]
    public void Пустой_текст_это_пустой_разбор()
    {
        Assert.Empty(MarkdownOutline.Blocks(null));
        Assert.Empty(MarkdownOutline.Blocks("   \n\n "));
    }

    [Fact]
    public void Заголовки_разбираются_с_уровнем()
    {
        var blocks = MarkdownOutline.Blocks("# Первый\n\n## Второй\n\n### Третий");

        Assert.Equal(3, blocks.Count);
        Assert.Equal(MarkdownBlockKind.Heading, blocks[0].Kind);
        Assert.Equal(1, blocks[0].Level);
        Assert.Equal("Первый", blocks[0].Text);
        Assert.Equal(3, blocks[2].Level);
    }

    [Fact]
    public void Решётка_без_пробела_это_не_заголовок()
    {
        var blocks = MarkdownOutline.Blocks("#хэштег и текст");

        Assert.Equal(MarkdownBlockKind.Paragraph, blocks[0].Kind);
    }

    [Fact]
    public void Соседние_строки_складываются_в_один_абзац()
    {
        var blocks = MarkdownOutline.Blocks("первая строка\nвторая строка\n\nновый абзац");

        Assert.Equal(2, blocks.Count);
        Assert.Equal("первая строка вторая строка", blocks[0].Text);
        Assert.Equal("новый абзац", blocks[1].Text);
    }

    [Fact]
    public void Списки_и_нумерация_различаются()
    {
        var blocks = MarkdownOutline.Blocks("- первый\n- второй\n\n1. раз\n2. два");

        Assert.Equal(4, blocks.Count);
        Assert.All(blocks, b => Assert.Equal(MarkdownBlockKind.ListItem, b.Kind));
        Assert.False(blocks[0].Numbered);
        Assert.True(blocks[2].Numbered);
        Assert.Equal("раз", blocks[2].Text);
    }

    [Fact]
    public void Вложенность_списка_считается_по_отступу()
    {
        var blocks = MarkdownOutline.Blocks("- верхний\n  - вложенный\n    - глубже");

        Assert.Equal(0, blocks[0].Level);
        Assert.Equal(1, blocks[1].Level);
        Assert.Equal(2, blocks[2].Level);
    }

    [Fact]
    public void Блок_кода_сохраняется_как_есть()
    {
        var blocks = MarkdownOutline.Blocks("текст\n\n```\nстрока 1\n  строка 2\n```\n\nещё текст");

        var code = Assert.Single(blocks.Where(b => b.Kind == MarkdownBlockKind.Code));
        Assert.Equal("строка 1\n  строка 2", code.Text);
    }

    [Fact]
    public void Незакрытый_блок_кода_не_теряется()
    {
        var blocks = MarkdownOutline.Blocks("```\nзабыли закрыть");

        var code = Assert.Single(blocks.Where(b => b.Kind == MarkdownBlockKind.Code));
        Assert.Equal("забыли закрыть", code.Text);
    }

    [Fact]
    public void Разметка_внутри_кода_не_разбирается()
    {
        var blocks = MarkdownOutline.Blocks("```\n# не заголовок\n- не список\n```");

        Assert.Single(blocks);
        Assert.Equal(MarkdownBlockKind.Code, blocks[0].Kind);
    }

    [Fact]
    public void Цитата_и_черта_узнаются()
    {
        var blocks = MarkdownOutline.Blocks("> так сказал мастер\n\n---");

        Assert.Equal(MarkdownBlockKind.Quote, blocks[0].Kind);
        Assert.Equal("так сказал мастер", blocks[0].Text);
        Assert.Equal(MarkdownBlockKind.Rule, blocks[1].Kind);
    }

    [Fact]
    public void Куски_строки_узнают_жирный_курсив_и_код()
    {
        var spans = MarkdownOutline.Spans("обычный **жирный** и *курсив* и `код`");

        Assert.Equal(MarkdownSpanKind.Text, spans[0].Kind);
        Assert.Equal(MarkdownSpanKind.Bold, spans[1].Kind);
        Assert.Equal("жирный", spans[1].Text);
        Assert.Contains(spans, s => s.Kind == MarkdownSpanKind.Italic && s.Text == "курсив");
        Assert.Contains(spans, s => s.Kind == MarkdownSpanKind.Code && s.Text == "код");
    }

    [Fact]
    public void Звёздочка_внутри_кода_не_делает_курсива()
    {
        var spans = MarkdownOutline.Spans("`a * b * c`");

        var single = Assert.Single(spans);
        Assert.Equal(MarkdownSpanKind.Code, single.Kind);
        Assert.Equal("a * b * c", single.Text);
    }

    [Fact]
    public void Ссылка_разбирается_на_текст_и_адрес()
    {
        var spans = MarkdownOutline.Spans("смотри [инструкцию](https://пример.рф/док) тут");

        var link = Assert.Single(spans.Where(s => s.Kind == MarkdownSpanKind.Link));
        Assert.Equal("инструкцию", link.Text);
        Assert.Equal("https://пример.рф/док", link.Target);
    }

    [Fact]
    public void Незакрытая_разметка_остаётся_текстом()
    {
        var spans = MarkdownOutline.Spans("звёздочка * одна и `кавычка одна");

        Assert.All(spans, s => Assert.Equal(MarkdownSpanKind.Text, s.Kind));
        Assert.Equal("звёздочка * одна и `кавычка одна", string.Concat(spans.Select(s => s.Text)));
    }

    [Fact]
    public void Текст_без_разметки_годится_для_поиска()
    {
        var plain = MarkdownOutline.PlainText("# Заголовок\n\nтекст с **выделением** и `кодом`");

        Assert.Equal("Заголовок текст с выделением и кодом", plain);
    }
}
