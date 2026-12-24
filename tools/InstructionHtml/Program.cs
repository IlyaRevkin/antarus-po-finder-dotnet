using System.Text;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tools.InstructionHtml;

// ОБЫЧНАЯ ИНСТРУКЦИЯ → ИНТЕРАКТИВНАЯ СТРАНИЦА.
//
//   instruction-html --in <документ> --out <файл или папка>
//                    [--title «Заголовок»] [--subtitle «Подзаголовок»] [--version 4.36.4]
//                    [--panel <файл.json>] [--width 1600] [--page-bytes 300000]
//                    [--report <файл>] [--no-images] [--no-source-pdf]
//
// ОСНОВНОЙ ВХОД — PDF. Страница собирается по образцу лаборатории: каждая страница документа
// кладётся внутрь картинкой, её текстовый слой — строкой для поиска, имена разделов берутся из
// закладок PDF. На выходе одна самодостаточная читалка: поиск с подсветкой контекста, список
// страниц, лист с зумом, печать. Описание макета панели (panel.json) подхватывается, если лежит
// рядом с PDF; нет его — страница состоит из одной читалки, и это законченный результат.
//
// .docx принимается как ВТОРИЧНЫЙ вход и собирается иначе — текстом с таблицами
// (DocxInstructionReader). Этот путь не развивается, он остаётся для документов, которых в PDF
// никогда не было.
//
// Результат ВСЕГДА проверяется InstructionHtmlPolicy.IsAllowed: страница, которую нельзя выложить,
// не имеет смысла, поэтому при непрохождении файл не пишется вовсе, а код возврата 3.
//
// Отчёт пишется своим кодом в UTF-8 (--report): перенаправление консоли в PowerShell даёт UTF-16
// либо кодовую страницу консоли, и русские имена разделов приезжают нечитаемыми.

static int Usage()
{
    Console.Error.WriteLine("instruction-html --in <документ> --out <файл|папка> [--title T] [--subtitle S]"
        + " [--version V] [--panel <файл.json>] [--width 1600] [--page-bytes 300000]"
        + " [--report <файл>] [--no-images] [--no-source-pdf]");
    return 2;
}

string? input = null, output = null, title = null, subtitle = null, version = null, panelPath = null, report = null;
var width = 1600;
var pageBytes = 300_000;
var images = true;
var embedPdf = true;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--no-images": images = false; break;
        case "--no-source-pdf": embedPdf = false; break;
        case "--in": case "--out": case "--title": case "--subtitle": case "--version":
        case "--panel": case "--report": case "--width": case "--page-bytes":
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i])) return Usage();
            switch (args[i - 1])
            {
                case "--in": input = args[i]; break;
                case "--out": output = args[i]; break;
                case "--title": title = args[i]; break;
                case "--subtitle": subtitle = args[i]; break;
                case "--version": version = args[i]; break;
                case "--panel": panelPath = args[i]; break;
                case "--report": report = args[i]; break;
                case "--width": if (!int.TryParse(args[i], out width) || width is < 400 or > 4000) return Usage(); break;
                default: if (!int.TryParse(args[i], out pageBytes) || pageBytes < 20_000) return Usage(); break;
            }
            break;
        default: return Usage();
    }
}

if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(output)) return Usage();
if (!File.Exists(input)) { Console.Error.WriteLine($"Документа нет или он недоступен: {input}"); return 2; }

var lines = new List<string>();
void Say(string line) { Console.WriteLine(line); lines.Add(line); }

var extension = Path.GetExtension(input).ToLowerInvariant();
string html;
var version4 = version ?? "";

