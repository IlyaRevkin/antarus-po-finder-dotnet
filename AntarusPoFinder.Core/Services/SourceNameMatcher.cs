using System.Linq;
using System.Collections.Generic;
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
    private readonly Dictionary<string, string> _byName = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Файлы мельче этого порога не индексируются: у мелочи длины совпадают слишком часто,
    /// и дешёвый отбор перестаёт быть отбором — каждый такой файл давал бы десятки кандидатов.</summary>
    public const long MinLength = 2048;

    public int Indexed { get; private set; }

    public static string Key(long length, string path) =>
        length.ToString() + "|" + Path.GetExtension(path).ToLowerInvariant();

    /// <summary>Путь к исходнику по его имени. Нужен там, где кандидата выбрали НЕ сверкой
    /// содержимого (например, по номеру заказа), а значит пути под рукой нет. Имя в индексе может
    /// повториться — берём первый встреченный: у одинаковых по имени файлов и содержимое одно,
    /// иначе они не были бы одним кандидатом.</summary>
    public string PathOf(string name) => _byName.TryGetValue(name, out var path) ? path : "";

    public void Add(SourceFile file)
    {
        if (file.Length < MinLength) return;
        var key = Key(file.Length, file.Path);
        if (!_bySize.TryGetValue(key, out var list)) _bySize[key] = list = new List<SourceFile>();
        list.Add(file);
        if (!_byName.ContainsKey(file.Name)) _byName[file.Name] = file.Path;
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

    /// <summary>РАЗВЕСТИ ОДИНАКОВЫЕ ПО СОДЕРЖИМОМУ ИСХОДНИКИ ПО НОМЕРУ ЗАКАЗА И ШКАФА.
    ///
    /// Одну и ту же прошивку заливают в несколько шкафов, и на старом диске она лежит отдельным
    /// файлом под каждый заказ: содержимое байт в байт одно, имена разные. Сверка по содержимому
    /// честно отвечает «кандидатов несколько» и отказывается выбирать — хотя выбор однозначен и
    /// лежит на виду: папка версии в библиотеке называется номером заказа и номером шкафа
    /// («23265_SN260733295_2026-…»), и ровно эти числа стоят в имени исходника
    /// («Fortus_constructor_v5.7.7_23265_Ш260733295_….lfs»).
    ///
    /// Выбираем, только если подходит РОВНО ОДИН кандидат. Подошли двое или ни одного — остаёмся
    /// при «несколько»: угадывать тут нельзя, цена ошибки — чужой номер шкафа в карточке.</summary>
    public static string? PreferByOrderNumbers(string versionFolderName, IReadOnlyList<string> candidates)
    {
        if (candidates.Count < 2 || string.IsNullOrWhiteSpace(versionFolderName)) return null;

        // Числа короче пяти знаков в расчёт не идут. Номер заказа — пять знаков, номер шкафа —
        // девять; а «2026» стоит чуть ли не в каждом имени и развёл бы кандидатов наугад, выдав
        // за номер заказа год.
        var numbers = Numbers(versionFolderName);
        if (numbers.Count == 0) return null;

        string? found = null;
        foreach (var candidate in candidates)
        {
            var own = Numbers(candidate);
            if (!numbers.Any(n => own.Contains(n))) continue;
            if (found is not null) return null;
            found = candidate;
        }
        return found;
    }

    private static List<string> Numbers(string text)
    {
        var result = new List<string>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var digit = i < text.Length && char.IsDigit(text[i]);
            if (digit && start < 0) start = i;
            else if (!digit && start >= 0)
            {
                if (i - start >= 5) result.Add(text[start..i]);
                start = -1;
            }
        }
        return result;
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
