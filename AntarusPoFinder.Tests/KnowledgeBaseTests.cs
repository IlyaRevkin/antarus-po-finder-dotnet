using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public sealed class KnowledgeBaseTests : IDisposable
{
    private readonly TempRoot _root = new();

    public void Dispose() => _root.Dispose();

    private string Write(string relativePath, string text)
    {
        var path = Path.Combine(_root.Path, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void Папки_нет_значит_статей_нет_а_не_падение()
    {
        Assert.Empty(KnowledgeBase.List(Path.Combine(_root.Path, "нет-такой")));
        Assert.Empty(KnowledgeBase.List(null));
        Assert.Empty(KnowledgeBase.List(""));
    }

    [Fact]
    public void Заголовок_берётся_из_файла_а_не_из_имени()
    {
        Write("заметка.md", "# Где брать прошивки\n\nНа общем диске.");

        var article = Assert.Single(KnowledgeBase.List(_root.Path));

        Assert.Equal("Где брать прошивки", article.Title);
    }

    [Fact]
    public void Без_заголовка_именем_служит_имя_файла()
    {
        Write("Как залить прошивку.md", "Открыть Лоадер и нажать «Залить».");

        var article = Assert.Single(KnowledgeBase.List(_root.Path));

        Assert.Equal("Как залить прошивку", article.Title);
    }

    [Fact]
    public void Подпапка_становится_разделом()
    {
        Write(Path.Combine("Прошивки", "где-брать.md"), "# Где брать\nтекст");

        var article = Assert.Single(KnowledgeBase.List(_root.Path));

        Assert.Equal("Прошивки", article.Section);
        Assert.Equal("Прошивки · Где брать", article.FullName);
    }

    [Fact]
    public void Числовой_префикс_задаёт_порядок_и_в_названии_не_виден()
    {
        Write("20 Авария.md", "текст");
        Write("10 Начало работы.md", "текст");

        var articles = KnowledgeBase.List(_root.Path);

        Assert.Equal(new[] { "Начало работы", "Авария" }, articles.Select(a => a.Title).ToArray());
    }

    [Fact]
    public void Статьи_без_префикса_идут_после_пронумерованных()
    {
        Write("10 Первая.md", "текст");
        Write("Прочая.md", "текст");

        var articles = KnowledgeBase.List(_root.Path);

        Assert.Equal(new[] { "Первая", "Прочая" }, articles.Select(a => a.Title).ToArray());
    }

    [Theory]
    [InlineData("10 Начало", 10, "Начало")]
    [InlineData("10. Начало", 10, "Начало")]
    [InlineData("10-Начало", 10, "Начало")]
    [InlineData("2026 год итоги", 2026, "год итоги")]
    [InlineData("Начало", int.MaxValue, "Начало")]
    [InlineData("10", int.MaxValue, "10")]
    [InlineData("10Начало", int.MaxValue, "10Начало")]
    public void Разбор_числового_префикса(string fileName, int order, string name)
    {
        var parsed = KnowledgeBase.SplitOrder(fileName);

        Assert.Equal(order, parsed.Order);
        Assert.Equal(name, parsed.Name);
    }

    [Fact]
    public void Берутся_только_статьи_а_не_всё_подряд()
    {
        Write("статья.md", "# Статья");
        Write("заметка.txt", "просто текст");
        Write("картинка.png", "не статья");

        var titles = KnowledgeBase.List(_root.Path).Select(a => a.Title).ToArray();

        Assert.Contains("Статья", titles);
        Assert.Contains("заметка", titles);
        Assert.DoesNotContain("картинка", titles);
    }

    [Fact]
    public void Поиск_находит_по_названию()
    {
        Write("Где брать прошивки.md", "совсем другой текст");
        Write("Авария.md", "ещё текст");

        var found = KnowledgeBase.Search(KnowledgeBase.List(_root.Path), "прошивк");

        Assert.Single(found);
        Assert.Equal("Где брать прошивки", found[0].Title);
    }

    [Fact]
    public void Поиск_находит_по_тексту_статьи()
    {
        Write("Первая.md", "# Первая\nСлово внутри: пересчёт уставки.");
        Write("Вторая.md", "# Вторая\nничего такого");

        var found = KnowledgeBase.Search(KnowledgeBase.List(_root.Path), "уставки");

        Assert.Single(found);
        Assert.Equal("Первая", found[0].Title);
    }

    [Fact]
    public void Поиск_не_спотыкается_о_ё_и_регистр()
    {
        Write("Приёмка.md", "# Приёмка\nтекст");

        Assert.Single(KnowledgeBase.Search(KnowledgeBase.List(_root.Path), "ПРИЕМКА"));
        Assert.Single(KnowledgeBase.Search(KnowledgeBase.List(_root.Path), "приёмка"));
    }

    [Fact]
    public void Пустой_запрос_возвращает_всё()
    {
        Write("Первая.md", "текст");
        Write("Вторая.md", "текст");

        Assert.Equal(2, KnowledgeBase.Search(KnowledgeBase.List(_root.Path), "   ").Count);
    }

    [Fact]
    public void Нечитаемая_статья_это_пустой_текст()
        => Assert.Equal("", KnowledgeBase.Read(Path.Combine(_root.Path, "нет.md")));

    [Fact]
    public void Папка_по_умолчанию_лежит_рядом_с_остальным_общим()
    {
        var folder = KnowledgeBase.FolderFor(@"Z:\Диск", null);

        Assert.Equal(Path.Combine(@"Z:\Диск", @"Конфиг\База знаний"), folder);
    }

    [Fact]
    public void Без_корня_диска_и_без_настройки_показывать_нечего()
        => Assert.Null(KnowledgeBase.FolderFor(null, null));
}
