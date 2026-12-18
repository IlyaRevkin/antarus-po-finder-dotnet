using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>Заметки к релизу показываются и на GitHub, и внутри программы. Внутри программы их
/// выводило простое текстовое поле — вставленный в заметки снимок экрана человек увидел бы
/// строкой «![…](…)». Разбор на куски проверяется здесь, показ — в ReleaseNotesView.</summary>
public class ReleaseNotesMarkdownTests
{
    [Fact]
    public void Картинка_Отдельной_Строкой_Становится_Снимком_С_Подписью()
    {
        var blocks = ReleaseNotesMarkdown.Parse("![Поиск по номеру](https://example.org/a.png)");

        var block = Assert.Single(blocks);
        Assert.Equal(ReleaseNotesBlockKind.Image, block.Kind);
        Assert.Equal("https://example.org/a.png", block.Url);
        Assert.Equal("Поиск по номеру", block.Text);
    }

    [Fact]
    public void Заголовок_Абзац_И_Черта_Разбираются_По_Отдельности()
    {
        var blocks = ReleaseNotesMarkdown.Parse("## Поиск\n\nПервая строка\nвторая строка\n\n---\n");

        Assert.Equal(ReleaseNotesBlockKind.Heading, blocks[0].Kind);
        Assert.Equal("Поиск", blocks[0].Text);
        Assert.Equal(ReleaseNotesBlockKind.Paragraph, blocks[1].Kind);
        Assert.Equal("Первая строка вторая строка", blocks[1].Text);
        Assert.Equal(ReleaseNotesBlockKind.Rule, blocks[2].Kind);
        Assert.Equal(3, blocks.Count);
    }

    [Fact]
    public void Абзац_Перед_Картинкой_Не_Склеивается_С_Ней()
    {
        var blocks = ReleaseNotesMarkdown.Parse("Вот как это выглядит:\n![](https://example.org/b.png)\nИ дальше текст.");

        Assert.Equal(ReleaseNotesBlockKind.Paragraph, blocks[0].Kind);
        Assert.Equal("Вот как это выглядит:", blocks[0].Text);
        Assert.Equal(ReleaseNotesBlockKind.Image, blocks[1].Kind);
        Assert.Equal("", blocks[1].Text);
        Assert.Equal(ReleaseNotesBlockKind.Paragraph, blocks[2].Kind);
        Assert.Equal("И дальше текст.", blocks[2].Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n\n  ")]
    [InlineData(null)]
    public void Пустые_Заметки_Дают_Пустой_Документ(string? notes)
    {
        Assert.Empty(ReleaseNotesMarkdown.Parse(notes));
    }

    [Fact]
    public void Непонятая_Разметка_Остаётся_Текстом_А_Не_Теряется()
    {
        // Проглотить непонятое хуже, чем показать как есть: человек хотя бы увидит, что там было.
        var blocks = ReleaseNotesMarkdown.Parse("Ссылка [сюда](https://example.org) и **жирное**.");

        var block = Assert.Single(blocks);
        Assert.Equal(ReleaseNotesBlockKind.Paragraph, block.Kind);
        Assert.Equal("Ссылка [сюда](https://example.org) и **жирное**.", block.Text);
    }

    [Fact]
    public void Настоящие_Заметки_Релиза_Разбираются_Целиком()
    {
        var notes = "Исправление: окно не показывалось.\n\n"
                  + "## Поиск по номеру версии\n\n"
                  + "Номер с наклейки ищется первым делом.\n\n"
                  + "![Карточка найденной версии](https://example.org/card.png)\n\n"
                  + "---\n\n"
                  + "## Что придержано\n\nРаздела «ИТ» в рабочей версии нет.\n";

        var blocks = ReleaseNotesMarkdown.Parse(notes);

        Assert.Single(blocks, b => b.Kind == ReleaseNotesBlockKind.Image);
        Assert.Equal(2, blocks.Count(b => b.Kind == ReleaseNotesBlockKind.Heading));
        Assert.Single(blocks, b => b.Kind == ReleaseNotesBlockKind.Rule);
    }
}
