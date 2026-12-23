using System.Globalization;
using System.Text;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

/// <summary>Снимок проверки диска. Формирование CSV не обращается к файлам или БД.</summary>
/// <param name="DiskIssue">Пусто — папка прочитана. Непусто — прочитать не вышло (версию
/// переименовали, папку унесли, нет прав). Такая версия ВСЁ РАВНО попадает в таблицу: на общем
/// диске часть записей всегда указывает мимо, и падать на первой такой — значит не выдать таблицу
/// никогда. Текст причины едет отдельной колонкой, чтобы «не нашли» не путали с «нет инструкции».</param>
public sealed record MissingInstructionEntry(FwVersionRecord Version, string VersionDirectory,
    string FirmwareDirectory, DateTime FirmwareDirectoryModified, bool HasStub, string DiskIssue = "");

/// <summary>Рабочий список для написания инструкций. Сканирование только читает диск;
/// вызывать в фоне. Обычные версии и ОПЦ проверяются одинаково, включая архив и откаты.</summary>
public static class MissingInstructionExport
{
    public const char Separator = ParamTableExport.Separator;

    public static List<MissingInstructionEntry> Collect(IEnumerable<FwVersionRecord> versions,
        IReadOnlySet<int> noInstructionSubtypes, string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            throw new InvalidOperationException("Не настроен путь к диску прошивок.");
        // Exists скрывает ошибки доступа. Перечисление обязано завершиться успешно:
        // недоступный диск нельзя выдавать за отсутствие документов.
        RequireReadableDirectory(root);
        var result = new List<MissingInstructionEntry>();
        foreach (var version in versions)
        {
            if (noInstructionSubtypes.Contains(version.SubtypeId)) continue;
            var path = FirmwarePathLocalizer.Localize(version.DiskPath, root);
            try
            {
                path = FirmwareDiskPresence.ResolveVersionDir(path, version.VersionRaw, requireExactVersion: true) ?? path;
                RequireReadableDirectory(path);
                var stored = FirmwarePathLocalizer.Localize(version.InstructionsPath, root);
                var own = VersionDocFolders.OwnControllerFolderNear(path, version.GroupName,
                    version.SubtypeName, version.CtrlName);
                // Проверяем читаемость до вызова резолверов: их null также означает ошибку чтения.
                foreach (var parent in new[] { path, VersionLayout.ControllerFolderOf(path) })
                    if (parent is not null)
                        CheckReadableIfPresent(VersionLayout.SlotFolder(parent, HierarchyFolders.Instructions));
                if (own is not null)
                    CheckReadableIfPresent(VersionDocFolders.WriteFolder(path, own, HierarchyFolders.Instructions));
                CheckReadableIfPresent(stored);
                var folder = VersionDocFolders.ReadFolderFor(path, version.GroupName,
                    version.SubtypeName, version.CtrlName, HierarchyFolders.Instructions);
                CheckReadableIfPresent(folder);
                // Та же пара, что в SearchView.ScanVersionFolder: заглушки, ярлыки,
                // служебные файлы и прежние редакции отсеивают существующие резолверы.
                if (InstructionDocResolver.Resolve(stored, folder, versionRaw: version.VersionRaw).HasAny) continue;
                var firmware = VersionLayout.FirmwareWriteFolder(path); // только выбор пути, без записи
                RequireReadableDirectory(firmware);
                result.Add(new MissingInstructionEntry(version, path, firmware,
                    Directory.GetLastWriteTime(firmware), InstructionStub.ExistingIn(folder) is not null));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Строкой в таблице, а не падением всей выгрузки: см. MissingInstructionEntry.DiskIssue.
                result.Add(new MissingInstructionEntry(version, path, "", default, false, ex.Message));
            }
        }
        return result;
    }

