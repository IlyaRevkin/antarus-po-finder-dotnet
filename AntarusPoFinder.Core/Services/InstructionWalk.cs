using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AntarusPoFinder.Core.Services;

/// <summary>
/// Обход библиотеки: найти все PDF в слотах «Инструкция» и сделать из каждого интерактивную
/// страницу рядом с ним.
///
/// Три правила, из которых всё остальное следует.
///
/// 1. <b>Только добавлять.</b> Существующий файл не перезаписывается никогда — ни PDF, ни ранее
///    собранный HTML. Библиотека прошивок это рабочие данные конторы, и «я думал, он старый» не
///    является оправданием. Чтобы пересобрать — удалить руками.
/// 2. <b>Заглушки пропускаются.</b> «Инструкция в разработке» лежит в сотне мест одним и тем же
///    файлом: делать из неё интерактивную страницу значит засорить библиотеку сотней копий
///    пустышки по десять мегабайт.
/// 3. <b>Сначала показать, потом делать.</b> Прогон по-умолчанию только перечисляет, что будет
///    сделано, и называет итоговый вес. На библиотеке в несколько сотен документов это разница
///    между «посмотрели и передумали» и «засыпали сетевой диск гигабайтами».
/// </summary>
public static class InstructionWalk
{
    public sealed class Item
    {
        public required string Pdf { get; init; }
        public required string Html { get; init; }
        public required long PdfBytes { get; init; }
        public string Skip { get; init; } = "";
        public bool Planned => Skip.Length == 0;
    }

    public const string SlotName = "Инструкция";

    /// <summary>Заглушки, которые незачем превращать в страницы. Сверяется по имени файла без
    /// расширения, регистр не важен: содержимое у них одинаковое, но и имя тоже.</summary>
    private static readonly string[] Placeholders = { "инструкция в разработке", "в разработке", "заглушка" };

    /// <summary>План обхода.</summary>
    /// <param name="root">Корень дерева «ПО».</param>
    /// <param name="outRoot">Куда класть страницы. Пусто — рядом с PDF, в тот же слот. Задано —
    /// в отдельное дерево с той же раскладкой: так результат можно показать человеку целиком,
    /// прежде чем он попадёт в рабочую библиотеку конторы.</param>
    public static IReadOnlyList<Item> Plan(string root, string? outRoot = null)
    {
        var items = new List<Item>();
        foreach (var pdf in Directory.EnumerateFiles(root, "*.pdf", SearchOption.AllDirectories))
        {
            var folder = Path.GetDirectoryName(pdf);
            if (folder is null || !string.Equals(Path.GetFileName(folder), SlotName, StringComparison.OrdinalIgnoreCase))
                continue;

            var html = Path.ChangeExtension(pdf, ".html");
            if (!string.IsNullOrWhiteSpace(outRoot))
            {
                // Та же раскладка в другом дереве: по пути видно, какой версии какого контроллера
                // принадлежит страница, и перенести её потом можно простым копированием.
                var relative = Path.GetRelativePath(root, html);
                html = Path.Combine(outRoot, relative);
            }
            var name = Path.GetFileNameWithoutExtension(pdf).Trim().ToLowerInvariant();
            var skip =
                Placeholders.Any(p => name.Contains(p, StringComparison.Ordinal)) ? "заглушка"
                : File.Exists(html) ? "страница уже есть"
                : "";

            items.Add(new Item
            {
                Pdf = pdf,
                Html = html,
                PdfBytes = new FileInfo(pdf).Length,
                Skip = skip,
            });
        }
        return items;
    }

    /// <summary>Грубая прикидка веса будущей страницы. Нужна ровно для одного: сказать человеку
    /// «получится столько-то гигабайт» ДО того, как они появятся на сетевом диске. Множитель взят
    /// с двух настоящих прогонов (11 МБ из 212 КБ и 17 МБ из 273 КБ), он заведомо приблизителен и
    /// честнее завышать, чем занижать.
    ///
    /// Потолок учитывается обязательно: без него прикидка на живой библиотеке показала пять
    /// гигабайт там, где выйдет меньше двух, — то есть пугала ровно тем, от чего потолок и
    /// защищает.</summary>
    public static long GuessHtmlBytes(long pdfBytes, long maxBytes = InstructionBudget.DefaultMaxBytes)
        => Math.Min(pdfBytes * 55, maxBytes);
}
