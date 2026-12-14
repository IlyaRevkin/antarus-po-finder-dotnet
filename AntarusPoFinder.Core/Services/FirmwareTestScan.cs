using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AntarusPoFinder.Core.Services;

/// <summary>План чтения тестовой папки без записи найденных версий в рабочую базу.</summary>
public static class FirmwareTestScan
{
    public static FwSyncPlan CreatePlan(HierarchyService hierarchy, string testPoFolder)
    {
        ArgumentNullException.ThrowIfNull(hierarchy);
        if (string.IsNullOrWhiteSpace(testPoFolder)) throw new ArgumentException("Не указана папка ПО.", nameof(testPoFolder));
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(testPoFolder));
        if (!string.Equals(Path.GetFileName(path), HierarchyService.FolderPo, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Выберите папку ПО внутри тестового дерева.", nameof(testPoFolder));
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException(path);
        var parent = Path.GetDirectoryName(path) ?? throw new ArgumentException("Нет родительской папки.", nameof(testPoFolder));
        var plan = hierarchy.PlanFwSync(parent);
        // Номера из рабочей базы не должны скрывать совпадающие версии тестового дерева.
        return new FwSyncPlan(
            plan.Targets.Select(t => t with { KnownVersions = new HashSet<string>() }).ToList(),
            plan.OpcTargets?.Select(t => t with { KnownVersions = new HashSet<string>() }).ToList());
    }
}
