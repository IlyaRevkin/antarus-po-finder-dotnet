using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Infrastructure;

namespace AntarusPoFinder.Core.Services;

public static class ModerationRejection
{
    /// <summary>Сначала убирает файлы, затем освобождает номер. Ошибка удаления блокирует отказ:
    /// следующая загрузка не должна слить новые файлы с оставшейся отклонённой сборкой.</summary>
    public static List<int> Reject(Database db, IEnumerable<int> versionIds)
    {
        var group = db.GetModerationRejectionGroup(versionIds);
        var ids = group.Select(r => r.Id!.Value).ToHashSet();
        var others = db.GetFwVersions(includeArchived: true, includeRolledBack: true)
            .Where(r => !ids.Contains(r.Id!.Value)).ToList();
        bool Shared(string path) => others.SelectMany(r => new[]
                { r.DiskPath, r.HmiPath, r.IoMapPath, r.ModbusMapPath, r.InstructionsPath })
            .Any(p => !string.IsNullOrWhiteSpace(p) &&
                (string.Equals(p, path, StringComparison.OrdinalIgnoreCase)
                || p.StartsWith(path.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));

        foreach (var path in group.Select(r => r.DiskPath).Where(p => !string.IsNullOrWhiteSpace(p))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
            if (!Shared(path)) FileSystemHelpers.RmtreeSafe(path);
        foreach (var row in group)
        {
            // HMI может быть унаследован от прежнего релиза. Убираем только проект самой версии,
            // как при удалении в Настройках; чужие и общие документы не затрагиваем.
            var path = row.HmiPath;
            if (string.IsNullOrWhiteSpace(path) || row.VersionRaw.Length == 0
                || !path.Contains(row.VersionRaw, StringComparison.OrdinalIgnoreCase) || Shared(path)) continue;
            if (Directory.Exists(path)) FileSystemHelpers.RmtreeSafe(path);
            else if (File.Exists(path)) File.Delete(path);
        }
        return db.RejectModerationGroup(ids);
    }
}
