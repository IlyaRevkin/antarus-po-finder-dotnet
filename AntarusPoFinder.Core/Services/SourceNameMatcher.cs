using System.Security.Cryptography;

namespace AntarusPoFinder.Core.Services;

/// <summary>Один исходный файл из старой раскладки диска: имя, под которым прошивку знает её автор.</summary>
public sealed record SourceFile(string Path, string Name, long Length);

/// <summary>Итог подбора исходного имени для одного файла в «ПО».</summary>
public enum MatchKind
{
    /// <summary>Ни одного файла такого же размера и расширения в старой раскладке нет.</summary>
    NoCandidate,
    /// <summary>Кандидатов несколько и называются они по-разному — выбирать должен человек.</summary>
    Ambiguous,
    /// <summary>Кандидат один (или все одноимённые), но содержимое не совпало.</summary>
    ContentMismatch,
    /// <summary>Имя восстановлено: один кандидат, содержимое совпало побайтово.</summary>
    Matched,
}

/// <summary>Итог подбора. <paramref name="Path"/> заполняется только при <see cref="MatchKind.Matched"/>:
/// по нему карточка откроет папку, где прошивка лежит у своего автора.</summary>
public sealed record MatchResult(MatchKind Kind, string Name, IReadOnlyList<string> Candidates, string Path = "");

/// <summary>
/// ВОССТАНОВЛЕНИЕ ИСХОДНЫХ НАЗВАНИЙ ПРОШИВОК.
///
/// На диск файл ложится переименованным в номер версии (FirmwareNaming.BuildFirmwareFilename), и
/// прежнее имя — «ВЗУ_SMH4_v11.6.3.psl», то самое, под которым прошивку знает её автор, — исчезало
/// бесследно. Столбец fw_versions.source_name завели позже самих прошивок, поэтому у подавляющего
/// большинства записей он пуст, и в Database.cs рядом с ним стоит честная оговорка «задним числом
/// не восстанавливаем: имя на диске уже заменено номером».
///
/// Оговорка оказалась неверной. Файлы в их первоначальном виде никуда не делись — они лежат в
/// корне «Software» рядом с папкой «Antarus Finder», в старой раскладке по типам («1. ПЖ»,
/// «2. КПЧ», «3. ТГР» и так далее). Оттуда их когда-то и перенесли, переименовав копию.
///
/// Сопоставлять по именам нельзя — они как раз и разъехались, в этом вся задача. Сопоставляем по
/// СОДЕРЖИМОМУ, в два приёма:
///
///   1. дешёвый отбор по длине и расширению — он отсекает почти всё и не читает файлы;
///   2. сверка SHA-256 у оставшегося единственного кандидата.
///
/// Второй шаг обязателен: длина у двух сборок одной линейки совпадает нередко, и без сверки
/// содержимого в карточку уехало бы чужое имя — а это ровно та ошибка, которую поле source_name и
/// должно предотвращать. Когда одинаковых по длине файлов несколько и зовутся они по-разному,
/// решение не принимается вовсе: такие случаи уходят в отчёт человеку.
/// </summary>
public sealed class SourceNameMatcher
{
    private readonly Dictionary<string, List<SourceFile>> _bySize = new();

    /// <summary>Файлы мельче этого порога не индексируются: у мелочи длины совпадают слишком часто,
    /// и дешёвый отбор перестаёт быть отбором — каждый такой файл давал бы десятки кандидатов.</summary>
    public const long MinLength = 2048;

    public int Indexed { get; private set; }

    public static string Key(long length, string path) =>
        length.ToString() + "|" + Path.GetExtension(path).ToLowerInvariant();

    public void Add(SourceFile file)
    {
        if (file.Length < MinLength) return;
        var key = Key(file.Length, file.Path);
        if (!_bySize.TryGetValue(key, out var list)) _bySize[key] = list = new List<SourceFile>();
        list.Add(file);
        Indexed++;
    }

    /// <summary>Подобрать исходное имя для файла, лежащего в «ПО». Содержимое читается только у
    /// единственного кандидата — то есть почти никогда.</summary>
    public MatchResult Match(string fileInLibrary, long length, Func<string, string> hash)
    {
        if (length < MinLength || !_bySize.TryGetValue(Key(length, fileInLibrary), out var candidates))
            return new MatchResult(MatchKind.NoCandidate, "", Array.Empty<string>());

        var names = candidates.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        if (names.Length > 1) return new MatchResult(MatchKind.Ambiguous, "", names);

        // Имя у всех кандидатов одно, но содержимое могло разойтись — сверяем с первым, чьё чтение
        // удалось. Недоступный файл кандидатом быть перестаёт: сетевая папка отвечает через раз, и
        // «не смогли прочитать» не должно превращаться в «не совпало».
        var mine = hash(fileInLibrary);
        if (mine.Length == 0) return new MatchResult(MatchKind.ContentMismatch, "", names);
        foreach (var candidate in candidates)
        {
            var theirs = hash(candidate.Path);
            if (theirs.Length != 0 && string.Equals(theirs, mine, StringComparison.OrdinalIgnoreCase))
                return new MatchResult(MatchKind.Matched, candidate.Name, names, candidate.Path);
        }
        return new MatchResult(MatchKind.ContentMismatch, "", names);
    }

    /// <summary>SHA-256 файла. Пустая строка — файл прочитать не удалось; это не «не совпало».</summary>
    public static string HashFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch
        {
            return "";
        }
    }
}
