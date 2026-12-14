using System;
using System.IO;
using System.Diagnostics;
using AntarusPoFinder.Core.Services;
using Microsoft.Data.Sqlite;

namespace AntarusPoFinder.App.Services;

/// <summary>Fail closed before creating any services or background tasks in the isolated process.</summary>
public static class FirmwareSandboxGuard
{
    public static bool Active => Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX") == "1";

    // Снимок статуса может устареть после построения тестовой копии.
    public static bool CanDeployToPlc(bool sandbox) => !sandbox;

    /// <summary>Starts a second Finder process against an already prepared, isolated local mirror.</summary>
    public static void Start(string profile, string source)
    {
        Validate(profile, source);
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !Path.GetFileName(executable).StartsWith("AntarusPoFinder", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Запустите установленную бета-версию Finder.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        start.Environment["ANTARUS_TEST_APPDATA"] = Path.GetFullPath(profile);
        start.Environment["ANTARUS_TEST_INSTANCE_ID"] = "firmware-mirror";
        start.Environment["ANTARUS_FIRMWARE_TEST_SANDBOX"] = "1";
        start.Environment["ANTARUS_FIRMWARE_TEST_SOURCE"] = Path.GetFullPath(source);
        Process.Start(start);
    }

    public static void Validate(string? profile, string? source)
    {
        if (string.IsNullOrWhiteSpace(profile) || string.IsNullOrWhiteSpace(source))
            throw new InvalidOperationException("Не задана изолированная база или локальная копия ПО.");
        var appData = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile));
        var po = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var existing in new[] { "AntarusPoFinder", "AntarusPoFinderBeta" })
            if (Inside(appData, Path.Combine(localAppData, existing)) || Inside(Path.Combine(localAppData, existing), appData))
                throw new InvalidOperationException("Профиль песочницы должен быть отдельно от установленного Finder.");
        EnsureLocal(appData);
        EnsureLocal(po);
        if (!string.Equals(Path.GetFileName(po), "ПО", StringComparison.OrdinalIgnoreCase) || !Directory.Exists(po))
            throw new InvalidOperationException("Выберите локальную копию папки ПО.");
        var root = Path.GetDirectoryName(po) ?? throw new InvalidOperationException("Не найден корень копии.");
        if (Inside(appData, root) || Inside(root, appData))
            throw new InvalidOperationException("Профиль и копия должны находиться в разных каталогах.");
        var dbPath = Path.Combine(appData, "po_finder.db");
        if (!File.Exists(dbPath)) throw new InvalidOperationException("Изолированная база не подготовлена.");
        if (!File.Exists(Path.Combine(appData, "sandbox-unverified.txt")))
            throw new InvalidOperationException("Отсутствует список непроверенных версий.");
        if (!File.Exists(Path.Combine(appData, "sandbox-unverified.json")))
            throw new InvalidOperationException("Отсутствуют карточки непроверенных версий.");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='sandbox_suppressed_lines'";
        if (Convert.ToInt32(cmd.ExecuteScalar()) != 1)
            throw new InvalidOperationException("База копии ещё не подготовлена и не проверена.");
        cmd.CommandText = "SELECT count(*) FROM pragma_table_info('sandbox_suppressed_lines') WHERE name IN ('sw_version','is_opc','request_num','cabinet_sn','execution','config_name')";
        if (Convert.ToInt32(cmd.ExecuteScalar()) != 6)
            throw new InvalidOperationException("Тестовый профиль создан старой версией. Подготовьте его заново для безопасного поиска.");
        cmd.CommandText = "SELECT disk_path, local_path, io_map_path, instructions_path, hmi_path, modbus_map_path FROM fw_versions";
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
            for (var i = 0; i < rows.FieldCount; i++)
            {
                if (rows.IsDBNull(i)) continue;
                var value = rows.GetString(i).Trim();
                if (value.Length == 0) continue;
                if (!Path.IsPathFullyQualified(value) || !Inside(Path.GetFullPath(value), root))
                    throw new InvalidOperationException("База копии содержит исходные пути; сначала необходимо безопасно сопоставить версии и перенести пути в копию.");
            }
        rows.Close();
        FirmwareSandboxPaths.Validate(dbPath, root, appData);
    }

    private static void EnsureLocal(string path)
    {
        if (new Uri(path).IsUnc) throw new InvalidOperationException("Песочница должна находиться на локальном диске.");
        var drive = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(drive) || new DriveInfo(drive).DriveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory)
            throw new InvalidOperationException("Песочница должна находиться на доступном локальном диске.");
        for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent)
            if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Путь песочницы содержит ссылку.");
    }

    private static bool Inside(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
