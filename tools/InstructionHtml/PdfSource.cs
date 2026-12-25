using AntarusPoFinder.Core.Services;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Outline;

namespace AntarusPoFinder.Tools.InstructionHtml;

/// <summary>Страницы PDF: картинка, текстовый слой и имя раздела.
///
/// Рендером занимается pdfium (пакет PDFtoImage), текстом — PdfPig. Оба нужны именно вместе:
/// pdfium рисует страницу ровно так, как её видит человек, но текст отдаёт плохо, а PdfPig читает
/// текстовый слой и оглавление, но ничего не рисует. Своего разбора PDF здесь нет и быть не должно.
///
/// Живёт в инструменте, а не в ядре: pdfium — нативная библиотека, а приложение собирается одним
/// самодостаточным файлом и нативной зависимости не переживёт.</summary>
internal static class PdfSource
{
    public sealed class Options
    {
        /// <summary>Ширина картинки страницы в пикселях. 1600 — компромисс: мелкий шрифт схем
        /// читается, а страница не превращается в мегабайт.</summary>
        public int Width { get; init; } = 1600;

        /// <summary>К какому весу одной страницы стремимся ДО кодирования в base64. В странице
        /// base64 прибавит примерно треть, поэтому 300 КБ здесь — это те самые «около 400 КБ»
        /// в готовом файле.</summary>
        public int TargetBytes { get; init; } = 300_000;

        /// <summary>Качество JPEG перебирается сверху вниз, пока страница не уложится в вес.
        /// Ниже 40 не опускаемся: дальше портятся именно схемы, ради которых всё и делается.</summary>
        public int[] Quality { get; init; } = { 90, 82, 74, 66, 58, 50, 44, 40 };
    }

    public sealed class Outcome
    {
        public List<InstructionReaderPage.Page> Pages { get; } = new();
        public List<string> Warnings { get; } = new();
        public string Title { get; set; } = "";
        public int Bookmarks { get; set; }
    }

    /// <summary>Сколько страниц в документе. Нужно ДО рендера: по числу страниц раскладывается
    /// потолок веса (см. <see cref="InstructionBudget"/>), а узнать его иначе как открыв документ
    /// нельзя.</summary>
    public static int CountPages(string path)
    {
        using var pig = PdfDocument.Open(path);
        return pig.NumberOfPages;
    }

    public static Outcome Read(string path, Options options, Action<string> log)
    {
        var outcome = new Outcome();
        var texts = new List<string>();
        var names = new Dictionary<int, string>();

        using (var pig = PdfDocument.Open(path))
        {
            outcome.Title = pig.Information.Title ?? "";
            foreach (var page in pig.GetPages())
            {
                string text;
                try { text = ContentOrderTextExtractor.GetText(page) ?? ""; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                { text = ""; outcome.Warnings.Add($"страница {page.Number}: текстовый слой не прочитан ({ex.GetType().Name})"); }
                texts.Add(text);
            }
            // Закладки дают настоящие имена разделов — то же, что человек видит в оглавлении.
            // Их может не быть вовсе: тогда имя возьмётся из первой осмысленной строки страницы.
            if (pig.TryGetBookmarks(out var bookmarks))
                foreach (var node in bookmarks.GetNodes().OfType<DocumentBookmarkNode>())
                    if (node.PageNumber >= 1 && !names.ContainsKey(node.PageNumber))
                        names[node.PageNumber] = node.Title;
            outcome.Bookmarks = names.Count;
        }

        if (texts.Count == 0) throw new InvalidDataException("В PDF нет ни одной страницы");
        if (texts.All(t => t.Trim().Length == 0))
            outcome.Warnings.Add("в PDF нет текстового слоя — поиск по инструкции работать не будет (скан без распознавания)");

        // Байты, а не поток: PDFtoImage закрывает отданный ему поток, и второй страницы уже
        // не будет. Документ и так целиком помещается в памяти — он мерится сотнями килобайт.
        var raw = File.ReadAllBytes(path);
        for (var i = 0; i < texts.Count; i++)
        {
            var number = i + 1;
            var (bytes, quality) = Render(raw, i, options);
            outcome.Pages.Add(new InstructionReaderPage.Page
            {
                Name = InstructionReaderPage.PickName(names.GetValueOrDefault(number), texts[i], number),
                Text = texts[i],
                Image = "data:image/jpeg;base64," + Convert.ToBase64String(bytes),
            });
            log($"  страница {number}/{texts.Count}: {bytes.Length / 1024} КБ, качество {quality}");
        }
        InstructionReaderPage.MarkContinuations(outcome.Pages);
        return outcome;
    }

    private static (byte[] Bytes, int Quality) Render(byte[] pdf, int index, Options options)
    {
        using var bitmap = PDFtoImage.Conversion.ToImage(pdf, index,
            options: new PDFtoImage.RenderOptions(Width: options.Width, WithAspectRatio: true));
        byte[] last = Array.Empty<byte>();
        var quality = options.Quality[^1];
        foreach (var candidate in options.Quality)
        {
            using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, candidate);
            last = data.ToArray();
            quality = candidate;
            if (last.Length <= options.TargetBytes) break;
        }
        return (last, quality);
    }
}
