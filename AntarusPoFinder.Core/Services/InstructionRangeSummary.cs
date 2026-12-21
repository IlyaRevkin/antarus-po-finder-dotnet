using System.Globalization;
using System.Text;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

/// <summary>Одна строка сводки: подряд идущие версии одного шкафа, на которые пишется ОДНА
/// инструкция.</summary>
/// <param name="Count">Сколько версий попало в строку. Не выводится из границ диапазона: внутри
/// «0001–0015» часть номеров может быть уже с инструкцией или откатана, и тогда версий меньше,
/// чем номеров.</param>
public sealed record InstructionRangeRow(
    string GroupName,
    string SubtypeName,
    string CtrlName,
    string Line,
    string FirstVersion,
    string LastVersion,
    int Count,
    bool HasStub,
    string Kind)
{
    /// <summary>Как диапазон читается человеком: «2.4.1321.0001–0015» или просто номер, если
    /// версия одна. Хвост печатается без повторения общей части — её только что назвали.</summary>
    public string VersionRange => FirstVersion == LastVersion
        ? FirstVersion
        : $"{FirstVersion}–{Tail(LastVersion)}";

    private static string Tail(string version)
    {
        var dot = version.LastIndexOf('.');
        return dot < 0 ? version : version[(dot + 1)..];
    }
}

/// <summary>СВОДКА «ЧТО ЕЩЁ НЕ ОПИСАНО» — ДЛЯ РУКОВОДИТЕЛЯ, А НЕ ДЛЯ РАБОТЫ.
///
/// <b>Откуда взялось.</b> Просьба Ильи 21.12.2026: «надо сделать выгрузку таблицей, прошивки
/// которым нужна инструкция, чтобы отправить руководителю чтобы у него было понимание. Причём
/// нужно объединить и отображать объединённо: те же НГР XL 2.4.1321.0001 до 2.4.1321.0015, там
/// будет одна инструкция».
///
/// Подробная выгрузка (<see cref="MissingInstructionExport"/>) остаётся как была: она рабочая,
/// по ней пишут документы, и каждая версия в ней нужна отдельной строкой. Но на вопрос «сколько
/// работы осталось» она отвечает неверно — пятнадцать версий одной линейки это ПЯТНАДЦАТЬ строк
/// и ОДНА инструкция. Руководитель, глядя на такую таблицу, видит объём в пятнадцать раз больше
/// настоящего.
///
/// <b>Что считается одной инструкцией.</b> Совпадают тип, подтип, контроллер и линейка версии —
/// то есть всё, кроме последнего числа (у «2.4.1321.0015» линейка «2.4.1321»). Последнее число —
/// номер сборки внутри линейки, и именно он меняется от заливки к заливке, пока устройство то же
/// самое. ОПЦ держатся отдельно от обычных версий: это разные документы.
///
/// <b>Почему разрывы не склеиваются.</b> Если в линейке описаны 0001–0005, а не описаны
/// 0006–0008 и 0012, это ДВА разных пробела, а не один «0006–0012»: во втором случае таблица
/// обещала бы работу, которой нет, и прятала бы, что между ними документ уже написан.</summary>
public static class InstructionRangeSummary
{
    public const char Separator = MissingInstructionExport.Separator;

