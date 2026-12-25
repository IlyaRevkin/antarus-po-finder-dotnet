using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

public class InstructionWalkTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "walk-" + Guid.NewGuid().ToString("N")[..8]);

    private string Put(string relativeFolder, string fileName, string body = "x")
    {
        var folder = Path.Combine(_root, relativeFolder);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, fileName);
        File.WriteAllText(path, body);
        return path;
    }

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch (IOException) { } }

    [Fact]
    public void Берутся_только_PDF_из_слота_Инструкция()
    {
        Put(@"ПЖ\2.0\SMH5\1.0\Инструкция", "руководство.pdf");
        Put(@"ПЖ\2.0\SMH5\1.0\Прошивка", "нечто.pdf");
        Put(@"ПЖ\2.0\SMH5\1.0\Инструкция", "заметка.txt");
        Put(@"ПЖ\2.0\SMH5\1.0\Инструкция\Прежние редакции", "старое.pdf");

        var plan = InstructionWalk.Plan(_root);

        var item = Assert.Single(plan);
        Assert.EndsWith("руководство.pdf", item.Pdf);
        Assert.True(item.Planned);
    }

    [Fact]
    public void Заглушки_пропускаются()
    {
        // «Инструкция в разработке» лежит в сотне мест одним и тем же файлом: сотня копий пустышки
        // по десять мегабайт — это засорение библиотеки, а не польза.
        Put(@"ВЗУ\KINCO\Инструкция", "Инструкция в разработке.pdf");
        Put(@"ВЗУ\PIXEL\Инструкция", "ИНСТРУКЦИЯ В РАЗРАБОТКЕ.pdf");

        var plan = InstructionWalk.Plan(_root);

        Assert.Equal(2, plan.Count);
        Assert.All(plan, x => Assert.Equal("заглушка", x.Skip));
        Assert.DoesNotContain(plan, x => x.Planned);
    }

    [Fact]
    public void Готовая_страница_не_перезаписывается()
    {
        // Библиотека прошивок — рабочие данные конторы. «Я думал, он старый» оправданием не
        // является: чтобы пересобрать, человек удаляет файл руками.
        Put(@"ПЖ\2.0\SMH5\1.0\Инструкция", "руководство.pdf");
        Put(@"ПЖ\2.0\SMH5\1.0\Инструкция", "руководство.html", "собрано раньше");

        var item = Assert.Single(InstructionWalk.Plan(_root));

        Assert.Equal("страница уже есть", item.Skip);
        Assert.False(item.Planned);
    }

    [Fact]
    public void Прикидка_веса_честнее_завышает()
    {
        // Два настоящих прогона: 212 КБ → 11,2 МБ и 273 КБ → 16,6 МБ. Прикидка нужна, чтобы
        // сказать «выйдет столько-то» ДО того, как гигабайты появятся на сетевом диске.
        var guess = InstructionWalk.GuessHtmlBytes(217_623);

        Assert.InRange(guess / 1024 / 1024, 10, 14);

        // И главное: прикидка обязана знать про потолок. Без этого на живой библиотеке она
        // показала пять гигабайт там, где выйдет меньше двух.
        Assert.Equal(15L * 1024 * 1024, InstructionWalk.GuessHtmlBytes(3_471_000, 15L * 1024 * 1024));
    }

    [Fact]
    public void Вывод_в_отдельное_дерево_повторяет_раскладку()
    {
        // Так результат можно показать целиком, прежде чем он попадёт в рабочую библиотеку: по
        // пути видно, какой версии какого контроллера принадлежит страница.
        Put(@"ПЖ\2.0\SMH5\1.0\Инструкция", "руководство.pdf");
        var outRoot = Path.Combine(Path.GetTempPath(), "walk-out-" + Guid.NewGuid().ToString("N")[..8]);

        var item = Assert.Single(InstructionWalk.Plan(_root, outRoot));

        Assert.StartsWith(outRoot, item.Html);
        Assert.Contains(Path.Combine("SMH5", "1.0", "Инструкция"), item.Html);
        Assert.EndsWith("руководство.html", item.Html);
        Assert.True(item.Planned);
    }

    [Fact]
    public void Готовая_страница_в_отдельном_дереве_тоже_не_перезаписывается()
    {
        Put(@"ПЖ\2.0\SMH5\1.0\Инструкция", "руководство.pdf");
        var outRoot = Path.Combine(Path.GetTempPath(), "walk-out-" + Guid.NewGuid().ToString("N")[..8]);
        var made = Path.Combine(outRoot, "ПЖ", "2.0", "SMH5", "1.0", "Инструкция", "руководство.html");
        Directory.CreateDirectory(Path.GetDirectoryName(made)!);
        File.WriteAllText(made, "собрано раньше");

        var item = Assert.Single(InstructionWalk.Plan(_root, outRoot));

        Assert.Equal("страница уже есть", item.Skip);
        Directory.Delete(outRoot, recursive: true);
    }
}
