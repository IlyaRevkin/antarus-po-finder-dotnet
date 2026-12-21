using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using Microsoft.Data.Sqlite;

namespace AntarusPoFinder.App.Services;

/// <summary>Создаёт новую БД песочницы. Оригинальный снимок и дерево ПО не изменяются.</summary>
public static class FirmwareSandboxDatabaseBuilder
{
    public sealed record Outcome(string DatabasePath, int Verified, IReadOnlyList<string> Unverified);

    public static Outcome Create(string snapshotPath, string destinationProfile, string localPo,
        CancellationToken cancellationToken = default, Action<int, int>? progress = null)
    {
        var source = Path.GetFullPath(snapshotPath);
        var profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationProfile));
        var po = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPo));
        if (!File.Exists(source)) throw new FileNotFoundException("Не найден снимок базы.", source);
        if (!Directory.Exists(po) || !string.Equals(Path.GetFileName(po), "ПО", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Не найдена локальная копия ПО.");
        var root = Path.GetDirectoryName(po) ?? throw new IOException("Не найден корень копии.");
        RequireLocal(profile); RequireLocal(po);
        if (Inside(profile, root) || Inside(root, profile)) throw new IOException("Профиль должен быть вне дерева копии.");
        Directory.CreateDirectory(profile);
        var destination = Path.Combine(profile, "po_finder.db");
        if (File.Exists(destination)) throw new IOException("База профиля уже существует; выберите новый профиль.");
        using (var from = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        using (var to = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destination, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
        {
            from.Open(); to.Open(); from.BackupDatabase(to);
        }

        FirmwareSandboxMatchPlan.Plan plan;
        var omissions = new List<string>();
        using (var snapshot = new Database(destination))
        {
            plan = FirmwareSandboxMatchPlan.Create(snapshot, po, cancellationToken, progress);
            foreach (var row in snapshot.GetAllFwVersionsWithNames(includeArchived: true))
            {
                if (!string.IsNullOrWhiteSpace(row.HmiPath)) omissions.Add($"{row.DisplayVersion}: HMI не перенесён: {row.HmiPath}");
                if (!string.IsNullOrWhiteSpace(row.Execution) || !string.IsNullOrWhiteSpace(row.ConfigName))
                    omissions.Add($"{row.DisplayVersion}: исполнение {row.Execution}, конфигурация {row.ConfigName} проверяются по содержимому; при неоднозначности не привязаны.");
                if (row.Id is int id)
                    foreach (var attachment in snapshot.GetFwAttachments(id))
                        omissions.Add($"{row.DisplayVersion}: вложение не перенесено: {attachment.DiskPath}");
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        PurgeFirmwareAndQueues(destination);
        var warnings = new List<string>(plan.Errors);
        warnings.Add("Исторические QR-ссылки и непривязанные вложения в тестовый профиль не перенесены.");
        warnings.AddRange(omissions);
        var verified = 0;
        var metadata = new List<(int Id, bool Current, bool Archived, string Uploaded)>();
        var candidatesToCheck = new List<(int Id, FwDiskCandidate Candidate)>();
        var suppressedForDisplay = new List<FirmwareSandboxUnverified>();
        using (var db = new Database(destination))
        {
            foreach (var entry in plan.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var disabledPrimary = entry.Match.Kind == FirmwareTestContentMatch.MatchKind.PrimaryOnly &&
                    entry.Match.Record?.Status == FwStatus.Disabled;
                if ((entry.Match.Kind != FirmwareTestContentMatch.MatchKind.Verified && !disabledPrimary) || entry.Match.Record is null)
                {
                    warnings.Add($"{entry.Candidate.VersionDir}: {entry.Match.Reason}");
                    continue;
                }
                var row = entry.Match.Record;
                if (disabledPrimary)
                    warnings.Add($"{entry.Candidate.VersionDir}: выключенная версия определена по главному файлу; комплект и связанные данные требуют проверки.");
                var wasReleased = row.Released;
                var wasCurrent = row.ManualCurrent;
                var wasArchived = row.Archived;
                var uploadedAt = row.UploadDate;
                row.Id = null;
                row.DiskPath = entry.Candidate.VersionDir;
                row.Filename = entry.Candidate.Filename;
                row.EqPrefix = entry.Candidate.Version.EqPrefix;
                row.SubPrefix = entry.Candidate.Version.SubPrefix;
                row.HwVersion = entry.Candidate.Version.HwVersion;
                row.SwVersion = entry.Candidate.Version.SwVersion;
                row.DtStr = entry.Candidate.Version.DtStr;
                row.VersionRaw = entry.Candidate.Version.Raw;
                row.IoMapPath = VerifiedDocument(po, row.IoMapPath, warnings, "Карта входов/выходов");
                row.InstructionsPath = VerifiedDocument(po, row.InstructionsPath, warnings, "Инструкция");
                row.ModbusMapPath = VerifiedDocument(po, row.ModbusMapPath, warnings, "Карта Modbus");
                row.LocalPath = row.HmiPath = "";
                if (!Guid.TryParse(row.SyncId, out var syncId) || syncId == Guid.Empty)
                    row.SyncId = FirmwareSandboxIdentity.SandboxId(po, row.DiskPath, row.IsOpc, row.Execution, row.ConfigName);
                row.CopyOf = "";
                row.AuthorId = null;
                var id = db.AddFwVersion(row);
                if (wasReleased) db.MarkFwVersionReleased(id);
                // Штатный SetFwVersionManualCurrent отвергает выключенную версию, но в этой
                // копии её исходная отметка должна сохраниться, чтобы поиск не подменил её старой.
                metadata.Add((id, wasCurrent, wasArchived, uploadedAt));
                if (!disabledPrimary && !wasArchived && row.Status == FwStatus.Active)
                    candidatesToCheck.Add((id, entry.Candidate));
                if (!disabledPrimary) verified++;
            }
            var cfg = new ConfigService(db);
            cfg.SetRootPath(root); cfg.SetSecondDiskPath(""); cfg.SetS3Publish(false); cfg.SetBackupToS3(false);
            cfg.SetBackupEnabled(false); cfg.SetEmailEnabled(false); cfg.SetAutoDiagnosticsEnabled(false); cfg.SetAppAutoUpdate(false);
        }
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destination, Pooling = false }.ToString()))
        {
            db.Open(); using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE fw_versions SET manual_current=$current, archived=$archived, upload_date=$uploaded WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", 0); cmd.Parameters.AddWithValue("$current", 0);
            cmd.Parameters.AddWithValue("$archived", 0); cmd.Parameters.AddWithValue("$uploaded", "");
            foreach (var item in metadata)
            {
                cmd.Parameters["$id"].Value = item.Id; cmd.Parameters["$current"].Value = item.Current ? 1 : 0;
                cmd.Parameters["$archived"].Value = item.Archived ? 1 : 0;
                cmd.Parameters["$uploaded"].Value = item.Uploaded; cmd.ExecuteNonQuery();
            }
            cmd.Parameters.Clear();
            cmd.CommandText = "CREATE TABLE sandbox_suppressed_lines(subtype_id INTEGER NOT NULL, controller_id INTEGER NOT NULL, hw_version INTEGER NOT NULL, sw_version INTEGER NOT NULL, is_opc INTEGER NOT NULL, request_num TEXT NOT NULL, cabinet_sn TEXT NOT NULL, execution TEXT, config_name TEXT)";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "INSERT INTO sandbox_suppressed_lines VALUES($s,$c,$h,$sw,$opc,$request,$serial,$execution,$config)";
            cmd.Parameters.AddWithValue("$s", 0); cmd.Parameters.AddWithValue("$c", 0); cmd.Parameters.AddWithValue("$h", 0);
            cmd.Parameters.AddWithValue("$sw", 0); cmd.Parameters.AddWithValue("$opc", 0);
            cmd.Parameters.AddWithValue("$request", ""); cmd.Parameters.AddWithValue("$serial", "");
            cmd.Parameters.AddWithValue("$execution", DBNull.Value); cmd.Parameters.AddWithValue("$config", DBNull.Value);
            foreach (var entry in plan.Entries.Where(x => x.Match.Kind != FirmwareTestContentMatch.MatchKind.Verified &&
                !(x.Match.Kind == FirmwareTestContentMatch.MatchKind.PrimaryOnly && x.Match.Record?.Status == FwStatus.Disabled)))
            {
                cmd.Parameters["$s"].Value = entry.Candidate.Target.SubtypeId;
                cmd.Parameters["$c"].Value = entry.Candidate.Target.ControllerId;
                cmd.Parameters["$h"].Value = entry.Candidate.Version.HwVersion;
                cmd.Parameters["$sw"].Value = entry.Candidate.Version.SwVersion;
                cmd.Parameters["$opc"].Value = entry.Candidate.IsOpc ? 1 : 0;
                var (request, serial) = entry.Candidate.IsOpc
                    ? entry.Candidate.OpcMarkers ?? FirmwareNaming.ParseOpcMarkers(entry.Candidate.Filename) : ("", "");
                cmd.Parameters["$request"].Value = request.Trim(); cmd.Parameters["$serial"].Value = serial.Trim();
                // Непроверенное исполнение неизвестно: блокируем все исполнения только
                // внутри данного ОПЦ/шкафа. Подтверждённая область не влияет на соседние.
                cmd.Parameters["$execution"].Value = (object?)entry.Match.Record?.Execution ?? DBNull.Value;
                cmd.Parameters["$config"].Value = (object?)entry.Match.Record?.ConfigName ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }
            // Те же условия, что у ограничения в Database.Search: подтверждённая активная
            // версия может быть скрыта из выдачи из-за непроверенной версии той же линии.
            // Показываем её отдельно только для обзора, не выдавая за текущую.
            cmd.Parameters.Clear();
            cmd.CommandText = @"SELECT CASE WHEN EXISTS (
                    SELECT 1 FROM fw_versions d
                    WHERE d.subtype_id=fv.subtype_id AND d.controller_id=fv.controller_id AND d.hw_version=fv.hw_version
                      AND IFNULL(d.execution,'')=IFNULL(fv.execution,'') AND IFNULL(d.config_name,'')=IFNULL(fv.config_name,'') AND d.is_opc=fv.is_opc
                      AND IFNULL(d.request_num,'')=IFNULL(fv.request_num,'') AND IFNULL(d.cabinet_sn,'')=IFNULL(fv.cabinet_sn,'')
                      AND d.archived=0 AND d.status='disabled' AND IFNULL(d.deleted_at,'')=''
              AND (d.manual_current=1 OR (
                  NOT EXISTS (SELECT 1 FROM fw_versions m WHERE m.subtype_id=d.subtype_id AND m.controller_id=d.controller_id
                      AND m.hw_version=d.hw_version AND IFNULL(m.execution,'')=IFNULL(d.execution,'') AND IFNULL(m.config_name,'')=IFNULL(d.config_name,'') AND m.is_opc=d.is_opc
                      AND IFNULL(m.request_num,'')=IFNULL(d.request_num,'') AND IFNULL(m.cabinet_sn,'')=IFNULL(d.cabinet_sn,'')
                      AND m.archived=0 AND IFNULL(m.deleted_at,'')='' AND IFNULL(m.status,'active')!='rolled_back' AND m.manual_current=1)
                  AND NOT EXISTS (SELECT 1 FROM fw_versions n WHERE n.subtype_id=d.subtype_id AND n.controller_id=d.controller_id
                      AND n.hw_version=d.hw_version AND IFNULL(n.execution,'')=IFNULL(d.execution,'') AND IFNULL(n.config_name,'')=IFNULL(d.config_name,'') AND n.is_opc=d.is_opc
                      AND IFNULL(n.request_num,'')=IFNULL(d.request_num,'') AND IFNULL(n.cabinet_sn,'')=IFNULL(d.cabinet_sn,'')
                      AND n.archived=0 AND IFNULL(n.deleted_at,'')='' AND IFNULL(n.status,'active')!='rolled_back'
                      AND (n.sw_version>d.sw_version OR (n.sw_version=d.sw_version AND n.dt_str>d.dt_str)))
              ))
                ) THEN 2 WHEN EXISTS (
                    SELECT 1 FROM sandbox_suppressed_lines u
                    WHERE u.subtype_id=fv.subtype_id AND u.controller_id=fv.controller_id AND u.hw_version=fv.hw_version
                      AND u.sw_version>=fv.sw_version AND u.is_opc=fv.is_opc
                      AND u.request_num=IFNULL(fv.request_num,'') COLLATE NOCASE
                      AND u.cabinet_sn=IFNULL(fv.cabinet_sn,'') COLLATE NOCASE
                      AND (u.execution IS NULL OR u.execution=IFNULL(fv.execution,'') COLLATE NOCASE)
                      AND (u.config_name IS NULL OR u.config_name=IFNULL(fv.config_name,'') COLLATE NOCASE)
                ) THEN 1 ELSE 0 END FROM fw_versions fv
                WHERE fv.id=$id AND fv.status='active' AND fv.archived=0";
            cmd.Parameters.AddWithValue("$id", 0);
            foreach (var item in candidatesToCheck)
            {
                cmd.Parameters["$id"].Value = item.Id;
                var reason = Convert.ToInt32(cmd.ExecuteScalar());
                if (reason == 0) continue;
                var c = item.Candidate;
                suppressedForDisplay.Add(new FirmwareSandboxUnverified(c.Target.GroupName, c.Target.SubtypeName,
                    c.Target.ControllerName, c.Version.Raw, c.VersionDir, c.Filename,
                    c.Changelog?.Description ?? "", string.Join(" ", c.Changelog?.Tags ?? new()), c.IsOpc,
                    reason == 2 ? "Другая выключенная версия — текущая; этот вариант показан только для обзора."
                        : "Файл сопоставлен, но текущая версия линии не определена из-за другой непроверенной версии.")
                    { DisplayOnly = true, DisabledCurrent = reason == 2 });
            }
        }
        var parameters = FirmwareSandboxParamImport.Import(destination, root);
        warnings.AddRange(parameters.Warnings.Select(w => "Параметры: " + w));
        using (var stream = new FileStream(Path.Combine(profile, "sandbox-parameters.txt"), FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)))
        {
            writer.WriteLine($"Импортировано таблиц: {parameters.Documents}; только пояснения: {parameters.NotesOnly}.");
            foreach (var warning in parameters.Warnings) writer.WriteLine(warning);
        }
        using (var stream = new FileStream(Path.Combine(profile, "sandbox-unverified.txt"), FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)))
            foreach (var warning in warnings) writer.WriteLine(warning);
        // Подтверждённые версии заблокированной линии не становятся «непроверенными» карточками:
        // иначе выключенная текущая или более старая версия вернётся в обычную выдачу.
        var visible = plan.Entries.Where(x => x.Match.Kind != FirmwareTestContentMatch.MatchKind.Verified &&
            !(x.Match.Kind == FirmwareTestContentMatch.MatchKind.PrimaryOnly && x.Match.Record?.Status == FwStatus.Disabled))
            .Select(x => new FirmwareSandboxUnverified(x.Candidate.Target.GroupName, x.Candidate.Target.SubtypeName,
                x.Candidate.Target.ControllerName, x.Candidate.Version.Raw, x.Candidate.VersionDir,
                x.Candidate.Filename, x.Candidate.Changelog?.Description ?? "",
                string.Join(" ", x.Candidate.Changelog?.Tags ?? new()), x.Candidate.IsOpc,
                x.Match.Reason)).Concat(suppressedForDisplay).ToArray();
        using (var stream = new FileStream(Path.Combine(profile, "sandbox-unverified.json"), FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            System.Text.Json.JsonSerializer.Serialize(stream, visible);
        FirmwareSandboxPaths.Sanitize(destination, root, profile);
        return new(destination, verified, warnings);
    }

    private static string VerifiedDocument(string po, string original, List<string> warnings, string label)
    {
        if (string.IsNullOrWhiteSpace(original)) return "";
        try
        {
            var candidate = FirmwareTestPath.ExistingPath(po, original);
            if (candidate is not null && File.Exists(original) && File.Exists(candidate))
            {
                using var a = File.OpenRead(original);
                using var b = File.OpenRead(candidate);
                if (System.Security.Cryptography.SHA256.HashData(a).SequenceEqual(System.Security.Cryptography.SHA256.HashData(b)))
                    return candidate;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        warnings.Add($"{label}: не удалось подтвердить содержимое копии {original}; привязка скрыта.");
        return "";
    }

    private static void PurgeFirmwareAndQueues(string path)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys=OFF"; cmd.ExecuteNonQuery();
        using var transaction = db.BeginTransaction(); cmd.Transaction = transaction;
        var names = new List<string>();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'";
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) names.Add(reader.GetString(0));
        foreach (var name in names)
        {
            var quoted = "\"" + name.Replace("\"", "\"\"") + "\"";
            var clear = name is "fw_search_usage" or "fw_usage_shared" or "fw_usage_confirm_feedback" or
                "sync_pending_changes" or "ticket_outbox" or "ticket_storage_seen" or "ticket_sync_applied" or
                "tickets" or "ticket_comments" or "hierarchy_pending_conflicts" or "hierarchy_tombstones" or
                "notifications" or "app_sessions" or "sync_participants" or "hosting_checks";
            if (!clear)
            {
                cmd.CommandText = "PRAGMA foreign_key_list(" + quoted + ")";
                using var foreign = cmd.ExecuteReader();
                while (foreign.Read()) if (string.Equals(foreign.GetString(2), "fw_versions", StringComparison.OrdinalIgnoreCase)) { clear = true; break; }
            }
            if (clear) { cmd.CommandText = "DELETE FROM " + quoted; cmd.ExecuteNonQuery(); }
        }
        cmd.CommandText = "DELETE FROM fw_versions"; cmd.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void RequireLocal(string path)
    {
        if (new Uri(path).IsUnc) throw new IOException("Профиль и копия должны быть локальными.");
        var drive = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(drive) || new DriveInfo(drive).DriveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory)
            throw new IOException("Профиль и копия должны быть на доступном локальном диске.");
        for (var item = new DirectoryInfo(path); item is not null; item = item.Parent)
            if (item.Exists && (item.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Путь содержит ссылку.");
    }
    private static bool Inside(string path, string folder) => path.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