try
{
    switch (extension)
    {
        case ".pdf":
        {
            var source = PdfSource.Read(input, new PdfSource.Options { Width = width, TargetBytes = pageBytes }, Say);
            var doc = new InstructionReaderPage.Document
            {
                Title = title ?? (source.Title.Length > 0 ? source.Title : Path.GetFileNameWithoutExtension(input)),
                Subtitle = subtitle ?? "",
                Version = version4,
                SourceName = Path.GetFileName(input),
                SourceHash = InstructionPage.Sha256(File.ReadAllBytes(input)),
                Tool = "Собрано instruction-html",
            };
            doc.Pages.AddRange(source.Pages);

            // Исходный PDF ссылкой «скачать»: человеку у шкафа без сети нужно уметь отдать файл
            // дальше. Вшивается только то, что само проходит допуск для PDF — иначе страница
            // целиком перестала бы его проходить, и причина была бы неочевидной.
            if (embedPdf)
            {
                var pdfBytes = File.ReadAllBytes(input);
                if (InstructionPdfPolicy.IsAllowed(pdfBytes))
                {
                    doc.SourcePdf = pdfBytes;
                    Say($"Исходный PDF вшит для скачивания: {pdfBytes.Length / 1024} КБ");
                }
                else Say("Внимание: исходный PDF не проходит допуск и не вшит — страница собрана без ссылки «скачать»");
            }

            // Готовые имена страниц рядом с документом — «<имя>.names.txt», по строке на
            // страницу. Закладок в наших PDF нет, и без такого списка оглавление собирается из
            // шапок таблиц.
            var namesPath = Path.ChangeExtension(input, null) + ".names.txt";
            if (File.Exists(namesPath))
            {
                var nameLines = File.ReadAllLines(namesPath);
                if (!InstructionReaderPage.ApplyNames(doc.Pages, nameLines, out var namesProblem))
                { Console.Error.WriteLine(namesProblem); return 2; }
                Say($"Имена страниц взяты из списка: {nameLines.Count(x => x.Trim().Length > 0)} из {doc.Pages.Count}");
            }

            // Макет панели рядом с документом — «<имя>.panel.json». Явный --panel важнее.
            panelPath ??= Path.ChangeExtension(input, null) + ".panel.json";
            doc.Panel = InstructionReaderPage.ReadPanel(panelPath, out var panelProblem);
            if (doc.Panel is not null)
            {
                if (doc.Panel.SourcePage > doc.Pages.Count)
                { Console.Error.WriteLine($"В panel.json указана страница {doc.Panel.SourcePage}, а их всего {doc.Pages.Count}"); return 2; }
                Say($"Макет панели: {doc.Panel.Zones.Count} зон со страницы {doc.Panel.SourcePage}");
            }
            else if (panelProblem.Length > 0) { Console.Error.WriteLine(panelProblem); return 2; }
            else Say("Макета панели нет (panel.json не найден) — собрана одна читалка");

            Say($"Страниц {doc.Pages.Count}, закладок {source.Bookmarks}, имена без закладок взяты из текста");
            foreach (var warning in source.Warnings.Distinct()) Say("Внимание: " + warning);
            html = InstructionReaderPage.Build(doc);
            break;
        }
        case ".docx":
        {
            // Вторичный путь: текст с таблицами, без картинок страниц. Не развивается.
            var read = DocxInstructionReader.Read(input, new DocxInstructionReader.Options
            { Images = images, Title = title, Version = version4 });
            read.Page.Tool = "Собрано instruction-html";
            read.Page.Subtitle = subtitle ?? read.Page.Subtitle;
            Say($"Вторичный путь (.docx): разделов {read.Page.Sections.Count}, абзацев {read.Paragraphs}, "
                + $"таблиц {read.Tables}, картинок {read.Images}");
            foreach (var warning in read.Warnings.Distinct()) Say("Внимание: " + warning);
            if (read.Page.Sections.Count == 0)
            { Console.Error.WriteLine("В документе не нашлось ни одного раздела — разбирать нечего"); return 3; }
            html = InstructionPage.Build(read.Page);
            break;
        }
        default:
            Console.Error.WriteLine($"Не умею читать {extension}: ожидается .pdf или .docx");
            return 2;
    }
}
catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Документ не читается: {ex.Message}");
    return 2;
}

var payload = new UTF8Encoding(false).GetBytes(html);
Say($"Собрано: {payload.Length / 1024} КБ");

if (!InstructionHtmlPolicy.IsAllowed(payload, out var reason))
{
    Console.Error.WriteLine($"Страница не прошла проверку самодостаточности: {reason}");
    Write(report, lines.Append($"ОТКАЗ: {reason}"));
    return 3;
}
Say("Проверка самодостаточности пройдена");

// Папка вместо файла — имя строится каноническим (инструкция_<версия>.html), как у PDF.
var target = output!;
if (Directory.Exists(target) || target.EndsWith(Path.DirectorySeparatorChar) || target.EndsWith('/'))
{
    var name = InstructionNaming.BuildFileName(version4, ".html");
    if (name.Length == 0) name = Path.GetFileNameWithoutExtension(input) + ".html";
    Directory.CreateDirectory(target);
    target = Path.Combine(target, name);
}
else Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);

File.WriteAllBytes(target, payload);
Say($"Записано: {Path.GetFullPath(target)}");
Write(report, lines);
return 0;

static void Write(string? path, IEnumerable<string> lines)
{
    if (string.IsNullOrWhiteSpace(path)) return;
    try { File.WriteAllText(path, string.Join(Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(false)); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    { Console.Error.WriteLine($"Отчёт не записан: {ex.Message}"); }
}
