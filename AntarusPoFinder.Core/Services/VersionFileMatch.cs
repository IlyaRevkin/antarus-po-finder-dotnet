using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AntarusPoFinder.Core.Services;

/// <summary>КАКОЙ ИЗ ФАЙЛОВ ПАПКИ ПРИНАДЛЕЖИТ ИМЕННО ЭТОЙ ВЕРСИИ.
///
/// <b>Откуда задача.</b> У обычной прошивки папка названа номером версии, и файлов в ней один —
/// вопроса «чей это файл» не возникает. У ОПЦ папка называется номером заявки и заводским номером
/// шкафа (<see cref="OpcLayout.FolderName"/>), номер версии в имя папки не входит, и несколько
/// сборок под ОДИН шкаф ложатся в ОДНУ папку. Связь «запись версии → её файл» держится после этого
/// только на имени файла: оно строится как «номер версии + метки ОПЦ» (см.
/// <see cref="FirmwareNaming.BuildFirmwareFilename"/>).
///
/// Пока этого правила здесь не было, выбор файла шёл «первым найденным по алфавиту». Чем это
/// кончилось, видно в журнале заливки от 21.12.2026 (машина ULTRA-SUPER-MEG, шкаф 70102/SNШ261235936):
/// наладчик выбрал версию <c>…20261221_1359</c>, а на сборку ушёл файл <c>…20261221_0822…psl</c> —
/// соседняя, более ранняя сборка того же шкафа. Семь попыток подряд собирали НЕ ТУ прошивку, и
/// заработало только когда более ранний файл перестал быть первым. В ПЛК при удачной сборке уехала
/// бы чужая версия, а это уже не «неудобно».
///
/// <b>Правило одно на всех</b> — и для заливки (LoaderFiles), и для чистильщика диска
/// (DiskCleanupScanner), которому иначе «лишний» файл соседней версии выглядит прошивкой с
/// неправильным именем и предлагается к переименованию.</summary>
public static class VersionFileMatch
{
    /// <summary>Файл назван по этой версии: «2.1.0004.0004.20261221_1359.psl» или он же с метками
    /// ОПЦ — «2.1.0004.0004.20261221_1359_(70102)_SNШ261235936.psl». Хвост после номера обязан
    /// начинаться с подчёркивания: иначе «1.0.0005.0001» совпал бы с «1.0.0005.00011».</summary>
    public static bool BelongsTo(string? path, string? versionRaw)
    {
        var version = (versionRaw ?? "").Trim();
        if (version.Length == 0 || string.IsNullOrWhiteSpace(path)) return false;

        var name = Path.GetFileNameWithoutExtension(path);
        if (string.Equals(name, version, StringComparison.OrdinalIgnoreCase)) return true;
        return name.Length > version.Length
               && name.StartsWith(version, StringComparison.OrdinalIgnoreCase)
               && name[version.Length] == '_';
    }

    /// <summary>Файл ЭТОЙ версии среди лежащих рядом. Возвращает null в двух случаях: подходящего
    /// файла нет и выбирать не из чего, либо подходящих несколько — тогда решать по имени нельзя,
    /// и вызывающий возвращается к прежнему порядку (подсказка оператора, первый найденный).</summary>
    public static string? Pick(IEnumerable<string>? files, string? versionRaw)
    {
        if (files is null) return null;
        var hits = files.Where(f => BelongsTo(f, versionRaw)).Take(2).ToList();
        return hits.Count == 1 ? hits[0] : null;
    }

    /// <summary>Файл принадлежит КАКОЙ-ТО ИЗ ЧУЖИХ версий, а не этой. Чистильщику этого достаточно,
    /// чтобы не трогать имя: номер версии в имени файла — не случайность, его туда записала сама
    /// программа.</summary>
    public static bool BelongsToAnotherVersion(string? path, string? ownVersionRaw,
        IEnumerable<string>? neighbourVersions)
    {
        if (neighbourVersions is null || BelongsTo(path, ownVersionRaw)) return false;
        return neighbourVersions.Any(v =>
            !string.Equals(v, ownVersionRaw, StringComparison.OrdinalIgnoreCase) && BelongsTo(path, v));
    }
}
