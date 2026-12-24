using PdfSharp.Pdf;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

/// <summary>Интерактивная инструкция-читалка: имена страниц, нормализация поиска, разбор
/// описания панели и сборка самодостаточной страницы.
///
/// Рендер PDF сюда не входит намеренно — он живёт в инструменте и тянет нативную pdfium. Здесь
/// проверяется всё, что от диска не зависит, и главное из этого — что собранная страница проходит
/// <see cref="InstructionHtmlPolicy.IsAllowed"/> и не содержит ни одной ссылки наружу.</summary>
public class InstructionReaderPageTests
{
    // Наименьший корректный JPEG не нужен: проверяется разметка, а не картинка. Важно лишь то,
    // что это data: нужного типа — именно его допускает проверка самодостаточности.
    private const string Jpeg = "data:image/jpeg;base64,/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAEBAQEB";

    private static InstructionReaderPage.Document Doc(params string[] texts)
    {
        var doc = new InstructionReaderPage.Document
        {
            Title = "Инструкция по настройке",
            Version = "4.36.4",
            SourceName = "инструкция.pdf",
            SourceHash = new string('a', 64),
            Tool = "тест",
        };
        for (var i = 0; i < texts.Length; i++)
            doc.Pages.Add(new InstructionReaderPage.Page
            {
                Name = InstructionReaderPage.PickName(null, texts[i], i + 1),
                Text = texts[i],
                Image = Jpeg,
            });
        return doc;
    }

    private static void AssertAllowed(string html)
    {
        var bytes = new UTF8Encoding(false).GetBytes(html);
        Assert.True(InstructionHtmlPolicy.IsAllowed(bytes, out var reason), reason);
    }

    [Fact]
    public void Нормализация_поиска_гасит_регистр_ё_и_лишние_пробелы()
    {
        Assert.Equal("насос подаёт".Replace('ё', 'е'), InstructionReaderPage.Normalize("  Насос\tПодаЁт \n"));
        Assert.Equal("", InstructionReaderPage.Normalize(null));
        Assert.Equal("а б", InstructionReaderPage.Normalize("А    Б"));
    }

    [Fact]
    public void Имя_страницы_берётся_из_закладки_потом_из_текста_потом_из_номера()
    {
        Assert.Equal("Карта Modbus", InstructionReaderPage.PickName("Карта Modbus", "Что-то другое", 4));
        Assert.Equal("Алгоритм работы", InstructionReaderPage.PickName(null, "Алгоритм работы\nДальше текст", 4));
        // Номер страницы в колонтитуле и отпечаток сборки именем раздела быть не могут.
        Assert.Equal("Алгоритм работы", InstructionReaderPage.PickName(null, "12\nСборка bdbc91c87143\nАлгоритм работы", 4));
        Assert.Equal("Страница 7", InstructionReaderPage.PickName(null, "", 7));
        Assert.Equal("Страница 7", InstructionReaderPage.PickName(null, null, 7));
    }

    [Fact]
    public void Длинное_имя_обрезается()
    {
        var name = InstructionReaderPage.PickName(null, new string('я', 200), 1);
        Assert.True(name.Length <= 65, name);
        Assert.EndsWith("…", name);
    }

    [Fact]
    public void Одинаковые_имена_подряд_превращаются_в_продолжение()
    {
        var pages = new List<InstructionReaderPage.Page>
        {
            new() { Name = "Карта Modbus" }, new() { Name = "Карта Modbus" },
            new() { Name = "Карта Modbus" }, new() { Name = "Проверка" },
            new() { Name = "Проверка" },
        };
        InstructionReaderPage.MarkContinuations(pages);
        Assert.Equal(new[]
        {
            "Карта Modbus", "Карта Modbus — продолжение 2", "Карта Modbus — продолжение 3",
            "Проверка", "Проверка — продолжение 2",
        }, pages.Select(p => p.Name).ToArray());
    }

    [Fact]
    public void Страница_без_макета_проходит_проверку_и_не_ссылается_наружу()
    {
        var html = InstructionReaderPage.Build(Doc("Первая страница", "Вторая страница"));
        AssertAllowed(html);
        // Отдельно и грубо: ни одного сетевого адреса во всём файле, включая обычный текст.
        // Содержимое картинок из проверки убирается: «//» внутри base64 — обычные данные, а не
        // ссылка (так же поступает и InstructionHtmlPolicy).
        var bare = Regex.Replace(html, @"data:image/[a-z]+;base64,[A-Za-z0-9+/=]+", "data:image/jpeg;base64,AA==");
        Assert.DoesNotMatch(new Regex(@"(?:https?|ftp|file|wss?):", RegexOptions.IgnoreCase), bare);
        Assert.DoesNotContain("//", bare);
        Assert.Contains("id=\"find\"", html);
        Assert.Contains("id=\"printout\"", html);
        Assert.Contains("\"panel\":null", html);
        Assert.DoesNotContain("id=\"card\"", html);
    }

    [Fact]
    public void Адрес_сайта_в_текстовом_слое_не_ломает_самодостаточность()
    {
        // Текстовый слой — чужой документ, и ссылка на сайт компании в нём совершенно обычна.
        // Проверка читает тело скрипта как текст, поэтому адрес обязан быть обезврежен.
        var html = InstructionReaderPage.Build(Doc("Подробности на http://antarus.example/manual и </script> тоже"));
        AssertAllowed(html);
        Assert.Contains("antarus.example", html);
    }

