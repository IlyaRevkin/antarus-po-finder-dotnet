using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

/// <summary>Неоднозначность тестового дерева, которую нельзя молча пропустить при проверке переноса.</summary>
public record FirmwareTestTreeIssue(string Path, string Reason);

/// <summary>Сводка именно файловой проверки; совпадение имён не подтверждает статусы и содержимое.</summary>
public record FirmwareTestTreeAuditResult(int Directories, int Files, bool Complete, IReadOnlyList<FirmwareTestTreeIssue> Issues);

/// <summary>Только чтение: проверяет ВСЁ дерево, а не только известные справочнику контроллеры.</summary>
public static class FirmwareTestTreeAudit
{
    public const string UnknownPath = "Неизвестный тип, подтип или контроллер";
    public const string UnsupportedVersion = "Папка не распознана как версия";
    /// <summary>Замечание ставится ТОЛЬКО там, где номер определить не удалось: раньше оно висело на
    /// каждой заявке подряд, и на реальном дереве это давало сотни строк, в которых настоящие
    /// проблемы было не разглядеть. Текст короткий — он стоит колонкой в списке; где искали номер,
    /// написано в OpcLayout.ResolveVersion.</summary>
    public const string OpcNeedsReview = "Номер версии заявки ОПЦ не определяется";
    public const string UnrecognizedFile = "Файл вне папки версии";
    public const string LinkNotFollowed = "Ссылка не просматривалась";
    public const string ReadError = "Ошибка чтения";

    private enum Area { Scaffold, Controller, Opc, Content, Unknown }
    private static readonly HashSet<string> ScaffoldServiceFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        HierarchyFolders.Passports, HierarchyFolders.UnknownFw, HierarchyFolders.UnknownParams,
    };

    private static readonly HashSet<string> ServiceFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        HierarchyFolders.Instructions, HierarchyFolders.IoMap, HierarchyFolders.Modbus,
        HierarchyFolders.Hmi, HierarchyFolders.Opc,
    };

    /// <summary>Проходит каждую доступную папку, не следует ссылкам и не изменяет диск.
    /// Возвращённые замечания не означают, что остальные файлы допустимо импортировать:
    /// для этого отдельно нужны статусы, идентичность и связи с рабочей базой.</summary>
    public static FirmwareTestTreeAuditResult Inspect(string testPoFolder, FwSyncPlan plan,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (string.IsNullOrWhiteSpace(testPoFolder)) throw new ArgumentException("Не указана папка ПО.", nameof(testPoFolder));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(testPoFolder));
        if (!string.Equals(Path.GetFileName(root), HierarchyService.FolderPo, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Выберите папку ПО внутри тестового дерева.", nameof(testPoFolder));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        if (!FirmwareTestReparse.SafeDirectoryChain(root)) throw new IOException("Путь тестовой папки недоступен или содержит ссылку.");

        var comparison = StringComparer.OrdinalIgnoreCase;
        var prefix = root + Path.DirectorySeparatorChar;
        var controllers = new HashSet<string>(comparison);
        var opcFolders = new HashSet<string>(comparison);
        var scaffolds = new HashSet<string>(comparison) { root };
        void Register(string path, HashSet<string> target)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("План содержит путь вне тестового дерева.", nameof(plan));
            target.Add(full);
            var parent = Path.GetDirectoryName(full);
            while (parent is not null && parent.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                scaffolds.Add(parent);
                parent = Path.GetDirectoryName(parent);
            }
        }
        foreach (var target in plan.Targets) Register(target.ControllerPath, controllers);
        foreach (var target in plan.OpcTargets ?? new List<FwOpcSyncTarget>()) Register(target.OpcPath, opcFolders);

        var issues = new List<FirmwareTestTreeIssue>();
        var pending = new Stack<(string Path, Area Area)>();
        pending.Push((root, Area.Scaffold));
        var dirs = 0;
        var files = 0;
        var complete = true;
        while (pending.TryPop(out var entry))
        {
            cancellationToken.ThrowIfCancellationRequested();
            dirs++;
            try
            {
                foreach (var child in Directory.EnumerateFileSystemEntries(entry.Path))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    FileAttributes attrs;
                    try { attrs = File.GetAttributes(child); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        issues.Add(new(child, $"{ReadError}: {ex.Message}"));
                        complete = false;
                        continue;
                    }
                    if (!FirmwareTestReparse.SafeEntry(child, attrs))
                    {
                        issues.Add(new(child, LinkNotFollowed));
                        complete = false;
                        continue;
                    }
                    if ((attrs & FileAttributes.Directory) == 0)
                    {
                        files++;
                        if (entry.Area is Area.Scaffold or Area.Controller or Area.Opc)
                            issues.Add(new(child, UnrecognizedFile));
                        continue;
                    }
                    var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(child));
                    Area next;
                    if (controllers.Contains(full)) next = Area.Controller;
                    else if (opcFolders.Contains(full)) next = Area.Opc;
                    else if (entry.Area == Area.Controller)
                    {
                        var name = Path.GetFileName(full);
                        if (string.Equals(name, HierarchyFolders.Opc, StringComparison.OrdinalIgnoreCase))
                        {
                            pending.Push((full, Area.Opc));
                            continue;
                        }
                        FwVersionNumber? version = null;
                        if (!ServiceFolders.Contains(name))
                        {
                            try { version = FwVersionNumber.Parse(name); }
                            catch (OverflowException) { }
                        }
                        if (!ServiceFolders.Contains(name) && version is null)
                        {
                            issues.Add(new(full, UnsupportedVersion));
                            next = Area.Unknown;
                        }
                        else next = Area.Content;
                    }
                    else if (entry.Area == Area.Opc)
                    {
                        if (!HasOpcVersion(full)) issues.Add(new(full, OpcNeedsReview));
                        next = Area.Content;
                    }
                    else if (entry.Area == Area.Content || entry.Area == Area.Unknown) next = entry.Area;
                    else if (scaffolds.Contains(full)) next = Area.Scaffold;
                    else if (entry.Area == Area.Scaffold && ScaffoldServiceFolders.Contains(Path.GetFileName(full)))
                    {
                        // Эти папки создаёт само приложение вне плана досмотра. Содержимое всё равно
                        // обходим, чтобы не потерять файлы в сводке и не пропустить ссылки и ошибки чтения.
                        next = Area.Content;
                    }
                    else
                    {
                        issues.Add(new(full, UnknownPath));
                        next = Area.Unknown;
                    }
                    pending.Push((full, next));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                issues.Add(new(entry.Path, $"{ReadError}: {ex.Message}"));
                complete = false;
            }
        }
        return new FirmwareTestTreeAuditResult(dirs, files, complete, issues);
    }

    private static bool HasOpcVersion(string folder)
    {
        try
        {
            // ResolveVersion может прочитать журнал и заглянуть в «Прошивку» раньше основного
            // обхода. Номер из имени папки не требует чтения, а по ссылкам идти нельзя.
            if (FwVersionNumber.Parse(Path.GetFileName(folder)) is not null) return true;
            return SafeIfPresent(Path.Combine(folder, ChangelogFile.FileName))
                && SafeIfPresent(VersionLayout.FirmwareFolder(folder))
                && OpcLayout.ResolveVersion(folder) is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or OverflowException)
        {
            return false;
        }

        static bool SafeIfPresent(string path)
        {
            try { return FirmwareTestReparse.SafeEntry(path, File.GetAttributes(path)); }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
        }
    }
}
