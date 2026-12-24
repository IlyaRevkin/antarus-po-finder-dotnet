using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace AntarusPoFinder.Core.Services;

/// <summary>Разбор .docx на разделы интерактивной инструкции.
///
/// Почему именно docx, а не PDF: в PDF разметки нет вообще — там только буквы с координатами, и
/// «заголовок», «ячейка таблицы», «пункт списка» приходится угадывать по кеглю и отступам, то есть
/// неверно. В .docx всё это уже размечено автором: стили заголовков, настоящие таблицы, нумерация
/// списков. Поэтому исходником считается документ Word, а PDF — запасным путём, по которому
/// страница собирается не из текста, а вокруг вложенного файла
/// (см. tools/InstructionHtml).
///
/// Зависимость не новая: DocumentFormat.OpenXml и так приезжает в Core вместе с ClosedXML, здесь
/// ссылка просто сделана явной.</summary>
public static class DocxInstructionReader
{
    /// <summary>Картинки крупнее этого в страницу не вкладываются: data: раздувает файл вчетверо,
    /// а инструкция должна открываться с телефона у шкафа.</summary>
    public const int MaxImageBytes = 1_500_000;

    public sealed class Options
    {
        public bool Images { get; init; } = true;
        public string? Title { get; init; }
        public string? Version { get; init; }
    }

    public sealed class Result
    {
        public InstructionPage.Document Page { get; } = new();
        /// <summary>Что не доехало: картинки неподдерживаемого формата, слишком крупные и т.п.</summary>
        public List<string> Warnings { get; } = new();
        public int Paragraphs { get; set; }
        public int Tables { get; set; }
        public int Images { get; set; }
    }

    public static Result Read(string path, Options? options = null)
    {
        using var stream = File.OpenRead(path);
        var result = Read(stream, options);
        result.Page.SourceName = Path.GetFileName(path);
        result.Page.SourceHash = InstructionPage.Sha256(File.ReadAllBytes(path));
        return result;
    }

    public static Result Read(Stream stream, Options? options = null)
    {
        var o = options ?? new Options();
        var result = new Result();
        using var word = WordprocessingDocument.Open(stream, false);
        var main = word.MainDocumentPart ?? throw new InvalidDataException("В документе нет основной части");
        var styles = HeadingLevels(main);

        // Первый проход: вытащить абзацы и таблицы в плоский список «уровень + блок».
        var flat = new List<(int Level, string Heading, InstructionPage.Block? Block)>();
        var body = main.Document.Body;
        foreach (var node in body is null ? Enumerable.Empty<OpenXmlElement>() : body.ChildElements.AsEnumerable())
        {
            switch (node)
            {
                case Paragraph p:
                {
                    var level = Level(p, styles);
                    var text = ParagraphText(p);
                    if (level > 0)
                    {
                        if (text.Length > 0) flat.Add((level, text, null));
                        break;
                    }
                    foreach (var image in Images(p, main, o, result))
                        flat.Add((0, "", image));
                    if (text.Length == 0) break;
                    result.Paragraphs++;
                    var listed = p.ParagraphProperties?.NumberingProperties is not null;
                    flat.Add((0, "", new InstructionPage.Block
                    {
                        Kind = listed ? InstructionPage.BlockKind.List : InstructionPage.BlockKind.Paragraph,
                        Text = listed ? "" : text,
                        Items = listed ? new List<string> { text } : new List<string>(),
                    }));
                    break;
                }
                case DocumentFormat.OpenXml.Wordprocessing.Table t:
                {
                    var grid = Grid(t);
                    if (grid.Rows.Count == 0 && grid.Headers.Count == 0) break;
                    result.Tables++;
                    flat.Add((0, "", new InstructionPage.Block { Kind = InstructionPage.BlockKind.Table, Grid = grid }));
                    break;
                }
            }
        }

        // Уровень разделов — самый крупный из встреченных заголовков. Жёстко брать «Заголовок 1»
        // нельзя: в половине инструкций первый уровень занят названием документа или не
        // используется вовсе, и тогда вся страница оказалась бы одним разделом.
        var levels = flat.Where(f => f.Block is null).Select(f => f.Level).ToList();
        var top = levels.Count == 0 ? 1 : levels.Min();
        // Единственный заголовок верхнего уровня — это название документа, а разделы на уровень ниже.
        if (levels.Count(l => l == top) == 1 && levels.Any(l => l > top)) top = levels.Where(l => l > top).Min();

        InstructionPage.Section? current = null;
        var ordinal = 0;
        foreach (var (level, heading, block) in flat)
        {
            if (block is null)
            {
                // Заголовок КРУПНЕЕ разделов — это название документа: разделом он не становится и
                // подзаголовком внутри чужого раздела тоже (иначе название уехало бы в «Общие
                // сведения» и встретилось на странице дважды).
                if (level < top) continue;
                if (level == top)
                {
                    current = new InstructionPage.Section { Heading = heading, Id = InstructionPage.Anchor(heading, ++ordinal) };
                    result.Page.Sections.Add(current);
                }
                else
                {
                    current ??= Intro(result, ref ordinal);
                    current.Blocks.Add(new InstructionPage.Block { Kind = InstructionPage.BlockKind.Subheading, Text = heading });
                }
                continue;
            }
            current ??= Intro(result, ref ordinal);
            // Соседние пункты списка склеиваются в один <ul>: в docx каждый пункт — отдельный абзац.
            if (block.Kind == InstructionPage.BlockKind.List && current.Blocks.Count > 0
                && current.Blocks[^1].Kind == InstructionPage.BlockKind.List)
                current.Blocks[^1].Items.AddRange(block.Items);
            else current.Blocks.Add(block);
        }

        result.Page.Title = Trim(o.Title) ?? Trim(word.PackageProperties.Title)
            ?? result.Page.Sections.FirstOrDefault()?.Heading ?? "Инструкция";
        result.Page.Version = Trim(o.Version) ?? "";
        result.Images = result.Page.Sections.Sum(s => s.Blocks.Count(b => b.Image.Length > 0));
        return result;
    }

