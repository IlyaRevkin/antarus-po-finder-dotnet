using System.Text;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

public class ParamTableTextExportTests
{
    private static ParamTable Table() => new() { Name = "Настройки ПЧ", Manufacturer = "Производитель" };

    private static ParamTableRow Row(string code = "P1", string title = "Частота", string value = "55") => new()
    {
        GroupName = "Двигатель", Code = code, Title = title, Value = value,
        Factory = "50", Unit = "Гц",
    };

    private static string Build(params ParamTableRow[] rows) =>
        ParamTableExport.Build(Table(), rows, ParamTableExportFormat.Txt);

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static string[] TableLines(string text) => Lines(text).Where(l => l.Contains(" | ")).ToArray();

    private static string[] Cells(string line) => line.Split(" | ").Select(c => c.Trim()).ToArray();

    private static string[] DetailLines(string text) => Lines(text).Where(l => l.StartsWith("    ")).ToArray();

    [Fact]
    public void Text_AlignsCyrillicColumnsAndKeepsDocumentHeader()
    {
        var first = Row();
        var second = Row("P100-20", "Канал команды запуска", "");
        second.ValueState = ParamValueState.OnSite;

        var text = Build(first, second);

        Assert.StartsWith("# Настройки ПЧ\n# Производитель\n# Выгружено ", text);
        Assert.DoesNotContain("\t", text);
        Assert.DoesNotContain(";", text);
        var lines = TableLines(text);
        Assert.Equal(3, lines.Length);
        Assert.Equal(new[] { "Группа", "Код", "Параметр", "Значение", "Заводское", "Ед." }, Cells(lines[0]));
        Assert.Equal(new[] { "Двигатель", "P1", "Частота", "55", "50", "Гц" }, Cells(lines[1]));
        Assert.Equal("снимается по месту", Cells(lines[2])[3]);
        var boundaries = lines[0].Select((ch, index) => (ch, index)).Where(p => p.ch == '|').Select(p => p.index).ToArray();
        Assert.All(lines, line =>
        {
            Assert.Equal(lines[0].Length, line.Length);
            Assert.Equal(boundaries, line.Select((ch, index) => (ch, index)).Where(p => p.ch == '|').Select(p => p.index));
        });
    }

    [Fact]
    public void Text_LongDescriptionWrapsByWordsUnderItsOwnRow()
    {
        var first = Row();
        first.Description = string.Join(" ", Enumerable.Repeat("Перед пуском проверить направление вращения двигателя.", 30));
        var text = Build(first, Row("P2", "Следующий параметр"));

        Assert.Contains("  Описание:\n", text);
        var description = DetailLines(text);
        Assert.True(description.Length > 10);
        Assert.Equal(first.Description, string.Join(" ", description.Select(l => l.Trim())));
        Assert.All(Lines(text), line => Assert.True(line.Length <= 113, line));
        var nextRow = text.IndexOf("P2", StringComparison.Ordinal);
        Assert.True(text.LastIndexOf(description[^1], StringComparison.Ordinal) < nextRow);
        Assert.Equal("Следующий параметр", Cells(TableLines(text)[^1])[2]);
    }

    [Fact]
    public void Text_UnbrokenDescriptionIsWrappedWithoutTruncation()
    {
        var row = Row();
        row.Description = new string('Я', 5000);

        var text = Build(row);

        Assert.Equal(row.Description, string.Concat(DetailLines(text).Select(l => l.Trim())));
        Assert.All(Lines(text), line => Assert.True(line.Length <= 113, line));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r")]
    [InlineData("\r\n")]
    public void Text_PreservesParagraphsAndNormalizesTabs(string newline)
    {
        var row = Row(title: "Канал\tкоманд" + newline + "Пуск");
        row.Description = "Первый\tабзац" + newline + newline + "Второй абзац; режим \"Авто\"";

        var text = Build(row);

        Assert.DoesNotContain("\t", text);
        Assert.DoesNotContain("\r", text);
        Assert.Contains("    Первый абзац\n    \n    Второй абзац; режим \"Авто\"\n", text);
        var lines = TableLines(text);
        Assert.Equal("Канал команд", Cells(lines[1])[2]);
        Assert.Equal("Пуск", Cells(lines[2])[2]);
        Assert.Equal("", Cells(lines[2])[1]);
        Assert.Equal("", Cells(lines[2])[3]);
    }

    [Fact]
    public void Text_LongCoreCellsHaveBoundedWidthAndKeepAllCharacters()
    {
        var row = Row();
        row.GroupName = new string('Г', 65);
        row.Code = new string('К', 40);
        row.Title = new string('П', 100);
        row.Value = new string('З', 60);
        row.Factory = new string('Ф', 40);
        row.Unit = new string('Е', 20);
        var expected = new[] { row.GroupName, row.Code, row.Title, row.Value, row.Factory, row.Unit };

        var text = Build(row);

        var lines = TableLines(text);
        Assert.All(lines, line => Assert.Equal(113, line.Length));
        for (var i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], string.Concat(lines.Skip(1).Select(l => Cells(l)[i])));
    }

