using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace AntarusPoFinder.Core.Services;

/// <summary>Отдельный локальный индекс для визуальной проверки переноса; не является базой Finder.</summary>
public sealed class FirmwareTestIndex
{
    public sealed record Row(string Group, string Subtype, string Controller, string Version,
        string Folder, string Filename, string Description, string Tags, bool IsOpc);
    private readonly IReadOnlyList<Row> _rows;
    public string Folder { get; }
    public string IndexPath { get; }
    public IReadOnlyList<FirmwareTestTreeIssue> Issues { get; }
    public bool IsPartial { get; }
    public int UnrecognizedCount => Issues.Count;
    public int Count => _rows.Count;
    private FirmwareTestIndex(string folder, string indexPath, List<Row> rows, IReadOnlyList<FirmwareTestTreeIssue> issues, bool isPartial)
    { Folder = folder; IndexPath = indexPath; _rows = rows; Issues = issues; IsPartial = isPartial; }

    // PlanFwSync reads the working DB on its calling thread; only filesystem reads run in background.
    public static async Task<FirmwareTestIndex> CreateAsync(HierarchyService hierarchy, string folder, string localIndexDirectory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var plan = FirmwareTestScan.CreatePlan(hierarchy, root);
        return await Task.Run(() => Create(plan, root, localIndexDirectory));
    }

    private static FirmwareTestIndex Create(FwSyncPlan plan, string root, string localIndexDirectory)
    {
        var audit = FirmwareTestTreeAudit.Inspect(root, plan);
        if (audit.Issues.Any(i => i.Reason.StartsWith(FirmwareTestTreeAudit.ReadError, StringComparison.Ordinal)))
            throw new IOException("Не удалось безопасно прочитать тестовое дерево; проверьте доступ.");
        var issues = audit.Issues.ToList();
        var skipped = false;
        bool PathWithoutLinks(string path)
        {
            try
            {
                var full = Path.GetFullPath(path);
                if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
                var current = root;
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
                foreach (var part in Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar))
                {
                    current = Path.Combine(current, part);
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
        }
        bool SafeVersion(string version)
        {
            try
            {
                if (!PathWithoutLinks(version)) throw new IOException("Путь содержит ссылку или недоступен");
                var pending = new Stack<string>();
                pending.Push(version);
                while (pending.TryPop(out var dir))
                    foreach (var child in Directory.EnumerateFileSystemEntries(dir))
                    {
                        var attrs = File.GetAttributes(child);
                        if (!FirmwareTestReparse.SafeEntry(child, attrs)) throw new IOException("В версии обнаружена ссылка или неизвестный reparse point");
                        if ((attrs & FileAttributes.Directory) != 0) pending.Push(child);
                    }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                skipped = true;
                issues.Add(new(version, "Версия пропущена: " + ex.Message));
                return false;
            }
        }
        var scan = HierarchyService.ScanFwDisk(plan, PathWithoutLinks, SafeVersion);
        if (scan.Errors.Count != 0)
            throw new IOException("Ошибка чтения тестовой папки: " + scan.Errors[0]);
        var rows = scan.Candidates.Select(c => new Row(c.Target.GroupName, c.Target.SubtypeName,
            c.Target.ControllerName, c.Version.Raw, c.VersionDir, c.Filename,
            c.Changelog?.Description ?? "", string.Join(" ", c.Changelog?.Tags ?? new()), c.IsOpc)).ToList();
        Directory.CreateDirectory(localIndexDirectory);
        var dbPath = Path.Combine(localIndexDirectory, "index-" + Guid.NewGuid().ToString("N") + ".sqlite");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
        {
            db.Open();
            using var tx = db.BeginTransaction();
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "CREATE TABLE candidates (group_name TEXT, subtype TEXT, controller TEXT, version TEXT, folder TEXT, filename TEXT, description TEXT, tags TEXT, opc INTEGER)";
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO candidates VALUES ($g,$s,$c,$v,$p,$f,$d,$t,$o)";
            foreach (var key in new[] {"$g","$s","$c","$v","$p","$f","$d","$t","$o"}) command.Parameters.AddWithValue(key, "");
            foreach (var row in rows)
            {
                command.Parameters["$g"].Value = row.Group; command.Parameters["$s"].Value = row.Subtype;
                command.Parameters["$c"].Value = row.Controller; command.Parameters["$v"].Value = row.Version;
                command.Parameters["$p"].Value = row.Folder; command.Parameters["$f"].Value = row.Filename;
                command.Parameters["$d"].Value = row.Description; command.Parameters["$t"].Value = row.Tags;
                command.Parameters["$o"].Value = row.IsOpc ? 1 : 0; command.ExecuteNonQuery();
            }
            tx.Commit();
        }
        return new(root, dbPath, rows, issues, !audit.Complete || skipped);
    }

    public IReadOnlyList<Row> Search(string query)
    {
        var tokens = SearchService.Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return _rows;
        return _rows.Where(r => {
            var text = SearchService.Normalize(string.Join(" ", r.Group, r.Subtype, r.Controller, r.Version,
                r.Filename, r.Description, r.Tags, r.Folder));
            return tokens.All(text.Contains);
        }).ToList();
    }

    // Re-check the current path before opening it; never resolve against the working root.
    public string? ExistingFolder(Row row)
    {
        try
        {
            var full = Path.GetFullPath(row.Folder);
            var prefix = Folder + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            var current = Folder;
            if (!FirmwareTestReparse.SafeDirectoryChain(current)) return null;
            foreach (var part in Path.GetRelativePath(Folder, full).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
            }
            return Directory.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    public string? ExistingFile(Row row)
    {
        var folder = ExistingFolder(row);
        if (folder is null || string.IsNullOrWhiteSpace(row.Filename) ||
            !string.Equals(Path.GetFileName(row.Filename), row.Filename, StringComparison.Ordinal)) return null;
        foreach (var dir in VersionLayout.FirmwareFolders(folder))
        {
            var file = Path.Combine(dir, row.Filename);
            var safe = FirmwareTestPath.ExistingPath(Folder, file);
            if (safe is not null && File.Exists(safe)) return safe;
        }
        return null;
    }
}
