using System;
using System.Collections.Generic;
using System.Linq;

namespace AntarusPoFinder.Core.Services;

/// <summary>
/// Производитель контроллера — ответ на жалобу владельца от 25.12.2026: «в иерархии после переноса
/// заметил хуйню, там ПЛК210, PLC210 и ОВЕН, и это всё одна хуйня по сути».
///
/// Разобрались: на диске лежат ЧЕТЫРЕ отдельных «контроллера» ОВЕН — «ОВЕН» (у которого модель не
/// проставили, версии 2.1.8001.*), «ОВЕН ПЛК210» (8011.*), «ОВЕН ПР103», «ОВЕН ПР200», — и пятым,
/// в стороне от них, «ПЛК110-60 v2», у которого слова ОВЕН в названии нет вовсе. В списке они
/// стоят вразнобой, и понять, что это один производитель, неоткуда. А «PLC210» латиницей — это
/// вообще не узел дерева, а часть имён файлов проектов CODESYS (<c>KNS_PLC210_v1_6.project</c>).
///
/// Решение владельца: НЕ сливать в кучу. «Пусть будет ОВЕН с модификацией ПР103, ПЛК210 и тп, но
/// я должен видеть, что это разные — как с той же SMH4, SMH5, PIXEL2».
///
/// Поэтому производитель здесь — <b>только способ сгруппировать показ</b>. Он не меняет ни
/// иерархию, ни пути на диске, ни номера версий: ни один файл с места не двигается. В списке
/// контроллеры встают под своим производителем, модели внутри остаются разными — ровно как SMH4 и
/// SMH5 остаются разными внутри Segnetics.
/// </summary>
public static class ControllerVendor
{
    public const string Unknown = "Прочие";

    /// <summary>Производители в том порядке, в каком их показывать. Segnetics первым: на нём
    /// собрано большинство шкафов, и каждый день открывают именно его.</summary>
    public static readonly string[] Order =
    {
        "Segnetics", "ОВЕН", "Siemens", "KINCO", "Schneider Electric", "Systeme Electric",
        "КРУГ", "MS4D", "Matrix", Unknown,
    };

    /// <summary>Приметы в имени контроллера, по которым узнаётся производитель. Список именно
    /// такой, какие имена реально лежат на диске предприятия, — не каталог мировых марок.</summary>
    private static readonly (string[] Marks, string Vendor)[] Rules =
    {
        (new[] { "SMH", "PIXEL", "SEGNETICS", "MS4D" }, "Segnetics"),
        (new[] { "ОВЕН", "OVEN", "ПЛК1", "ПЛК2", "ПР1", "ПР2", "PLC1", "PLC2" }, "ОВЕН"),
        (new[] { "SIEMENS", "S7", "LOGO" }, "Siemens"),
        (new[] { "KINCO" }, "KINCO"),
        (new[] { "SCHNEIDER" }, "Schneider Electric"),
        (new[] { "SYSTEME" }, "Systeme Electric"),
        (new[] { "КРУГ", "KRUG" }, "КРУГ"),
        (new[] { "MATRIX" }, "Matrix"),
    };

    /// <summary>Чей это контроллер. Ничего не угадывает сверх примет: незнакомое имя попадает в
    /// «Прочие», и это честнее, чем приписать его наугад.</summary>
    public static string Of(string? controllerName)
    {
        var name = (controllerName ?? "").Trim().ToUpperInvariant().Replace('Ё', 'Е');
        if (name.Length == 0) return Unknown;

        // MS4D — изделие Segnetics, но буквы «MS» встречаются и в чужих именах, поэтому проверяется
        // целым словом раньше остальных примет.
        if (name == "MS4D") return "MS4D";

        foreach (var (marks, vendor) in Rules)
            if (marks.Any(mark => name.Contains(mark, StringComparison.Ordinal)))
                return vendor;

        return Unknown;
    }

    /// <summary>Как подписать контроллер внутри группы производителя: без повторения названия
    /// самого производителя. «ОВЕН ПЛК210» под заголовком «ОВЕН» читается как «ПЛК210» — так же,
    /// как SMH4 под Segnetics.</summary>
    public static string ShortName(string? controllerName)
    {
        var name = (controllerName ?? "").Trim();
        var vendor = Of(name);
        if (vendor == Unknown) return name;

        if (name.StartsWith(vendor + " ", StringComparison.CurrentCultureIgnoreCase))
        {
            var rest = name[(vendor.Length + 1)..].Trim();
            if (rest.Length > 0) return rest;
        }

        // «ОВЕН» без модели — это не марка в списке моделей, а признак того, что модель не
        // проставили. Так и подписываем, иначе строка «ОВЕН» под заголовком «ОВЕН» выглядит
        // опечаткой.
        if (string.Equals(name, vendor, StringComparison.CurrentCultureIgnoreCase))
            return name + " · модель не указана";

        return name;
    }

    /// <summary>Разложить контроллеры по производителям в порядке показа. Внутри группы — порядок,
    /// в котором их отдали: он уже задан sort_order из справочника.</summary>
    public static IReadOnlyList<(string Vendor, IReadOnlyList<T> Items)> Group<T>(
        IEnumerable<T> controllers, Func<T, string> nameOf)
    {
        ArgumentNullException.ThrowIfNull(controllers);
        ArgumentNullException.ThrowIfNull(nameOf);

        return controllers
            .GroupBy(c => Of(nameOf(c)))
            .OrderBy(g => Array.IndexOf(Order, g.Key) is var i && i >= 0 ? i : Order.Length)
            .ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => (g.Key, (IReadOnlyList<T>)g.ToList()))
            .ToList();
    }
}
