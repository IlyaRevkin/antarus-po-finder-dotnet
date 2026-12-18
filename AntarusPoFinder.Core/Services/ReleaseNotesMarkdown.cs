using System.Text;
using System.Text.RegularExpressions;

namespace AntarusPoFinder.Core.Services;

/// <summary>Вид куска заметок к релизу.</summary>
public enum ReleaseNotesBlockKind
{
    /// <summary>Обычный абзац. Текст уже склеен из нескольких строк исходника.</summary>
    Paragraph,
    /// <summary>Заголовок раздела («## Поиск по номеру версии»).</summary>
    Heading,
    /// <summary>Картинка: <see cref="ReleaseNotesBlock.Url"/> — куда идти, Text — подпись.</summary>
    Image,
    /// <summary>Горизонтальная черта («---»).</summary>
    Rule,
}

/// <param name="Kind">Что это за кусок.</param>
/// <param name="Text">Текст абзаца/заголовка или подпись картинки (может быть пустой).</param>
/// <param name="Url">Адрес картинки; у остальных видов пусто.</param>
public readonly record struct ReleaseNotesBlock(ReleaseNotesBlockKind Kind, string Text, string Url = "");

/// <summary>Разбор заметок к релизу на куски для показа в окне «Что нового» и в журнале изменений.
///
/// Заметки пишутся в форме GitHub-релиза и показываются в двух местах сразу: на странице релиза
/// (там GitHub сам всё рисует) и внутри программы. Внутри программы они до сих пор выводились
/// простым текстовым полем — значит вставленный в заметки снимок экрана человек видел бы не
/// картинкой, а строкой «![…](…)» посреди текста.
///
/// Полноценный Markdown тут не нужен и намеренно не делается: заметки пишутся простым текстом,
/// разбираются ровно четыре вещи — заголовок раздела, картинка, черта и абзац. Всё остальное
/// остаётся текстом как есть, и это осознанно: непонятую разметку лучше показать человеку, чем
/// проглотить.</summary>
public static class ReleaseNotesMarkdown
{
    // ![подпись](адрес) — картинка занимает всю строку целиком; внутри абзаца картинки не ищем,
    // иначе пришлось бы разрывать текст на части ради того, чего в наших заметках не бывает.
    private static readonly Regex ImageLine = new(@"^!\[(?<alt>[^\]]*)\]\((?<url>[^)\s]+)\)$", RegexOptions.Compiled);

    public static IReadOnlyList<ReleaseNotesBlock> Parse(string? text)
    {
        var blocks = new List<ReleaseNotesBlock>();
        if (string.IsNullOrWhiteSpace(text)) return blocks;

        var paragraph = new StringBuilder();

        void FlushParagraph()
        {
            if (paragraph.Length == 0) return;
            blocks.Add(new ReleaseNotesBlock(ReleaseNotesBlockKind.Paragraph, paragraph.ToString()));
            paragraph.Clear();
        }

        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();

            if (line.Length == 0) { FlushParagraph(); continue; }

            var image = ImageLine.Match(line);
            if (image.Success)
            {
                FlushParagraph();
                blocks.Add(new ReleaseNotesBlock(
                    ReleaseNotesBlockKind.Image,
                    image.Groups["alt"].Value.Trim(),
                    image.Groups["url"].Value));
                continue;
            }

            if (line.Length >= 3 && line.All(c => c == '-'))
            {
                FlushParagraph();
                blocks.Add(new ReleaseNotesBlock(ReleaseNotesBlockKind.Rule, ""));
                continue;
            }

            if (line.StartsWith('#'))
            {
                FlushParagraph();
                blocks.Add(new ReleaseNotesBlock(ReleaseNotesBlockKind.Heading, line.TrimStart('#').Trim()));
                continue;
            }

            if (paragraph.Length > 0) paragraph.Append(' ');
            paragraph.Append(line);
        }

        FlushParagraph();
        return blocks;
    }
}
