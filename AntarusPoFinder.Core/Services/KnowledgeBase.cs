using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace AntarusPoFinder.Core.Services;

/// <summary>Одна статья базы знаний.</summary>
public sealed record KnowledgeArticle(string Path, string Section, string Title, int Order)
{
    /// <summary>Как статья называется в списке вместе с разделом. Для поиска и для подсказок.</summary>
    public string FullName => Section.Length == 0 ? Title : Section + " · " + Title;
}

/// <summary>
/// База знаний — вики предприятия: где брать прошивки, как залить, что делать при такой-то аварии.
///
/// Устроена предельно просто и НАМЕРЕННО: это папка с файлами Markdown на общем диске, рядом с
/// наклейками и паспортами (<c>&lt;диск&gt;\Конфиг\База знаний</c>). Ни базы, ни синхронизации, ни
/// модерации. Причины две. Первая — такая вики начинает работать в день, когда в папку положили
/// первый файл, а не в день, когда дописали редактор и права. Вторая — файл на общем диске может
/// править кто угодно и чем угодно, хоть Блокнотом, и правка сразу видна всем; за таблицей в базе
/// такого не бывает.
///
/// Подпапки — разделы. Имя файла — имя статьи, если в самом файле нет заголовка первой строкой.
/// Числовой префикс в имени («10 Где брать прошивки.md») задаёт порядок и в названии не
/// показывается: иначе порядок статей был бы алфавитным, а в алфавите «Авария» идёт раньше
/// «Начало работы».
/// </summary>
public static class KnowledgeBase
{
    public const string DefaultSubfolder = @"Конфиг\База знаний";

    /// <summary>Расширения, которые считаются статьями. Markdown и обычный текст: первое — чтобы
    /// можно было оформить, второе — чтобы можно было не оформлять.</summary>
    public static readonly string[] Extensions = { ".md", ".txt" };

    public static string? FolderFor(string? diskRoot, string? configured) =>
        SharedFolderPath.Resolve(diskRoot, configured, DefaultSubfolder);

    /// <summary>Все статьи в папке, вместе с вложенными. Недоступная папка — пустой список, а не
    /// исключение: общий диск отваливается регулярно, и страница базы знаний из-за этого падать не
    /// должна.</summary>
    public static IReadOnlyList<KnowledgeArticle> List(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return Array.Empty<KnowledgeArticle>();

        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(f => Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Array.Empty<KnowledgeArticle>();
        }

        return files
            .Select(file => Describe(folder, file))
            .OrderBy(a => a.Section, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(a => a.Order)
            .ThenBy(a => a.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static KnowledgeArticle Describe(string root, string file)
    {
        var relative = Path.GetRelativePath(root, file);
        var section = Path.GetDirectoryName(relative) ?? "";
        section = section.Replace(Path.DirectorySeparatorChar, '/');

        var (order, name) = SplitOrder(Path.GetFileNameWithoutExtension(file));
        return new KnowledgeArticle(file, section, Heading(file) ?? name, order);
    }

    /// <summary>Числовой префикс имени файла. Разделителем считается пробел, точка или дефис:
    /// «10 Начало», «10. Начало», «10-Начало» — одно и то же намерение.</summary>
    internal static (int Order, string Name) SplitOrder(string fileName)
    {
        var text = fileName.TrimStart();
        var digits = text.TakeWhile(char.IsAsciiDigit).Count();
        if (digits == 0 || digits >= text.Length) return (int.MaxValue, fileName.Trim());

        var rest = text[digits..];
        if (rest[0] is not (' ' or '.' or '-' or '_')) return (int.MaxValue, fileName.Trim());

        if (!int.TryParse(text[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out var order))
            return (int.MaxValue, fileName.Trim());

        var name = rest.TrimStart(' ', '.', '-', '_');
        return name.Length == 0 ? (order, fileName.Trim()) : (order, name);
    }

    /// <summary>Заголовок из первой непустой строки, если она оформлена как заголовок Markdown.
    /// Читается только начало файла: статья может оказаться большой, а нужна одна строка.</summary>
    private static string? Heading(string file)
    {
        try
        {
            using var reader = new StreamReader(file);
            for (var i = 0; i < 10; i++)
            {
                var line = reader.ReadLine();
                if (line is null) return null;
                var text = line.Trim();
                if (text.Length == 0) continue;
                if (!text.StartsWith("#", StringComparison.Ordinal)) return null;
                var heading = text.TrimStart('#').Trim();
                return heading.Length == 0 ? null : heading;
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Текст статьи. Нечитаемый файл — пустая строка: отсутствие одной статьи не повод
    /// ронять всю страницу.</summary>
    public static string Read(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "";
        }
    }

    /// <summary>Статьи, подходящие под запрос. Ищем и по названию, и по тексту: человек помнит
    /// либо как статья называется, либо слово из неё, и заранее неизвестно, что именно.</summary>
    public static IReadOnlyList<KnowledgeArticle> Search(IEnumerable<KnowledgeArticle> articles, string query)
    {
        ArgumentNullException.ThrowIfNull(articles);
        var needle = Normalize(query);
        if (needle.Length == 0) return articles.ToList();

        return articles
            .Where(a => Normalize(a.FullName).Contains(needle, StringComparison.Ordinal)
                        || Normalize(Read(a.Path)).Contains(needle, StringComparison.Ordinal))
            .ToList();
    }

    /// <summary>«Ё» и регистр не должны мешать найти статью: в заголовках его пишут, в запросе —
    /// почти никогда.</summary>
    internal static string Normalize(string? text) =>
        (text ?? "").ToLowerInvariant().Replace('ё', 'е').Trim();
}
