using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public sealed class KnowledgeEditorTests : IDisposable
{
    private readonly TempRoot _root = new();

    public void Dispose() => _root.Dispose();

    [Theory]
    [InlineData("Как залить прошивку", "Как залить прошивку")]
    [InlineData("Шкаф: НГР/КПЧ", "Шкаф НГР КПЧ")]
    [InlineData("  лишние   пробелы  ", "лишние пробелы")]
    [InlineData("точка в конце.", "точка в конце")]
    [InlineData("", "Без названия")]
    [InlineData("   ", "Без названия")]
    public void Имя_файла_чинится_одинаково(string title, string expected)
        => Assert.Equal(expected, KnowledgeEditor.SafeFileName(title));

    [Fact]
    public void Зарезервированное_имя_не_остаётся_собой()
        => Assert.Equal("CON (статья)", KnowledgeEditor.SafeFileName("CON"));

    [Fact]
    public void Слишком_длинное_имя_обрезается()
        => Assert.True(KnowledgeEditor.SafeFileName(new string('я', 300)).Length <= 120);

    [Fact]
    public void Раздел_становится_подпапкой()
    {
        var path = KnowledgeEditor.PathFor(_root.Path, "Прошивки", "Где брать");

        Assert.Equal(Path.Combine(_root.Path, "Прошивки", "Где брать.md"), path);
    }

    [Fact]
    public void Без_раздела_статья_ложится_в_корень()
    {
        var path = KnowledgeEditor.PathFor(_root.Path, "", "Начало");

        Assert.Equal(Path.Combine(_root.Path, "Начало.md"), path);
    }

    [Fact]
    public void Новая_статья_записывается()
    {
        var path = Path.Combine(_root.Path, "Первая.md");

        var result = KnowledgeEditor.Save(path, "# Первая\nтекст", stamp: 0);

        Assert.True(result.Ok);
        Assert.Equal("# Первая\nтекст", File.ReadAllText(path));
    }

    [Fact]
    public void Правка_поверх_своей_же_отметки_проходит()
    {
        var path = Path.Combine(_root.Path, "Статья.md");
        KnowledgeEditor.Save(path, "первый текст", 0);
        var stamp = KnowledgeEditor.Stamp(path);

        var result = KnowledgeEditor.Save(path, "второй текст", stamp);

        Assert.True(result.Ok);
        Assert.Equal("второй текст", File.ReadAllText(path));
    }

    [Fact]
    public void Чужая_правка_не_затирается_молча()
    {
        // Ради этой проверки редактор вообще написан отдельно от страницы: на общем диске замков
        // нет, и двое открывают одну статью запросто.
        var path = Path.Combine(_root.Path, "Общая.md");
        KnowledgeEditor.Save(path, "исходный текст", 0);
        var stampAtOpen = KnowledgeEditor.Stamp(path);

        File.WriteAllText(path, "правка коллеги");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));

        var result = KnowledgeEditor.Save(path, "моя правка", stampAtOpen);

        Assert.Equal(KnowledgeSaveState.Conflict, result.State);
        Assert.Equal("правка коллеги", File.ReadAllText(path));
    }

    [Fact]
    public void Исчезнувшая_статья_это_тоже_конфликт()
    {
        var path = Path.Combine(_root.Path, "Пропавшая.md");
        KnowledgeEditor.Save(path, "текст", 0);
        var stamp = KnowledgeEditor.Stamp(path);
        File.Delete(path);

        var result = KnowledgeEditor.Save(path, "моя правка", stamp);

        Assert.Equal(KnowledgeSaveState.Conflict, result.State);
        Assert.Contains("удалил", result.Problem);
    }

    [Fact]
    public void Из_конфликта_есть_выход_без_потери_текста()
    {
        var path = Path.Combine(_root.Path, "Общая.md");
        KnowledgeEditor.Save(path, "чужое", 0);

        var result = KnowledgeEditor.SaveBeside(path, "моё", "Иванов");

        Assert.True(result.Ok);
        Assert.Equal("чужое", File.ReadAllText(path));
        Assert.Equal("моё", File.ReadAllText(result.Path));
        Assert.Contains("Иванов", Path.GetFileName(result.Path));
    }

    [Fact]
    public void Занятое_имя_не_мешает_создать_статью()
    {
        var path = Path.Combine(_root.Path, "Статья.md");
        File.WriteAllText(path, "уже есть");

        var free = KnowledgeEditor.FreePath(path);

        Assert.NotEqual(path, free);
        Assert.Equal("Статья (2).md", Path.GetFileName(free));
    }

    [Fact]
    public void Свободное_имя_остаётся_собой()
    {
        var path = Path.Combine(_root.Path, "Свободная.md");

        Assert.Equal(path, KnowledgeEditor.FreePath(path));
    }

    [Fact]
    public void Удаление_убирает_файл()
    {
        var path = Path.Combine(_root.Path, "Лишняя.md");
        KnowledgeEditor.Save(path, "текст", 0);

        var result = KnowledgeEditor.Delete(path);

        Assert.True(result.Ok);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Удаление_того_чего_нет_не_падает()
        => Assert.True(KnowledgeEditor.Delete(Path.Combine(_root.Path, "нет.md")).Ok);

    [Fact]
    public void Разделы_подсказываются_без_повторов()
    {
        var articles = new[]
        {
            new KnowledgeArticle("a", "Прошивки", "А", 1),
            new KnowledgeArticle("b", "прошивки", "Б", 2),
            new KnowledgeArticle("c", "", "В", 3),
            new KnowledgeArticle("d", "Аварии", "Г", 4),
        };

        Assert.Equal(new[] { "Аварии", "Прошивки" }, KnowledgeEditor.Sections(articles).ToArray());
    }

    [Fact]
    public void Запись_не_оставляет_временных_файлов()
    {
        var path = Path.Combine(_root.Path, "Чисто.md");
        KnowledgeEditor.Save(path, "раз", 0);
        KnowledgeEditor.Save(path, "два", KnowledgeEditor.Stamp(path));

        Assert.Empty(Directory.GetFiles(_root.Path, "*.tmp"));
    }
}