    public static List<InstructionRangeRow> Group(IEnumerable<MissingInstructionEntry> entries)
    {
        var rows = new List<InstructionRangeRow>();

        var groups = entries
            .Select(entry => new
            {
                entry.HasStub,
                Version = entry.Version,
                Number = FwVersionNumber.Parse(entry.Version.VersionRaw),
            })
            .GroupBy(item => (
                item.Version.GroupName,
                item.Version.SubtypeName,
                item.Version.CtrlName,
                item.Version.IsOpc,
                Line: LineOf(item.Version.VersionRaw, item.Number)));

        foreach (var group in groups)
        {
            // Внутри линейки — по номеру сборки. У версии, номер которой разобрать не удалось
            // (старое или ручное имя папки), склейки не будет: такая строка останется сама по
            // себе, и это честнее, чем приписать её к соседнему диапазону по виду имени.
            var ordered = group
                .OrderBy(item => item.Number?.SwVersion ?? int.MaxValue)
                .ThenBy(item => item.Version.VersionRaw, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var start = 0;
            for (var i = 0; i < ordered.Count; i++)
            {
                var last = i == ordered.Count - 1;
                var breaks = last || !Adjacent(ordered[i].Number, ordered[i + 1].Number);
                if (!breaks) continue;

                var slice = ordered.GetRange(start, i - start + 1);
                rows.Add(new InstructionRangeRow(
                    group.Key.GroupName,
                    group.Key.SubtypeName,
                    group.Key.CtrlName,
                    group.Key.Line,
                    slice[0].Version.VersionRaw,
                    slice[^1].Version.VersionRaw,
                    slice.Count,
                    // Заглушка засчитывается, если она есть хотя бы у одной версии диапазона:
                    // документ пишется один, и достаточно одного места, где его начали.
                    slice.Any(item => item.HasStub),
                    group.Key.IsOpc ? "ОПЦ" : "Обычная"));
                start = i + 1;
            }
        }

        return rows
            .OrderBy(r => r.GroupName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(r => r.SubtypeName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(r => r.CtrlName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(r => r.FirstVersion, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Линейка версии — всё, кроме последнего числа. Для неразобранного номера линейкой
    /// становится само имя: такая версия ни с чем не объединится, но и не потеряется.</summary>
    private static string LineOf(string raw, FwVersionNumber? number)
    {
        if (number is null) return raw ?? "";
        return $"{number.EqPrefix}.{number.SubPrefix}.{number.HwVersion:D4}";
    }

    private static bool Adjacent(FwVersionNumber? left, FwVersionNumber? right) =>
        left is not null && right is not null && right.SwVersion == left.SwVersion + 1;

    /// <summary>Таблица для письма. Тот же формат, что у подробной выгрузки (точка с запятой и
    /// кавычки), чтобы оба файла открывались одинаково и в Excel, и в Таблицах.</summary>
    public static string Build(IEnumerable<InstructionRangeRow> rows)
    {
        var text = new StringBuilder();
        AppendRow(text, new[] { "Тип", "Подтип", "Контроллер", "Линейка", "Версии",
            "Версий в диапазоне", "Начата (есть заглушка)", "Вид версии" });
        var total = 0;
        foreach (var row in rows)
        {
            total += row.Count;
            AppendRow(text, new[] { row.GroupName, row.SubtypeName, row.CtrlName, row.Line,
                row.VersionRange, row.Count.ToString(CultureInfo.InvariantCulture),
                row.HasStub ? "Да" : "Нет", row.Kind });
        }

        // Итог строкой в самом файле: письмо открывают, чтобы увидеть объём, и считать строки
        // глазами руководитель не обязан.
        AppendRow(text, new[] { "ИТОГО", "", "", "",
            $"инструкций написать: {rows.Count()}", total.ToString(CultureInfo.InvariantCulture), "", "" });
        return text.ToString();
    }

    private static void AppendRow(StringBuilder text, IEnumerable<string> cells) =>
        text.AppendJoin(Separator, cells.Select(Escape)).Append('\n');

    private static string Escape(string value) =>
        value.IndexOfAny(new[] { Separator, '"', '\r', '\n' }) < 0
            ? value
            : '"' + value.Replace("\"", "\"\"") + '"';

    /// <summary>Сохранить сводку рядом с подробной выгрузкой, тем же способом: временный файл,
    /// UTF-8 с BOM, затем замена. Ограничения на папку те же (см. MissingInstructionExport.Write):
    /// писать на диск прошивок и в сетевые папки нельзя.</summary>
    public static string Write(string folder, IEnumerable<MissingInstructionEntry> entries, string sourceRoot,
        DateTime exportedAt)
    {
        var output = MissingInstructionExport.RequireLocalOutput(folder, sourceRoot);
        var path = Path.Combine(output, $"Инструкции сводка_{exportedAt:yyyyMMdd_HHmmss}.csv");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, Build(Group(entries)), new UTF8Encoding(true));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return path;
    }
}
