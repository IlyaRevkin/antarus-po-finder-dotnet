using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

/// <summary>Откуда каталог берёт ФАЙЛЫ версии. Отдельный интерфейс нужен не ради абстракции как
/// таковой, а потому что протокол обязан проверяться без сетевой папки: разбор запроса, формат
/// ответа и коды ошибок к диску отношения не имеют.</summary>
public interface ICatalogFiles
{
    CatalogManifest Manifest(FwVersionRecord record);

    /// <summary>Пересчитать SHA-256 файлов версии. <paramref name="expected"/> пуст — просто
    /// прочитать всё и отчитаться; непуст — сверить с тем, что спрашивающий получил раньше.</summary>
    CatalogVerifyResult Verify(FwVersionRecord record, IReadOnlyList<CatalogFileEntry> expected);

    /// <summary>Содержимое ОДНОГО файла версии, выбранного по роли и имени из её же манифеста.
    ///
    /// Роль и имя — это КЛЮЧ ПОИСКА по уже перечисленным файлам, а не часть пути. Склей мы путь из
    /// пришедшего имени — и «..\..\windows\system32» читался бы с тем же успехом, что и прошивка.
    /// Поэтому файл, которого нет в манифесте, не выдаётся, даже если он существует на диске.</summary>
    CatalogFileContent Fetch(FwVersionRecord record, string role, string name, long maxBytes);
}

/// <summary>Файлы версии на диске.
///
/// <b>Корень задаётся ОДИН РАЗ при запуске</b> (<c>--root</c>), и в запросах путей нет вовсе. Иначе
/// процесс, который и так читает базу, превратился бы в «прочитай мне вот этот файл» — внешний вход
/// в файловую систему машины.
///
/// <b>Почему путь версии пересобирается, а не берётся из базы.</b> В <c>fw_versions.disk_path</c>
/// лежит АБСОЛЮТНЫЙ путь той машины, где версию заводили: у одной это <c>Z:\Software\…</c>, у другой
/// <c>\\ANT-SRV\WebDisk\Software\…</c>. От пути базы берётся только ХВОСТ относительно корня,
/// прописанного в её настройках, и подставляется к корню из <c>--root</c> — ровно то же правило, по
/// которому чинит пути синхронизация конфига (см. tools/RootRemap).
///
/// Раскладка внутри версии не вычисляется здесь ни одной строкой: «Прошивка\» и четыре папки
/// документов знает только <see cref="VersionLayout"/>, у него же живёт режим совместимости для
/// неперестроенных версий (файлы прямо в папке версии). Собери путь мимо него — и у половины
/// каталога файлы «пропадут».</summary>
public sealed class CatalogFiles : ICatalogFiles
{
    private readonly string _root;
    private readonly string _configuredRoot;