    private static void RequireReadableDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new IOException("Не указан путь к папке версии.");
        // Полностью потребляем перечисление, а не только первую запись.
        foreach (var _ in Directory.EnumerateFileSystemEntries(path)) { }
    }

    private static void CheckReadableIfPresent(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        if ((attributes & FileAttributes.Directory) == 0) return;
        foreach (var _ in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) { }
    }

    /// <summary>Чистая функция: записи проверки → CSV. Формат как у ParamTableExport:
    /// точка с запятой, удвоение кавычек, ячейка с разделителем/переносом в кавычках.</summary>
    public static string Build(IEnumerable<MissingInstructionEntry> entries)
    {
        var text = new StringBuilder();
        AppendRow(text, new[] { "Тип", "Подтип", "Контроллер", "Версия", "Папка версии",
            "Есть заглушка", "Вид версии", "Изменение папки прошивки (местное время)", "Состояние",
            "Архивная", "Папка прошивки", "Проблема с папкой", "Исполнение", "HW", "Номер заявки", "SN шкафа",
            "Описание", "Исходное имя файла", "Автор", "Код состояния", "Выпущена из модерации" });
        foreach (var entry in entries)
        {
            var v = entry.Version;
            var state = FwStatus.Normalize(v.Status) switch
            {
                FwStatus.RolledBack => FwHistoryStatus.RolledBack,
                FwStatus.Disabled => FwHistoryStatus.Disabled,
                FwStatus.Active => v.Released ? "Выпущена" : "На модерации",
                var other => other,
            };
            AppendRow(text, new[] { v.GroupName, v.SubtypeName, v.CtrlName, v.VersionRaw,
                entry.VersionDirectory, YesNo(entry.HasStub), v.IsOpc ? "ОПЦ" : "Обычная",
                entry.DiskIssue.Length > 0 ? "" :
                    entry.FirmwareDirectoryModified.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                state, YesNo(v.Archived), entry.FirmwareDirectory, entry.DiskIssue, v.Execution,
                v.HwVersion.ToString(CultureInfo.InvariantCulture), v.RequestNum, v.CabinetSn,
                v.Description, v.SourceName, v.AuthorName, FwStatus.Normalize(v.Status), YesNo(v.Released) });
        }
        return text.ToString();
    }

    /// <summary>Куда таблицу писать можно. Сетевые папки и сам диск прошивок запрещены: выгрузка
    /// нужна, чтобы УНЕСТИ сведения с диска, а файл, положенный обратно на общий диск, через день
    /// станет ещё одним документом неясного происхождения рядом с настоящими.
    ///
    /// Вынесено отдельно, потому что правило одно на обе выгрузки — подробную и сводную
    /// (см. InstructionRangeSummary.Write): разойдясь, они разрешили бы разное.</summary>
    internal static string RequireLocalOutput(string folder, string sourceRoot)
    {
        var output = Path.GetFullPath(folder);
        var source = Path.GetFullPath(sourceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (output.StartsWith(@"\\", StringComparison.Ordinal)
            || new DriveInfo(Path.GetPathRoot(output)!).DriveType == DriveType.Network
            || string.Equals(output.TrimEnd(Path.DirectorySeparatorChar), source, StringComparison.OrdinalIgnoreCase)
            || output.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Выберите локальную папку вне диска прошивок для сохранения таблицы.");
        return output;
    }

    private static string YesNo(bool value) => value ? "Да" : "Нет";

    private static void AppendRow(StringBuilder text, IEnumerable<string> cells) =>
        text.AppendJoin(Separator, cells.Select(Escape)).Append('\n');

    private static string Escape(string value) =>
        value.IndexOfAny(new[] { Separator, '"', '\r', '\n' }) < 0 ? value : '"' + value.Replace("\"", "\"\"") + '"';

    /// <summary>Как ParamTableExport.Write: временный файл, UTF-8 BOM, затем замена результата.
    /// Папку выбирает пользователь. Исходный диск и сетевые назначения запрещены для записи.</summary>
    public static string Write(string folder, IEnumerable<MissingInstructionEntry> entries, string sourceRoot,
        DateTime exportedAt)
    {
        var output = RequireLocalOutput(folder, sourceRoot);
        var path = Path.Combine(output, $"Прошивки без инструкции_{exportedAt:yyyyMMdd_HHmmss}.csv");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, Build(entries), new UTF8Encoding(true));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return path;
    }
}
