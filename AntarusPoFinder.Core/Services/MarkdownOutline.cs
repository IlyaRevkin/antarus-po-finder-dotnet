using System;
using System.Collections.Generic;
using System.Linq;

namespace AntarusPoFinder.Core.Services;

/// <summary>Что это за кусок статьи.</summary>
public enum MarkdownBlockKind
{
    Paragraph,
    Heading,
    ListItem,
    Code,
    Quote,
    Rule,
}

/// <summary>Кусок статьи: абзац, заголовок, пункт списка, блок кода.</summary>
public sealed record MarkdownBlock(MarkdownBlockKind Kind, string Text, int Level = 0, bool Numbered = false);

/// <summary>Кусок строки: обычный текст, выделенный, код или ссылка.</summary>
public enum MarkdownSpanKind { Text, Bold, Italic, Code, Link }

public sealed record MarkdownSpan(MarkdownSpanKind Kind, string Text, string Target = "");

/// <summary>
/// Разбор Markdown ровно в том объёме, в каком его пишут люди в заметке на общем диске:
/// заголовки, абзацы, списки, выделение, код, ссылки, цитаты, черта.
///
/// Своё, а не библиотека, по двум причинам. Во-первых, нужен не HTML, а список кусков, из которых
/// WPF соберёт документ, — любой генератор HTML пришлось бы разбирать обратно. Во-вторых, полный
/// Markdown здесь вреден: таблицы, сноски и вложенные цитаты в заметке «где брать прошивки» никто
/// писать не будет, а поддерживать их пришлось бы вечно.
///
/// Чего нет намеренно: ничего не исполняется и не загружается. Текст статьи — это текст, а не
/// страница; картинок и скриптов здесь нет и не предполагается.
/// </summary>
public static class MarkdownOutline
{
    public static IReadOnlyList<MarkdownBlock> Blocks(string? markdown)
    {
        var blocks = new List<MarkdownBlock>();
        if (string.IsNullOrWhiteSpace(markdown)) return blocks;

        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var paragraph = new List<string>();
        var code = new List<string>();
        var inCode = false;

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            blocks.Add(new MarkdownBlock(MarkdownBlockKind.Paragraph, string.Join(" ", paragraph)));
            paragraph.Clear();
        }

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();

            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (inCode)
                {
                    blocks.Add(new MarkdownBlock(MarkdownBlockKind.Code, string.Join("\n", code)));
                    code.Clear();
                    inCode = false;
                }
                else
                {
                    FlushParagraph();
                    inCode = true;
                }
                continue;
            }

            if (inCode) { code.Add(raw); continue; }

            var text = line.TrimStart();
            if (text.Length == 0) { FlushParagraph(); continue; }

            if (text.StartsWith("#", StringComparison.Ordinal))
            {
                var level = text.TakeWhile(c => c == '#').Count();
                if (level <= 6 && level < text.Length && text[level] == ' ')
                {
                    FlushParagraph();
                    blocks.Add(new MarkdownBlock(MarkdownBlockKind.Heading, text[level..].Trim(), level));
                    continue;
                }
            }

            if (text.Length >= 3 && (text.All(c => c == '-') || text.All(c => c == '*') || text.All(c => c == '_')))
            {
                FlushParagraph();
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Rule, ""));
                continue;
            }

            if (text.StartsWith("> ", StringComparison.Ordinal) || text == ">")
            {
                FlushParagraph();
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Quote, text.Length > 1 ? text[2..].Trim() : ""));
                continue;
            }

            if ((text.StartsWith("- ", StringComparison.Ordinal)
                 || text.StartsWith("* ", StringComparison.Ordinal)
                 || text.StartsWith("+ ", StringComparison.Ordinal)))
            {
                FlushParagraph();
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.ListItem, text[2..].Trim(), Indent(line)));
                continue;
            }

            var digits = text.TakeWhile(char.IsAsciiDigit).Count();
            if (digits > 0 && digits + 1 < text.Length && text[digits] is '.' or ')' && text[digits + 1] == ' ')
            {
                FlushParagraph();
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.ListItem, text[(digits + 2)..].Trim(),
                    Indent(line), Numbered: true));
                continue;
            }

            paragraph.Add(text);
        }

        // Незакрытый блок кода — не повод потерять его содержимое: человек забыл три обратных
        // кавычки, а не попросил спрятать текст.
        if (inCode && code.Count > 0) blocks.Add(new MarkdownBlock(MarkdownBlockKind.Code, string.Join("\n", code)));
        FlushParagraph();
        return blocks;
    }

    /// <summary>Уровень вложенности пункта списка: каждые два пробела — ступень.</summary>
    private static int Indent(string line)
        => line.TakeWhile(c => c == ' ').Count() / 2;

    /// <summary>Разбор строки на куски. Порядок проверок важен: код сильнее выделения, иначе
    /// звёздочка внутри `кода` превратится в курсив.</summary>
    public static IReadOnlyList<MarkdownSpan> Spans(string? text)
    {
        var spans = new List<MarkdownSpan>();
        if (string.IsNullOrEmpty(text)) return spans;

        var plain = new System.Text.StringBuilder();
        void FlushPlain()
        {
            if (plain.Length == 0) return;
            spans.Add(new MarkdownSpan(MarkdownSpanKind.Text, plain.ToString()));
            plain.Clear();
        }

        for (var i = 0; i < text.Length;)
        {
            if (text[i] == '`')
            {
                var close = text.IndexOf('`', i + 1);
                if (close > i)
                {
                    FlushPlain();
                    spans.Add(new MarkdownSpan(MarkdownSpanKind.Code, text[(i + 1)..close]));
                    i = close + 1;
                    continue;
                }
            }

            if (text[i] == '[')
            {
                var closeText = text.IndexOf(']', i + 1);
                if (closeText > i && closeText + 1 < text.Length && text[closeText + 1] == '(')
                {
                    var closeTarget = text.IndexOf(')', closeText + 2);
                    if (closeTarget > closeText)
                    {
                        FlushPlain();
                        spans.Add(new MarkdownSpan(MarkdownSpanKind.Link,
                            text[(i + 1)..closeText], text[(closeText + 2)..closeTarget].Trim()));
                        i = closeTarget + 1;
                        continue;
                    }
                }
            }

            if (Starts(text, i, "**"))
            {
                var close = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (close > i + 1)
                {
                    FlushPlain();
                    spans.Add(new MarkdownSpan(MarkdownSpanKind.Bold, text[(i + 2)..close]));
                    i = close + 2;
                    continue;
                }
            }

            if (text[i] is '*' or '_')
            {
                var marker = text[i];
                var close = text.IndexOf(marker, i + 1);
                if (close > i + 1)
                {
                    FlushPlain();
                    spans.Add(new MarkdownSpan(MarkdownSpanKind.Italic, text[(i + 1)..close]));
                    i = close + 1;
                    continue;
                }
            }

            plain.Append(text[i]);
            i++;
        }

        FlushPlain();
        return spans;
    }

    private static bool Starts(string text, int at, string what)
        => at + what.Length <= text.Length && string.CompareOrdinal(text, at, what, 0, what.Length) == 0;

    /// <summary>Текст статьи без разметки — для поиска и подсказок.</summary>
    public static string PlainText(string? markdown)
        => string.Join(" ", Blocks(markdown)
            .Where(b => b.Kind != MarkdownBlockKind.Rule)
            .Select(b => string.Concat(Spans(b.Text).Select(s => s.Text))));
}
