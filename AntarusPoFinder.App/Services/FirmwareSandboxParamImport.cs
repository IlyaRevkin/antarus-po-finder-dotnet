using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using Microsoft.Data.Sqlite;

namespace AntarusPoFinder.App.Services;

/// <summary>Локальный импорт параметров тестовой копии. Исходные файлы и рабочая БД не изменяются.</summary>
public static class FirmwareSandboxParamImport
{
    public sealed record Outcome(int Documents, int NotesOnly, IReadOnlyList<string> Warnings);
    private static readonly string[] TextExtensions = { ".txt", ".md", ".ini", ".cfg", ".log" };
    private const long MaxTextBytes = 5 * 1024 * 1024;

    public static Outcome Import(string database, string root)
    {
        var paramRoot = Path.Combine(root, "Параметры");
        var warnings = new List<string>();
        var old = new List<ParamFile>();
        using (var db = new Database(database)) old.AddRange(db.GetParamFiles());

        // Сохраняем старые записи в копии БД, но не смешиваем рабочую выдачу и тестовую.
        using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
        {
            sql.Open(); using var cmd = sql.CreateCommand();
            cmd.CommandText = "UPDATE param_files SET archived=1 WHERE archived=0; UPDATE param_tables SET deleted_at='sandbox-source' WHERE IFNULL(deleted_at,'')=''";
            cmd.ExecuteNonQuery();
        }

        if (!Directory.Exists(paramRoot))
            return new Outcome(0, 0, new[] { "Копия new/Параметры отсутствует. Рабочие таблицы скрыты в тестовом профиле; выберите копию с папкой Параметры." });
        var paths = EnumerateText(paramRoot, warnings);

        var created = 0;
        var notesOnly = 0;
        using var target = new Database(database);
        foreach (var path in paths)
        {
            var relative = Path.GetRelativePath(paramRoot, path);
            try
            {
                var info = new FileInfo(path);
                if (info.Length > MaxTextBytes) { warnings.Add($"{relative}: файл больше 5 МиБ, оставлен без разбора."); continue; }
                var bytes = File.ReadAllBytes(path);
                var preview = ParamTableEditing.Preview(bytes, info.Name);
                if (preview.Rows.Count == 0) { warnings.Add($"{relative}: файл пустой или не содержит распознанных строк."); continue; }
                var noParams = !preview.Rows.Any(r => r.Kind == ParamRowKind.Param);
                if (noParams) { notesOnly++; warnings.Add($"{relative}: сохранён как пояснения, параметры не распознаны."); }
                var description = MatchingOldDescription(old, info.Name, bytes, warnings, relative);
                var history = CompanionHistory(path, warnings, paramRoot);
                if (history.Length > 0) description = string.Join("\n\n", new[] { description, history }.Where(s => s.Length > 0));
                var tags = Path.GetDirectoryName(relative)?.Replace(Path.DirectorySeparatorChar, ',') ?? "";
                var file = new ParamFile { Filename = info.Name, DiskPath = info.DirectoryName!, Description = description, Tags = tags };
                target.AddParamFile(file);
                var table = new ParamTable { Filename = info.Name, DiskPath = info.DirectoryName!,
                    Name = preview.SuggestedName, Tags = tags };
                var reason = "Тестовая копия new/Параметры: " + relative;
                if (description.Length > 0) reason += "\n\n" + description;
                ParamTableEditing.CreateFromImport(target, table, preview.Rows, reason, "Тестовый импорт");
                foreach (var warning in preview.Warnings) warnings.Add($"{relative}: {warning}");
                created++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            { warnings.Add($"{relative}: {ex.Message}"); }
        }
        return new Outcome(created, notesOnly, warnings);
    }

    private static List<string> EnumerateText(string root, List<string> warnings)
    {
        var result = new List<string>();
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                { warnings.Add($"{directory}: ссылка пропущена."); continue; }
                foreach (var child in Directory.EnumerateDirectories(directory)) pending.Push(child);
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    if (!FirmwareTestReparse.SafeEntry(file, File.GetAttributes(file)))
                    { warnings.Add($"{file}: ссылка пропущена."); continue; }
                    if (TextExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) result.Add(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { warnings.Add($"{directory}: {ex.Message}"); }
        }
        return result.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string MatchingOldDescription(IEnumerable<ParamFile> old, string filename, byte[] bytes,
        List<string> warnings, string relative)
    {
        var hash = SHA256.HashData(bytes);
        var descriptions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in old.Where(f => string.Equals(f.Filename, filename, StringComparison.OrdinalIgnoreCase)))
        {
            if (string.IsNullOrWhiteSpace(item.Description) || string.IsNullOrWhiteSpace(item.DiskPath)) continue;
            try
            {
                var source = Path.Combine(item.DiskPath, item.Filename);
                if (!File.Exists(source) || new FileInfo(source).Length != bytes.Length) continue;
                using var input = File.OpenRead(source);
                if (SHA256.HashData(input).SequenceEqual(hash)) descriptions.Add(item.Description.Trim());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { warnings.Add($"{relative}: не удалось сверить прежнее описание."); }
        }
        if (descriptions.Count > 1) { warnings.Add($"{relative}: несколько разных прежних описаний; автоматическая привязка пропущена."); return ""; }
        return descriptions.FirstOrDefault() ?? "";
    }

    private static string CompanionHistory(string path, List<string> warnings, string root)
    {
        if (Path.GetFileName(path).Equals("история изменений.txt", StringComparison.OrdinalIgnoreCase)) return "";
        var candidate = Path.Combine(Path.GetDirectoryName(path)!, "Сопутствующие", Path.GetFileNameWithoutExtension(path), "история изменений.txt");
        if (!File.Exists(candidate)) return "";
        try
        {
            for (var item = new FileInfo(candidate).Directory; item is not null && item.FullName.StartsWith(root, StringComparison.OrdinalIgnoreCase); item = item.Parent)
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("путь истории содержит ссылку");
            if (!FirmwareTestReparse.SafeEntry(candidate, File.GetAttributes(candidate)) || new FileInfo(candidate).Length > MaxTextBytes)
                throw new IOException("история содержит ссылку или слишком велика");
            var (text, _) = TextFileEncoding.DecodeAs(File.ReadAllBytes(candidate), null);
            return text.Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { warnings.Add($"{path}: история не прочитана: {ex.Message}"); return ""; }
    }
}