    public CatalogFiles(string root, string configuredRoot)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _configuredRoot = Path.TrimEndingDirectorySeparator(configuredRoot ?? "");
    }

    public CatalogManifest Manifest(FwVersionRecord record) => Build(record, hash: true).Manifest;

    public CatalogFileContent Fetch(FwVersionRecord record, string role, string name, long maxBytes)
    {
        var built = Build(record, hash: false);
        var entry = built.Manifest.Files.FirstOrDefault(f =>
            string.Equals(f.Role, role, StringComparison.Ordinal) &&
            string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

        if (entry is null || !built.Paths.TryGetValue((entry.Role, entry.Name), out var path))
            throw new CatalogException(ServiceErrorCode.NotFound,
                "Такого файла у этой версии нет.");

        if (entry.Bytes > maxBytes)
            throw new CatalogException(ServiceErrorCode.TooLarge,
                $"Файл весит {entry.Bytes / 1024 / 1024} МБ, а выдать можно не больше {maxBytes / 1024 / 1024} МБ.");

        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Текст чужого исключения почти всегда содержит путь, а наружу пути не уходят.
            throw new CatalogException(ServiceErrorCode.FilesUnavailable, "Файл не читается.");
        }

        // Хэш считается по ТОМУ ЖЕ массиву, который уходит наружу, а не по файлу на диске: иначе
        // между чтением и подсчётом остаётся щель, и получатель сверил бы свою копию с хэшем
        // чего-то другого.
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return new CatalogFileContent(entry.Role, entry.Name, bytes.LongLength, sha, bytes);
    }

    public CatalogVerifyResult Verify(FwVersionRecord record, IReadOnlyList<CatalogFileEntry> expected)
    {
        var (manifest, bytes, _) = Build(record, hash: true);
        if (expected.Count == 0) return new CatalogVerifyResult(manifest.Files.Count, bytes);

        // Сверка идёт по имени И роли: один и тот же файл в «Прошивка\» и в «Инструкция\» — разные
        // артефакты, и совпадение хэшей их не делает одним. Любое расхождение — ошибка целиком, без
        // «сверено 3 из 5»: частичный успех здесь ровно то, что нельзя (см. ServiceProtocol).
        var actual = manifest.Files.ToDictionary(f => (f.Role, f.Name));
        var mismatched = 0;
        var missing = 0;
        foreach (var want in expected)
        {
            if (!actual.TryGetValue((want.Role, want.Name), out var have)) { missing++; continue; }
            if (!string.Equals(have.Sha256, want.Sha256, StringComparison.OrdinalIgnoreCase) ||
                have.Bytes != want.Bytes) mismatched++;
        }
        if (missing > 0 || mismatched > 0)
            throw new CatalogException(ServiceErrorCode.VerifyFailed,
                $"Файлы версии не совпали с манифестом: нет {missing}, изменено {mismatched}.");

        var verifiedBytes = expected.Sum(e => actual[(e.Role, e.Name)].Bytes);
        return new CatalogVerifyResult(expected.Count, verifiedBytes);
    }

    private (CatalogManifest Manifest, long Bytes, IReadOnlyDictionary<(string Role, string Name), string> Paths)
        Build(FwVersionRecord record, bool hash)
    {
        var versionDir = VersionFolder(record);
        var files = new List<CatalogFileEntry>();
        // Пути собираются ЗДЕСЬ и наружу не отдаются: они нужны только затем, чтобы выдача файла
        // брала его там же, где его нашёл обход, а не по склеенному из чужого имени адресу.
        var paths = new Dictionary<(string, string), string>();
        var unknown = 0;
        var nested = 0;
        long bytes = 0;

        void Scan(string? folder, string? fixedRole)
        {
            if (string.IsNullOrWhiteSpace(folder) || !SafeDirExists(folder)) return;
            foreach (var entry in SafeFiles(folder))
            {
                var name = Path.GetFileName(entry);
                // CHANGELOG.md и ярлыки не являются файлами прошивки нигде и никогда
                // (VersionLayout.IsServiceFile), мусор проводника — тем более.
                if (VersionLayout.IsServiceFile(entry) || JunkFiles.IsJunk(entry)) continue;
                var role = fixedRole ?? CatalogArtifactRole.OfFirmwareFile(name);
                if (role is null) { unknown++; continue; }
                var (length, sha) = Measure(entry, hash);
                bytes += length;
                files.Add(new CatalogFileEntry(role, name, length, sha));
                paths[(role, name)] = entry;
            }
            // Папки самой раскладки («Инструкция» и соседи) подпапками версии не считаются: у
            // неперестроенной версии папка прошивки — это сама папка версии, и без этого отбора
            // каждая такая версия отчитывалась бы о четырёх «неучтённых» папках, которых на самом
            // деле нет. А вот папки исполнений внутри «Прошивка\» считаются честно: их содержимое
            // в манифест действительно не попало.
            nested += SafeDirs(folder).Count(d =>
                fixedRole is not null || !VersionLayout.IsVersionOwnFolder(Path.GetFileName(d)));
        }

        // ЧИТАЮЩАЯ РАСКЛАДКА, А НЕ ПИШУЩАЯ. FirmwareWriteFolder отвечает на вопрос «куда класть», и
        // у версии, перестройка которой оборвалась на шаре (штатный случай, ради него
        // VersionLayout и держит обе папки), половина файлов осталась бы за бортом — причём молча:
        // в unknownFiles они тоже не попадают, и внешняя сторона получила бы манифест, неотличимый
        // от полного. Ровно то, что соседний комментарий объявляет недопустимым.
        foreach (var folder in VersionLayout.FirmwareFolders(versionDir)) Scan(folder, fixedRole: null);

        // Документы той же болезнью: своя папка «Инструкция» у переехавшей версии обычно ПУСТА,
        // документ лежит у контроллера и оттуда же его показывает карточка. Папка контроллера —
        // родитель папки версии (ПО\тип\подтип\контроллер\версия).
        var controllerFolder = SafeParent(versionDir);
        foreach (var (slot, role) in CatalogArtifactRole.DocumentSlots)
            Scan(VersionLayout.SlotBestReadFolder(versionDir, controllerFolder, slot), role);

        // Порядок ответа обязан быть одинаковым при повторном запросе: иначе манифест нельзя ни
        // сравнить глазами, ни закэшировать по содержимому.
        files.Sort((a, b) => string.CompareOrdinal(a.Role, b.Role) is var byRole and not 0
            ? byRole
            : string.CompareOrdinal(a.Name, b.Name));
        return (new CatalogManifest(files, unknown, nested), bytes, paths);
    }

    /// <summary>Папка версии под НАШИМ корнем. Ошибка здесь не содержит ни пути из базы, ни корня:
    /// во внешний ответ внутренняя раскладка диска не уезжает даже текстом сообщения.</summary>
    private string VersionFolder(FwVersionRecord record)
    {
        var tail = RelativeTail(_configuredRoot, record.DiskPath);
        if (tail is null)
            throw new CatalogException(ServiceErrorCode.FilesUnavailable,
                "Файлы этой версии не лежат под корнем, с которым запущен каталог.");
        var dir = Path.Combine(_root, tail);
        if (!SafeDirExists(dir))
            throw new CatalogException(ServiceErrorCode.FilesUnavailable, "Папка версии недоступна.");
        return dir;
    }

    /// <summary>Хвост пути относительно корня — сравнением строк, без обращения к диску: проверяемой
    /// папки под ЭТИМ корнем может не быть вовсе, а <c>Path.GetRelativePath</c> на UNC-корне ведёт
    /// себя непредсказуемо (та же причина, что в tools/RootRemap).</summary>
    public static string? RelativeTail(string root, string? value)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(value)) return null;
        var norm = Path.TrimEndingDirectorySeparator(root);
        if (!value.StartsWith(norm, StringComparison.OrdinalIgnoreCase)) return null;
        var tail = value.Substring(norm.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return tail.Length == 0 ? null : tail;
    }

    private static (long Length, string Sha256) Measure(string file, bool hash)
    {
        try
        {
            var length = new FileInfo(file).Length;
            if (!hash) return (length, "");
            using var stream = File.OpenRead(file);
            return (length, Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant());
        }
        catch (Exception)
        {
            // Нечитаемый файл — не повод отдать манифест без него: «неполный манифест» внешняя
            // сторона отличить от полного не может, и забрала бы прошивку кусками.
            throw new CatalogException(ServiceErrorCode.FilesUnavailable, "Файл версии не читается.");
        }
    }

    private static bool SafeDirExists(string path)
    {
        try { return Directory.Exists(path); }
        catch (Exception) { return false; }
    }

    private static IReadOnlyList<string> SafeFiles(string folder)
    {
        try { return Directory.GetFiles(folder); }
        catch (Exception) { throw new CatalogException(ServiceErrorCode.FilesUnavailable, "Папка версии не читается."); }
    }

    /// <summary>Папка контроллера — родитель папки версии. Отдельным методом ради того, что
    /// GetDirectoryName на корне тома и на кривом пути возвращает пустое или бросает, а остаться
    /// без документов из-за этого версия не должна.</summary>
    private static string? SafeParent(string folder)
    {
        try { return Path.GetDirectoryName(folder.TrimEnd(Path.DirectorySeparatorChar)); }
        catch (Exception) { return null; }
    }

    private static IReadOnlyList<string> SafeDirs(string folder)
    {
        try { return Directory.GetDirectories(folder); }
        catch (Exception) { return Array.Empty<string>(); }
    }
}