    [Fact]
    public void Text_NotesAndExtraFieldsKeepContextWithoutFakeParameterValues()
    {
        var note = Row("HIDDEN-CODE", "HIDDEN-TITLE", "HIDDEN-VALUE");
        note.Kind = ParamRowKind.Note;
        note.Description = "В ПЛК выставить частоту 55 Гц";
        note.Applicability = "Для ПЧ №1";
        note.AppliesWhen = "Для 55 Гц";
        note.Extra = ParamRowExtra.Format(new Dictionary<string, string> { ["checker"] = "Илья" });
        var parameter = Row("P2");
        parameter.Purpose = ParamRowPurpose.Service;
        var longTitle = new string('Н', 200);
        var longValue = new string('Д', 400);
        parameter.Extra = ParamRowExtra.Format(new Dictionary<string, string> { ["long"] = longValue });
        var columns = new[]
        {
            new ParamTableColumn { Key = "checker", Title = "Кем проверено" },
            new ParamTableColumn { Key = "long", Title = longTitle },
        };

        var text = ParamTableExport.Build(Table(), new[] { note, parameter }, ParamTableExportFormat.Txt, columns);

        Assert.Equal(new[] { "Двигатель", "", "", "", "", "" }, Cells(TableLines(text)[1]));
        Assert.DoesNotContain("HIDDEN", text);
        Assert.Contains("  Применимость:\n    Для ПЧ №1\n", text);
        Assert.Contains("  Условие:\n    Для 55 Гц\n", text);
        Assert.Contains("  Описание:\n    В ПЛК выставить частоту 55 Гц\n", text);
        Assert.Contains("  Кем проверено:\n    Илья\n", text);
        Assert.Contains("  Назначение:\n    " + ParamPurposes.Label(parameter.Purpose), text);
        Assert.Contains(longTitle + ":", string.Concat(Lines(text).Where(l => l.StartsWith("  ") && !l.StartsWith("    ")).Select(l => l.Trim())));
        Assert.Contains(longValue, string.Concat(DetailLines(text).Select(l => l.Trim())));
        Assert.All(Lines(text), line => Assert.True(line.Length <= 113, line));
    }

    [Fact]
    public void Text_EmptyTableKeepsHeaderAndSanitizesDocumentMetadata()
    {
        var table = new ParamTable { Name = "Настройки\tПЧ\r\nВерсия 2", Manufacturer = "Завод\rМосква" };

        var text = ParamTableExport.Build(table, Array.Empty<ParamTableRow>(), ParamTableExportFormat.Txt);

        Assert.StartsWith("# Настройки ПЧ / Версия 2\n# Завод / Москва\n# Выгружено ", text);
        Assert.Single(TableLines(text));
        Assert.Equal(new[] { "Группа", "Код", "Параметр", "Значение", "Заводское", "Ед." }, Cells(TableLines(text)[0]));
    }

    [Theory]
    [InlineData(ParamTableExportFormat.Csv, ".csv")]
    [InlineData(ParamTableExportFormat.Txt, ".txt")]
    public void Write_UsesUtf8BomAndPreservesCyrillic(ParamTableExportFormat format, string extension)
    {
        var folder = Path.Combine(Path.GetTempPath(), "param-text-export-" + Guid.NewGuid());
        try
        {
            var row = Row();
            row.Description = "Проверить пуск; режим \"Авто\"";

            var path = ParamTableExport.Write(folder, Table(), new[] { row }, format);

            Assert.Equal("Настройки ПЧ" + extension, Path.GetFileName(path));
            var bytes = File.ReadAllBytes(path);
            Assert.Equal(new byte[] { 0xef, 0xbb, 0xbf }, bytes.Take(3));
            var text = new UTF8Encoding(false, true).GetString(bytes, 3, bytes.Length - 3);
            Assert.Contains("Настройки ПЧ", text);
            Assert.Contains("Производитель", text);
            Assert.Contains("Частота", text);
            Assert.Contains(format == ParamTableExportFormat.Csv ? "\"Проверить пуск; режим \"\"Авто\"\"\"" : row.Description, text);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }
}