    [Fact]
    public void Описание_панели_добавляет_зоны_и_карточку()
    {
        var doc = Doc("Первая", "Вторая");
        doc.Panel = new InstructionReaderPage.PanelLayout
        {
            Title = "Главный экран",
            SourcePage = 2,
            ImageWidthPercent = 180.29,
            ImageLeftPercent = -12.903,
            Zones =
            {
                new InstructionReaderPage.PanelZone
                {
                    X = 4, Y = 10, Width = 30, Height = 22, Label = "Насос 1",
                    Kind = "Насос", Title = "Основной насос", Pins = "DO1", Role = "Пуск", Pages = { 2 },
                },
            },
        };
        var html = InstructionReaderPage.Build(doc);
        AssertAllowed(html);
        Assert.Contains("class=\"zone\"", html);
        Assert.Contains("id=\"card\"", html);
        Assert.Contains("\"page\":2", html);
        Assert.Contains("left:-12.903%", html);
    }

    [Fact]
    public void Отсутствие_panel_json_это_норма_а_битый_файл_нет()
    {
        var folder = Directory.CreateTempSubdirectory("antarus-panel");
        try
        {
            Assert.Null(InstructionReaderPage.ReadPanel(Path.Combine(folder.FullName, "нет.panel.json"), out var none));
            Assert.Equal("", none);

            var broken = Path.Combine(folder.FullName, "broken.panel.json");
            File.WriteAllText(broken, "{ \"zones\": [ ");
            Assert.Null(InstructionReaderPage.ReadPanel(broken, out var problem));
            Assert.NotEqual("", problem);

            var empty = Path.Combine(folder.FullName, "empty.panel.json");
            File.WriteAllText(empty, "{ \"zones\": [] }");
            Assert.Null(InstructionReaderPage.ReadPanel(empty, out var noZones));
            Assert.Contains("зоны", noZones);

            var good = Path.Combine(folder.FullName, "good.panel.json");
            File.WriteAllText(good, """
                { "title": "Экран", "sourcePage": 3,
                  "zones": [ { "x": 1, "y": 2, "width": 3, "height": 4, "title": "Насос", "pages": [5] } ] }
                """);
            var layout = InstructionReaderPage.ReadPanel(good, out var ok);
            Assert.Equal("", ok);
            Assert.NotNull(layout);
            Assert.Equal(3, layout!.SourcePage);
            Assert.Equal("Насос", layout.Zones[0].Title);
            Assert.Equal(new[] { 5 }, layout.Zones[0].Pages.ToArray());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void Пустой_документ_собрать_нельзя()
    {
        Assert.Throws<ArgumentException>(() => InstructionReaderPage.Build(new InstructionReaderPage.Document()));
    }

    [Fact]
    public void Готовые_имена_заменяют_вычисленные_а_пустые_строки_нет()
    {
        var pages = new List<InstructionReaderPage.Page>
        {
            new() { Name = "Физическая клемма Тип Логический адрес" },
            new() { Name = "Шапка таблицы" },
            new() { Name = "Оставить как есть" },
        };

        Assert.True(InstructionReaderPage.ApplyNames(pages, new[] { "Главный экран", "  ", "" }, out var problem));

        Assert.Equal("", problem);
        Assert.Equal("Главный экран", pages[0].Name);
        Assert.Equal("Шапка таблицы", pages[1].Name);
        Assert.Equal("Оставить как есть", pages[2].Name);
    }

    [Fact]
    public void Список_длиннее_документа_отвергается_целиком()
    {
        // Молча разложить имена не по своим страницам хуже, чем отказаться: человек увидит
        // «Главный экран» на карте входов и поверит ей.
        var pages = new List<InstructionReaderPage.Page> { new() { Name = "Было" } };

        Assert.False(InstructionReaderPage.ApplyNames(pages, new[] { "Раз", "Два" }, out var problem));

        Assert.Equal("Было", pages[0].Name);
        Assert.Contains("от другого документа", problem);
    }

    [Fact]
    public void Короткий_список_именует_начало_и_не_трогает_хвост()
    {
        var pages = new List<InstructionReaderPage.Page> { new() { Name = "А" }, new() { Name = "Б" } };

        Assert.True(InstructionReaderPage.ApplyNames(pages, new[] { "Титул" }, out _));

        Assert.Equal("Титул", pages[0].Name);
        Assert.Equal("Б", pages[1].Name);
    }

    [Fact]
    public void Вшитый_исходник_даёт_ссылку_скачать_и_не_ломает_допуск()
    {
        var doc = new InstructionReaderPage.Document { Title = "ПЖ", SourceName = "инструкция.pdf" };
        doc.Pages.Add(new InstructionReaderPage.Page { Name = "Титул", Text = "текст", Image = "data:image/jpeg;base64,AA==" });
        doc.SourcePdf = MinimalPdf();

        var html = InstructionReaderPage.Build(doc);

        Assert.Contains("Скачать исходный PDF", html);
        Assert.Contains("download=\"инструкция.pdf\"", html);
        Assert.True(InstructionHtmlPolicy.IsAllowed(Encoding.UTF8.GetBytes(html), out var reason), reason);
    }

    [Fact]
    public void Без_исходника_ссылки_нет_и_страница_выглядит_законченной()
    {
        var doc = new InstructionReaderPage.Document { Title = "ПЖ", SourceName = "инструкция.pdf" };
        doc.Pages.Add(new InstructionReaderPage.Page { Name = "Титул", Text = "текст", Image = "data:image/jpeg;base64,AA==" });

        var html = InstructionReaderPage.Build(doc);

        Assert.DoesNotContain("Скачать", html);
        Assert.DoesNotContain("application/pdf", html);
    }

    private static byte[] MinimalPdf()
    {
        // Настоящий PDF, а не огрызок: допуск справедливо отвергает всё, что не разбирается.
        using var document = new PdfDocument();
        document.AddPage();
        using var stream = new MemoryStream();
        document.Save(stream, false);
        return stream.ToArray();
    }
}
