using System.Collections.Generic;
using System.IO;
using System.Linq;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Core.Loader;

public sealed record LoaderProjectFiles(string? LfsPath, string? PslPath, string? ZopPath = null)
{
    public bool HasLfs => LfsPath is not null;
    public bool HasPsl => PslPath is not null;

    /// <summary>.zop — проект SMH5 целиком: LFS и ELF в одном файле. Добавлен, когда выяснилось,
    /// что заливка одного LFS кирпичит SMH5 (см. DeployArtifact).</summary>
    public bool HasZop => ZopPath is not null;

    public bool HasAny => HasLfs || HasPsl || HasZop;
}

/// <summary>Поиск файлов Segnetics внутри папки версии: .psl — исходный проект SMLogix, .lfs —
/// скомпилированный файл, который и заливается в контроллер. Используется и кнопками «Открыть файл
/// PSL/LFS» в карточке поиска, и самим лоадером (что собирать / что заливать).</summary>
public static class LoaderFiles
{
    public const string PslExtension = ".psl";
    public const string LfsExtension = ".lfs";
    public const string ZopExtension = ".zop";

    public static string? FindPsl(string dir) => Find(dir, PslExtension);
    public static string? FindLfs(string dir) => Find(dir, LfsExtension);

    /// <summary>Папки, которые поиск обязан пропускать, даже когда спускается во вложенные. Нужно
    /// ровно одному: ПАПКАМ ИСПОЛНЕНИЙ внутри «Прошивка\» (см. VersionLayout). Поиск базовой сборки
    /// спускается вглубь ради проектов, разложенных подпапками, и без этого списка базовая сборка,
    /// которой в папке почему-то не оказалось, молча подменилась бы файлом чужого исполнения —
    /// единственное, чего в задаче об исполнениях нельзя (docs/firmware-executions.md).
    ///
    /// null/пусто — прежнее поведение один в один, поэтому все прежние вызовы ничего не замечают.</summary>
    private static bool IsSkipped(string path, IReadOnlyList<string>? skipFolders)
    {
        if (skipFolders is null || skipFolders.Count == 0) return false;
        foreach (var folder in skipFolders)
        {
            if (string.IsNullOrEmpty(folder)) continue;
            var prefix = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                         + Path.DirectorySeparatorChar;
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Сначала верхний уровень папки, потом вложенные — файл, лежащий прямо в папке версии,
    /// почти всегда и есть нужный, а во вложенных папках чаще попадаются копии/бэкапы.
    /// Не бросает: недоступная папка (сеть отвалилась, нет прав) — это «не нашли», а не ошибка,
    /// иначе один битый путь ронял бы отрисовку всей выдачи поиска.</summary>
    public static string? Find(string dir, string extension, IReadOnlyList<string>? skipFolders = null)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
        try
        {
            return EnumerateSafe(dir, SearchOption.TopDirectoryOnly)
                       .FirstOrDefault(f => HasExt(f, extension) && !IsSkipped(f, skipFolders))
                ?? EnumerateSafe(dir, SearchOption.AllDirectories)
                       .FirstOrDefault(f => HasExt(f, extension) && !IsSkipped(f, skipFolders));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Первый найденный файл нужного расширения по списку папок-кандидатов (локальный кэш
    /// сначала, сетевая папка последней — см. SearchView.CandidateFolders).</summary>
    public static string? FindIn(IEnumerable<string> dirs, string extension, IReadOnlyList<string>? skipFolders = null)
    {
        foreach (var dir in dirs)
            if (Find(dir, extension, skipFolders) is { } hit) return hit;
        return null;
    }

    /// <summary>Файл с учётом выбора оператора в модерации (FwVersionRecord.ExecutableHint).
    ///
    /// Когда в ОДНОЙ папке версии лежит несколько прошивок (например, пачка .lfs пожарных шкафов),
    /// «первый найденный» — не обязательно тот, что нужен. Оператор указывает нужный файл в модерации,
    /// и этот выбор обязаны уважать все команды над файлом версии: и «Открыть прошивку ПЛК», и
    /// «Открыть LFS/PSL», и заливка в контроллер (см. FindDeploymentFiles) — иначе в контроллер уезжает
    /// чужая прошивка, а это уже не «неудобно», а испорченный шкаф.
    ///
    /// Подсказка используется, только если указывает на файл с одним из <paramref name="extensions"/>
    /// (для «Открыть LFS» — только .lfs): подсказка на .psl не должна подставляться там, где ждут
    /// именно .lfs. Если подсказки нет или она другого расширения — прежний поиск «первый по списку
    /// расширений».</summary>
    public static string? ResolvePreferHint(IEnumerable<string> dirs, string? executableHint, params string[] extensions) =>
        ResolvePreferHint(dirs, executableHint, null, extensions);

    /// <summary>То же самое, но с папками, которые поиск обязан пропустить, — папками ИСПОЛНЕНИЙ
    /// (см. <see cref="IsSkipped"/>). Отдельной перегрузкой, а не параметром по умолчанию: после
    /// <c>params</c> необязательного параметра не бывает, а менять порядок аргументов у вызовов,
    /// которые про исполнения не знают, незачем.</summary>
    public static string? ResolvePreferHint(IEnumerable<string> dirs, string? executableHint,
        IReadOnlyList<string>? skipFolders, params string[] extensions) =>
        ResolveForVersion(dirs, executableHint, skipFolders, null, extensions);

    /// <summary>То же самое, но ЗНАЯ НОМЕР ВЕРСИИ, файл которой ищут.
    ///
    /// <b>Зачем.</b> У ОПЦ папка названа заявкой и заводским номером шкафа, а не версией, и
    /// несколько сборок под один шкаф лежат В ОДНОЙ папке. «Первый найденный .psl» в такой папке —
    /// это лотерея: 21.12.2026 при выбранной версии <c>…_1359</c> на сборку семь раз подряд уходил
    /// файл соседней сборки <c>…_0822</c> (журнал заливки, машина ULTRA-SUPER-MEG). Имя файла
    /// строится от номера версии (FirmwareNaming.BuildFirmwareFilename), поэтому принадлежность
    /// определяется по нему — <see cref="VersionFileMatch"/>.
    ///
    /// Порядок: выбор оператора в модерации → файл СВОЕЙ версии → первый найденный. Подсказка
    /// оператора остаётся главнее: она задана руками и для конкретной записи.</summary>
    public static string? ResolveForVersion(IEnumerable<string> dirs, string? executableHint,
        IReadOnlyList<string>? skipFolders, string? versionRaw, params string[] extensions)
    {
        var dirList = dirs as IReadOnlyList<string> ?? dirs.ToList();
        if (ExecutableHintResolver.Normalize(executableHint) is not null)
            foreach (var dir in dirList)
                if (ExecutableHintResolver.Resolve(dir, executableHint) is { } hinted
                    && extensions.Any(e => HasExt(hinted, e))
                    && !IsSkipped(hinted, skipFolders))
                    return hinted;

        if (!string.IsNullOrWhiteSpace(versionRaw))
            foreach (var dir in dirList)
                foreach (var ext in extensions)
                {
                    var sameVersion = VersionFileMatch.Pick(AllWithExt(dir, ext, skipFolders), versionRaw);
                    if (sameVersion is not null) return sameVersion;
                }

        foreach (var ext in extensions)
            if (FindIn(dirList, ext, skipFolders) is { } hit) return hit;
        return null;
    }

    /// <summary>Все файлы нужного расширения в папке — тем же обходом и с теми же пропусками, что и
    /// <see cref="Find"/>: сначала верхний уровень, потом вложенные.</summary>
    private static List<string> AllWithExt(string dir, string extension, IReadOnlyList<string>? skipFolders)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return new List<string>();
        var top = EnumerateSafe(dir, SearchOption.TopDirectoryOnly)
            .Where(f => HasExt(f, extension) && !IsSkipped(f, skipFolders)).ToList();
        if (top.Count > 0) return top;
        return EnumerateSafe(dir, SearchOption.AllDirectories)
            .Where(f => HasExt(f, extension) && !IsSkipped(f, skipFolders)).ToList();
    }

    /// <summary>Оба допустимых источника интерактивной загрузки. Каждый тип выбирается по одинаковому
    /// порядку папок: точная локальная копия раньше сетевой папки той же версии.
    ///
    /// <paramref name="executableHint"/> — выбор оператора в модерации, и он ГЛАВНЕЕ порядка папок:
    /// если указан конкретный .lfs (или .psl), заливается именно он. Без этого в папке с пачкой
    /// прошивок пожарных шкафов в контроллер уезжала первая попавшаяся — ровно та жалоба, что чинили
    /// в 1.54.1. Подсказка применяется по каждому расширению отдельно, поэтому указанный .psl не
    /// подменяет собой .lfs и наоборот (см. <see cref="ResolvePreferHint"/>).</summary>
    /// <param name="skipFolders">Папки исполнений, которые нельзя подставлять вместо базовой сборки
    /// (см. <see cref="IsSkipped"/>). При заливке ВЫБРАННОГО исполнения сюда ничего не передаётся:
    /// туда уже переданы сами папки исполнения, и пропускать нечего.</param>
    /// <param name="versionRaw">Номер версии, файл которой нужен. Нужен там, где в одной папке
    /// лежат файлы НЕСКОЛЬКИХ версий — у ОПЦ это обычное дело (см. <see cref="VersionFileMatch"/>).</param>
    public static LoaderProjectFiles FindDeploymentFiles(IEnumerable<string> dirs, string? executableHint = null,
        IReadOnlyList<string>? skipFolders = null, string? versionRaw = null)
    {
        var candidates = dirs as IReadOnlyList<string> ?? dirs.ToList();
        return new LoaderProjectFiles(
            ResolveForVersion(candidates, executableHint, skipFolders, versionRaw, LfsExtension),
            ResolveForVersion(candidates, executableHint, skipFolders, versionRaw, PslExtension),
            ResolveForVersion(candidates, executableHint, skipFolders, versionRaw, ZopExtension));
    }

    /// <summary>Имя собранного файла для этого исходника: <c>проект.psl</c> → <c>проект.lfs</c>.
    /// Одно место на всех — и на запрос к Automation (outputPath), и на публикацию результата.</summary>
    public static string LfsNameFor(string pslPath) =>
        Path.GetFileNameWithoutExtension(pslPath) + LfsExtension;

    private static bool HasExt(string path, string extension) =>
        string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> EnumerateSafe(string dir, SearchOption option)
    {
        try { return Directory.EnumerateFiles(dir, "*", option); }
        catch (Exception) { return Array.Empty<string>(); }
    }
}