    private static InstructionPage.Section Intro(Result result, ref int ordinal)
    {
        var section = new InstructionPage.Section { Heading = "Общие сведения", Id = InstructionPage.Anchor("", ++ordinal) };
        result.Page.Sections.Add(section);
        return section;
    }

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Уровень заголовка по стилю абзаца: 1..9, 0 — не заголовок. Берётся имя стиля
    /// («heading 1», «Заголовок 2»), а не его идентификатор: идентификатор у русского Word может
    /// быть любым, а имя приведено к стандартному.</summary>
    private static int Level(Paragraph p, Dictionary<string, int> styles)
    {
        var id = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        if (id is not null && styles.TryGetValue(id, out var level)) return level;
        var outline = p.ParagraphProperties?.OutlineLevel?.Val?.Value;
        return outline is >= 0 and <= 8 ? outline.Value + 1 : 0;
    }

    private static Dictionary<string, int> HeadingLevels(MainDocumentPart main)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var style in main.StyleDefinitionsPart?.Styles?.Elements<Style>() ?? Enumerable.Empty<Style>())
        {
            var id = style.StyleId?.Value;
            if (id is null) continue;
            var name = style.StyleName?.Val?.Value ?? "";
            foreach (var candidate in new[] { name, id })
            {
                var level = LevelFromName(candidate);
                if (level == 0) continue;
                map[id] = level;
                break;
            }
        }
        return map;
    }

    private static int LevelFromName(string name)
    {
        var lower = name.Trim().ToLowerInvariant();
        foreach (var prefix in new[] { "heading", "заголовок" })
        {
            if (!lower.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var tail = lower[prefix.Length..].Trim();
            return int.TryParse(tail, out var level) && level is >= 1 and <= 9 ? level : 0;
        }
        return 0;
    }

    private static string ParagraphText(OpenXmlElement p)
    {
        var sb = new StringBuilder();
        foreach (var node in p.Descendants())
        {
            switch (node)
            {
                case DocumentFormat.OpenXml.Wordprocessing.Text t: sb.Append(t.Text); break;
                case TabChar: sb.Append(' '); break;
                case Break: sb.Append('\n'); break;
            }
        }
        return Normalize(sb.ToString());
    }

    private static string Normalize(string value) =>
        string.Join("\n", value.Replace('\u00a0', ' ').Split('\n').Select(line => line.Trim())).Trim();

    private static InstructionPage.Table Grid(DocumentFormat.OpenXml.Wordprocessing.Table t)
    {
        var grid = new InstructionPage.Table();
        var rows = t.Elements<TableRow>().ToList();
        foreach (var row in rows)
        {
            var cells = row.Elements<TableCell>()
                .Select(c => string.Join("\n", c.Elements<Paragraph>().Select(ParagraphText).Where(s => s.Length > 0)))
                .ToList();
            if (cells.All(c => c.Length == 0)) continue;
            // Первая строка становится шапкой, если она помечена как повторяющаяся (tblHeader) или
            // набрана жирным: именно так шапку и размечают в Word. Иначе таблица идёт без шапки —
            // выдумывать её из первой строки данных нельзя, строка потеряется.
            if (grid.Headers.Count == 0 && grid.Rows.Count == 0 && IsHeader(row))
                grid.Headers.AddRange(cells);
            else grid.Rows.Add(cells);
        }
        return grid;
    }

    private static bool IsHeader(TableRow row)
    {
        if (row.TableRowProperties?.Elements<TableHeader>().Any() == true) return true;
        var runs = row.Descendants<Run>().ToList();
        return runs.Count > 0 && runs.All(r => r.RunProperties?.Bold is not null);
    }

    private static IEnumerable<InstructionPage.Block> Images(Paragraph p, MainDocumentPart main, Options o, Result result)
    {
        if (!o.Images) yield break;
        foreach (var blip in p.Descendants<DocumentFormat.OpenXml.Drawing.Blip>())
        {
            var id = blip.Embed?.Value;
            if (id is null) continue;
            OpenXmlPart part;
            try { part = main.GetPartById(id); }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or KeyNotFoundException) { continue; }
            if (part is not ImagePart image) continue;
            // В страницу можно вложить только то, что разрешает проверка самодостаточности:
            // PNG и JPEG. Вставленные в Word схемы часто оказываются EMF/WMF — их пропускаем
            // и честно пишем об этом в отчёт, а не подсовываем браузеру картинку, которую он
            // всё равно не покажет.
            var mime = image.ContentType.ToLowerInvariant() switch
            {
                "image/png" => "image/png",
                "image/jpeg" or "image/jpg" => "image/jpeg",
                "image/gif" => "image/gif",
                _ => "",
            };
            if (mime.Length == 0) { result.Warnings.Add($"картинка {image.ContentType} пропущена (в страницу вкладываются только PNG, JPEG и GIF)"); continue; }
            byte[] bytes;
            using (var s = image.GetStream())
            {
                using var buffer = new MemoryStream();
                s.CopyTo(buffer);
                bytes = buffer.ToArray();
            }
            if (bytes.Length > MaxImageBytes)
            { result.Warnings.Add($"картинка {bytes.Length / 1024} КБ пропущена (предел {MaxImageBytes / 1024} КБ)"); continue; }
            yield return new InstructionPage.Block
            {
                Image = "data:" + mime + ";base64," + Convert.ToBase64String(bytes),
                ImageAlt = "Иллюстрация из инструкции",
            };
        }
    }
}
