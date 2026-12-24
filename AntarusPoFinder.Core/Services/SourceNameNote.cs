using System;
using System.IO;
using System.Linq;

namespace AntarusPoFinder.Core.Services;

/// <summary>ОТКУДА ПРИШЛА ПРОШИВКА — ПО СОБСТВЕННОЙ ПОМЕТКЕ ИМПОРТА, А НЕ ПО ПОДБОРУ.
///
/// Подбор исходного имени по содержимому (<see cref="SourceNameMatcher"/>) устроен так: взять файл
/// из библиотеки и найти на старом диске файл ровно с таким же содержимым. Для сотен прошивок это
/// не работает и работать не может — на старом диске они лежат НЕ РОССЫПЬЮ, а записями внутри
/// архивов (.rar/.zip), тогда как в библиотеке хранится уже распакованный файл. Россыпью такого
/// файла нет вовсе, значит и пары по длине с расширением быть не может.
///
/// Но искать и не надо: импорт, которым прошивки заводили, записал ответ прямо в описание версии —
/// строкой вида
/// <code>Источник: 1. ПЖ\1.1. Антарус 2.0\SMH4\…\пж_smh4_v4.31.18.pass.zip → пж_smh4_v4.31.18.pass.psl</code>
/// Слева — путь от корня старого диска до файла (часто архива), справа после стрелки — имя записи
/// внутри него. Это точный ответ, а не вероятностный, и диск для него не нужен вовсе.
///
/// <b>Почему пометка без стрелки и без расширения отвергается.</b> Встречается и такое:
/// <code>Источник: Antarus Finder\ПО\ПЖ\2.0\SMH4\1.0.0004.0002</code>
/// Это не исходный файл, а ДРУГАЯ ВЕРСИЯ в самой библиотеке: прошивку завели копией соседней.
/// Записать «1.0.0004.0002» в поле «исходное название» значило бы соврать — исходного имени у такой
/// версии нет, она его и не имела.</summary>
public static class SourceNameNote
{
    private const string Marker = "Источник:";

    /// <summary>Путь от корня старого диска и имя исходного файла (запись в архиве, если она
    /// указана). Путь относительный — абсолютный собирает тот, кто знает корень.</summary>
    public sealed record SourceNote(string RelativePath, string Name);

    public static SourceNote? Parse(string? description, string? changelog = null)
        => ParseText(description) ?? ParseText(changelog);

    private static SourceNote? ParseText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r').Trim();
            if (!line.StartsWith(Marker, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = line[Marker.Length..].Trim();
            if (rest.Length == 0) continue;

            // Стрелка бывает двух видов: настоящая «→» и набранная руками «->». Обе значат одно:
            // слева контейнер, справа запись внутри него.
            var arrow = rest.IndexOf('→');
            string path, name;
            if (arrow >= 0)
            {
                path = rest[..arrow].Trim();
                name = rest[(arrow + 1)..].Trim();
            }
            else if (rest.Contains("->", StringComparison.Ordinal))
            {
                var i = rest.IndexOf("->", StringComparison.Ordinal);
                path = rest[..i].Trim();
                name = rest[(i + 2)..].Trim();
            }
            else
            {
                path = rest;
                // Без стрелки имя берём из пути — но только если путь ведёт к ФАЙЛУ. Ссылка на
                // папку версии в самой библиотеке исходным названием не является (см. сводку).
                if (!HasExtension(path)) continue;
                name = LastSegment(path);
            }

            if (path.Length == 0 || name.Length == 0) continue;
            if (!HasExtension(name)) continue;
            return new SourceNote(Clean(path), Clean(name));
        }
        return null;
    }

    private static string Clean(string value) => value.Trim().Trim('"', '«', '»', '\'').Trim();

    private static string LastSegment(string path)
    {
        var cut = path.LastIndexOfAny(new[] { '\\', '/' });
        return cut < 0 ? path : path[(cut + 1)..];
    }

    /// <summary>Расширение «на глаз», без обращения к диску: точка в последнем сегменте, после неё
    /// от одного до шести знаков без разделителей. <see cref="Path.GetExtension"/> здесь не годится —
    /// он честно вернёт «.0002» у папки версии «1.0.0004.0002», и ссылка на соседнюю версию
    /// проехала бы как имя файла.</summary>
    private static bool HasExtension(string path)
    {
        var segment = LastSegment(path);
        var dot = segment.LastIndexOf('.');
        if (dot <= 0 || dot == segment.Length - 1) return false;
        var ext = segment[(dot + 1)..];
        return ext.Length <= 6 && ext.All(char.IsLetterOrDigit) && ext.Any(char.IsLetter);
    }
}
