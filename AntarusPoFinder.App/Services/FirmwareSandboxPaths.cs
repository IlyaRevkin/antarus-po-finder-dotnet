using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace AntarusPoFinder.App.Services;

/// <summary>Удаляет ссылки на внешние пути из копии базы и повторно проверяет их перед запуском.</summary>
public static class FirmwareSandboxPaths
{
    public static void Sanitize(string database, string root, string profile) => Visit(database, root, profile, true);
    public static void Validate(string database, string root, string profile) => Visit(database, root, profile, false);

    private static void Visit(string database, string root, string profile, bool sanitize)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database,
            Mode = sanitize ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        var tables = new List<string>();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'";
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) tables.Add(reader.GetString(0));
        foreach (var table in tables)
        {
            var columns = new List<string>();
            cmd.CommandText = "PRAGMA table_info(" + Quote(table) + ")";
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                {
                    var name = reader.GetString(1);
                    if (IsPathField(name)) columns.Add(name);
                }
            foreach (var column in columns)
                VisitColumn(db, table, column, root, profile, sanitize);
        }
        // Settings stores a heterogeneous key/value pair, so inspect keys explicitly.
        if (tables.Contains("settings"))
        {
            var unsafeKeys = new List<string>();
            cmd.CommandText = "SELECT key,value FROM settings";
            using (var reader = cmd.ExecuteReader()) while (reader.Read())
            {
                var key = reader.GetString(0); var value = reader.IsDBNull(1) ? "" : reader.GetString(1);
                if (key == "loader_exe_path") continue; // the installed loader is an executable, not an output path
                if (IsPathField(key) && Unsafe(value, root, profile)) unsafeKeys.Add(key);
            }
            if (!sanitize && unsafeKeys.Count > 0) throw new IOException("В тестовых настройках остались внешние пути.");
            foreach (var key in unsafeKeys)
            {
                cmd.CommandText = "UPDATE settings SET value='' WHERE key=$key";
                cmd.Parameters.Clear(); cmd.Parameters.AddWithValue("$key", key); cmd.ExecuteNonQuery();
            }
        }
    }

    private static void VisitColumn(SqliteConnection db, string table, string column, string root, string profile, bool sanitize)
    {
        using var cmd = db.CreateCommand();
        var unsafeRows = new List<long>();
        cmd.CommandText = "SELECT rowid," + Quote(column) + " FROM " + Quote(table) + " WHERE typeof(" + Quote(column) + ")='text'";
        using (var reader = cmd.ExecuteReader()) while (reader.Read())
            if (Unsafe(reader.GetString(1), root, profile)) unsafeRows.Add(reader.GetInt64(0));
        if (!sanitize && unsafeRows.Count > 0) throw new IOException("Тестовая база содержит внешние пути: " + table + "." + column);
        foreach (var row in unsafeRows)
        {
            cmd.CommandText = "UPDATE " + Quote(table) + " SET " + Quote(column) + "='' WHERE rowid=$row";
            cmd.Parameters.Clear(); cmd.Parameters.AddWithValue("$row", row); cmd.ExecuteNonQuery();
        }
    }

    private static bool IsPathField(string name) => name.Equals("path", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("_path", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_folder", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("_dir", StringComparison.OrdinalIgnoreCase);
    private static bool Unsafe(string value, string root, string profile)
    {
        var path = value.Trim();
        if (path.Length == 0) return false;
        try
        {
            if (!Path.IsPathFullyQualified(path))
                return path.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries).Contains("..");
            var full = Path.GetFullPath(path);
            return !Inside(full, root) && !Inside(full, profile);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return true; }
    }
    private static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
    private static bool Inside(string path, string folder) => path.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
