using System;
using System.IO;
using System.Linq;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.App.Views;
using Xunit;
using Microsoft.Data.Sqlite;

namespace AntarusPoFinder.Tests;

[Collection("Firmware sandbox environment")]
public class FirmwareSandboxMatchPlanTests
{
    [Fact]
    public void MatchingDisabledPrimaryWithDifferentDocumentationStaysDisabledAndCannotFallBack()
    {
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        var group = db.GetAllEquipmentGroups().First(g => g.Name == "НГР");
        var sub = db.GetSubtypesForGroup(group.Id!.Value).First(s => s.Name == "КНС");
        var mod = db.GetAllModifications().First(m => m.ControllerName == "SMH4");
        var root = Path.Combine(Path.GetTempPath(), "finder-primary-builder-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "old"); var po = Path.Combine(root, "new", "ПО");
        var mirror = Path.Combine(po, "НГР", "КНС", "SMH4", "2.1.0004.0002");
        Directory.CreateDirectory(source); Directory.CreateDirectory(mirror);
        try
        {
            File.WriteAllText(Path.Combine(source, "same.psl"), "same firmware");
            File.WriteAllText(Path.Combine(mirror, "same.psl"), "same firmware");
            File.WriteAllText(Path.Combine(source, "CHANGELOG.md"), "old log");
            File.WriteAllText(Path.Combine(mirror, "CHANGELOG.md"), "new log");
            var sourceId = db.AddFwVersion(new FwVersionRecord { SubtypeId = sub.Id.Value,
                ControllerId = mod.ControllerId, EqPrefix = group.Prefix, SubPrefix = sub.Prefix,
                HwVersion = mod.HwVersion, SwVersion = 2, VersionRaw = "2.1.0004.0002",
                Filename = "same.psl", DiskPath = source, HmiPath = Path.Combine(root, "external-hmi"), Status = FwStatus.Disabled });
            var plan = FirmwareSandboxMatchPlan.Create(db, po);
            var entry = Assert.Single(plan.Entries);
            Assert.Equal(FirmwareTestContentMatch.MatchKind.PrimaryOnly, entry.Match.Kind);
            Assert.Equal(FwStatus.Disabled, entry.Match.Record!.Status);
            var prepared = FirmwareSandboxDatabaseBuilder.Create(temp.Path, Path.Combine(root, "profile"), po);
            Assert.Equal(0, prepared.Verified); // Совпадение одного файла не подтверждает комплект.
            using var sandbox = new Database(prepared.DatabasePath);
            var copied = Assert.Single(sandbox.GetAllFwVersionsWithNames(includeArchived: true));
            Assert.Equal(FwStatus.Disabled, copied.Status);
            Assert.Equal(db.GetFwVersionSyncId(sourceId), copied.SyncId);
            Assert.Equal("", copied.HmiPath);
            var unverified = System.Text.Json.JsonSerializer.Deserialize<FirmwareSandboxUnverified[]>(
                File.ReadAllText(Path.Combine(root, "profile", "sandbox-unverified.json")))!;
            Assert.DoesNotContain(unverified, item => item.Folder == mirror);

            // Совпадение главного файла не позволяет считать активный комплект готовым к загрузке.
            Assert.True(db.EnableFwVersion(sourceId));
            var activeProfile = Path.Combine(root, "profile-active-partial");
            var active = FirmwareSandboxDatabaseBuilder.Create(temp.Path, activeProfile, po);
            Assert.Equal(0, active.Verified);
            using var activeDb = new Database(active.DatabasePath);
            Assert.Empty(activeDb.GetAllFwVersionsWithNames(includeArchived: true));
            var pending = System.Text.Json.JsonSerializer.Deserialize<FirmwareSandboxUnverified[]>(
                File.ReadAllText(Path.Combine(activeProfile, "sandbox-unverified.json")))!;
            Assert.Contains(pending, item => item.Folder == mirror && item.Reason.Contains("комплект не подтверждён"));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }

    [Fact]
    public void SandboxForcesRootAndBlocksLiveIntegrationsEvenWhenSettingsChange()
    {
        using var temp = new TempDb(); using var db = new Database(temp.Path);
        var oldSandbox = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX");
        var oldSource = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SOURCE");
        var root = Path.Combine(Path.GetTempPath(), "finder-sandbox-root-" + Guid.NewGuid().ToString("N"));
        try
        {
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX", "1");
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SOURCE", Path.Combine(root, "ПО"));
            var cfg = new ConfigService(db);
            cfg.Set("root_path", Path.Combine(root, "external"));
            cfg.SetS3Publish(true); cfg.SetEmailEnabled(true); cfg.SetAppAutoUpdate(true);
            cfg.SetServerUrl("https://example.test"); cfg.Set("second_disk_path", Path.Combine(root, "external"));
            Assert.Equal(root, cfg.RootPath());
            Assert.Empty(cfg.SecondDiskPath()); Assert.Empty(cfg.ServerUrl());
            Assert.False(cfg.S3().Enabled); Assert.False(cfg.EmailEnabled()); Assert.False(cfg.AppAutoUpdate());
            Assert.Throws<InvalidOperationException>(() => cfg.SetRootPath(Path.Combine(root, "external")));
            Assert.Throws<InvalidOperationException>(() => cfg.SetSecondDiskPath(Path.Combine(root, "external")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX", oldSandbox);
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SOURCE", oldSource);
        }
    }

    [Fact]
    public void SandboxSearchDoesNotFallbackFromDisabledCurrentOrUnverifiedLine()
    {
        using var temp = new TempDb();
        var old = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX");
        try
        {
            using (var setup = new Database(temp.Path))
            {
                var group = setup.GetAllEquipmentGroups().First(g => g.Name == "НГР");
                var sub = setup.GetSubtypesForGroup(group.Id!.Value).First(s => s.Name == "КНС");
                var mod = setup.GetAllModifications().First(m => m.ControllerName == "SMH4");
                setup.AddFwVersion(new FwVersionRecord { SubtypeId = sub.Id!.Value, ControllerId = mod.ControllerId,
                    HwVersion = mod.HwVersion, SwVersion = 1, VersionRaw = "2.1.004.0001", Status = FwStatus.Active });
                setup.AddFwVersion(new FwVersionRecord { SubtypeId = sub.Id.Value, ControllerId = mod.ControllerId,
                    HwVersion = mod.HwVersion, SwVersion = 2, VersionRaw = "2.1.004.0002", Status = FwStatus.Disabled });
            }
            using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp.Path, Pooling = false }.ToString()))
            {
                raw.Open(); using var cmd = raw.CreateCommand();
                cmd.CommandText = "CREATE TABLE sandbox_suppressed_lines(subtype_id INTEGER,controller_id INTEGER,hw_version INTEGER,sw_version INTEGER,is_opc INTEGER,request_num TEXT,cabinet_sn TEXT,execution TEXT,config_name TEXT)";
                cmd.ExecuteNonQuery();
            }
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX", "1");
            using (var search = new Database(temp.Path))
                Assert.Empty(SearchService.Search(search, "КНС SMH4"));
            using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp.Path, Pooling = false }.ToString()))
            {
                raw.Open(); using var cmd = raw.CreateCommand();
                cmd.CommandText = "UPDATE fw_versions SET status='active' WHERE sw_version=2"; cmd.ExecuteNonQuery();
            }
            using (var search = new Database(temp.Path))
                Assert.NotEmpty(SearchService.Search(search, "КНС SMH4"));
            using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp.Path, Pooling = false }.ToString()))
            {
                raw.Open(); using var cmd = raw.CreateCommand();
                cmd.CommandText = "INSERT INTO sandbox_suppressed_lines SELECT subtype_id,controller_id,hw_version,sw_version,is_opc,request_num,cabinet_sn,execution,config_name FROM fw_versions ORDER BY sw_version DESC LIMIT 1"; cmd.ExecuteNonQuery();
            }
            using (var search = new Database(temp.Path))
                Assert.Empty(SearchService.Search(search, "КНС SMH4"));
        }
        finally { Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX", old); }
    }

    [Fact]
    public void SandboxSuppressionRespectsVersionOpcAndExecution()
    {
        using var temp = new TempDb();
        var old = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX");
        try
        {
            using (var setup = new Database(temp.Path))
            {
                var group = setup.GetAllEquipmentGroups().First(g => g.Name == "НГР");
                var sub = setup.GetSubtypesForGroup(group.Id!.Value).First(s => s.Name == "КНС");
                var mod = setup.GetAllModifications().First(m => m.ControllerName == "SMH4");
                foreach (var (opc, execution, version) in new[] { (false, "A", 2), (false, "B", 2), (true, "", 2) })
                    setup.AddFwVersion(new FwVersionRecord { SubtypeId = sub.Id.Value, ControllerId = mod.ControllerId,
                        HwVersion = mod.HwVersion, SwVersion = version, VersionRaw = "2.1.0004.0002", IsOpc = opc,
                        RequestNum = opc ? "123" : "", Execution = execution, Status = FwStatus.Active });
            }
            using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp.Path, Pooling = false }.ToString()))
            {
                raw.Open(); using var cmd = raw.CreateCommand();
                cmd.CommandText = "CREATE TABLE sandbox_suppressed_lines(subtype_id INTEGER,controller_id INTEGER,hw_version INTEGER,sw_version INTEGER,is_opc INTEGER,request_num TEXT,cabinet_sn TEXT,execution TEXT,config_name TEXT)";
                cmd.ExecuteNonQuery();
                // Непроверенная старая версия не скрывает новую и ОПЦ.
                cmd.CommandText = "INSERT INTO sandbox_suppressed_lines SELECT subtype_id,controller_id,hw_version,1,0,'','',NULL,NULL FROM fw_versions LIMIT 1";
                cmd.ExecuteNonQuery();
            }
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX", "1");
            using (var db = new Database(temp.Path))
                Assert.Equal(3, db.SearchFwVersions(Array.Empty<string>(), showAllVersions: true).Count);
            using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp.Path, Pooling = false }.ToString()))
            {
                raw.Open(); using var cmd = raw.CreateCommand();
                cmd.CommandText = "UPDATE sandbox_suppressed_lines SET sw_version=2,execution='A',config_name=''"; cmd.ExecuteNonQuery();
            }
            using (var db = new Database(temp.Path))
            {
                var visible = db.SearchFwVersions(Array.Empty<string>(), showAllVersions: true);
                Assert.Equal(2, visible.Count);
                Assert.Contains(visible, r => r.Row.IsOpc);
                Assert.Contains(visible, r => r.Row.Execution == "B");
            }
        }
        finally { Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX", old); }
    }

    [Fact]
    public void DisabledCurrentInOneConfigurationDoesNotHideAnotherConfiguration()
    {
        using var temp = new TempDb();
        var old = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX");
        try
        {
            using (var setup = new Database(temp.Path))
            {
                var group = setup.GetAllEquipmentGroups().First(g => g.Name == "НГР");
                var sub = setup.GetSubtypesForGroup(group.Id!.Value).First(s => s.Name == "КНС");
                var mod = setup.GetAllModifications().First(m => m.ControllerName == "SMH4");
                foreach (var (config, status) in new[] { ("A", FwStatus.Disabled), ("B", FwStatus.Active) })
                {
                    var id = setup.AddFwVersion(new FwVersionRecord { SubtypeId = sub.Id.Value, ControllerId = mod.ControllerId,
                        HwVersion = mod.HwVersion, SwVersion = 2, VersionRaw = "2.1.0004.0002",
                        Execution = "E", ConfigName = config, Status = status });
                    if (status == FwStatus.Active) setup.MarkFwVersionReleased(id);
                }
            }
            using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp.Path, Pooling = false }.ToString()))
            {
                raw.Open(); using var cmd = raw.CreateCommand();
                cmd.CommandText = "CREATE TABLE sandbox_suppressed_lines(subtype_id INTEGER,controller_id INTEGER,hw_version INTEGER,sw_version INTEGER,is_opc INTEGER,request_num TEXT,cabinet_sn TEXT,execution TEXT,config_name TEXT)";
                cmd.ExecuteNonQuery();
            }
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX", "1");
            using var db = new Database(temp.Path);
            var visible = db.SearchFwVersions(new[] { "КНС" }, showAllVersions: false);
            Assert.Contains(visible, x => x.Row.ConfigName == "B");
            Assert.DoesNotContain(visible, x => x.Row.ConfigName == "A");
        }
        finally { Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX", old); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SuppressedVerifiedVersionRemainsVisibleOnlyForReviewWithoutDisabledDuplicates(bool manualCurrent)
    {
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        var group = db.GetAllEquipmentGroups().First(g => g.Name == "НГР");
        var sub = db.GetSubtypesForGroup(group.Id!.Value).First(s => s.Name == "КНС");
        var mod = db.GetAllModifications().First(m => m.ControllerName == "SMH4");
        var root = Path.Combine(Path.GetTempPath(), "finder-suppressed-display-" + Guid.NewGuid().ToString("N"));
        var po = Path.Combine(root, "new", "ПО");
        var source = Path.Combine(root, "old-active");
        var disabledSource = Path.Combine(root, "old-disabled");
        const string known = "2.1.0004.0002.20260102_0000";
        const string unknown = "2.1.0004.0002.20260101_0000";
        var disabled = manualCurrent ? "2.1.0004.0001.20251201_0000" : "2.1.0004.0003.20270101_0000";
        string Folder(string version) => Path.Combine(po, "НГР", "КНС", "SMH4", version);
        foreach (var dir in new[] { source, disabledSource, Folder(known), Folder(unknown), Folder(disabled) })
            Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(source, "fw.psl"), "confirmed active");
        File.WriteAllText(Path.Combine(Folder(known), "fw.psl"), "confirmed active");
        File.WriteAllText(Path.Combine(Folder(unknown), "fw.psl"), "unrelated contents");
        File.WriteAllText(Path.Combine(disabledSource, "fw.psl"), "disabled");
        File.WriteAllText(Path.Combine(Folder(disabled), "fw.psl"), "disabled");
        try
        {
            var disabledId = 0;
            foreach (var (version, sw, status, path) in new[] {
                (known, 2, FwStatus.Active, source), (disabled, manualCurrent ? 1 : 3, FwStatus.Disabled, disabledSource) })
            {
                var id = db.AddFwVersion(new FwVersionRecord { SubtypeId = sub.Id.Value,
                    ControllerId = mod.ControllerId, EqPrefix = group.Prefix, SubPrefix = sub.Prefix,
                    HwVersion = mod.HwVersion, SwVersion = sw, VersionRaw = version,
                    Filename = "fw.psl", DiskPath = path, Status = status });
                if (status == FwStatus.Active) db.MarkFwVersionReleased(id);
                else disabledId = id;
            }
            var profile = Path.Combine(root, "profile");
            FirmwareSandboxDatabaseBuilder.Create(temp.Path, profile, po);
            var visible = System.Text.Json.JsonSerializer.Deserialize<FirmwareSandboxUnverified[]>(
                File.ReadAllText(Path.Combine(profile, "sandbox-unverified.json")))!;
            var blocked = Assert.Single(visible.Where(x => x.DisplayOnly));
            Assert.Equal(known, blocked.Version);
            Assert.Contains(manualCurrent ? "текущая версия" : "другая выключенная версия — текущая", blocked.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.Single(visible.Where(x => !x.DisplayOnly && x.Version == unknown));
            Assert.DoesNotContain(visible, x => x.Version == disabled);
            Assert.DoesNotContain(InstructionUnverifiedSource.Parse(System.Text.Json.JsonSerializer.Serialize(visible)),
                x => x.VersionRaw == known);

            // Выключенная старая версия явно выбрана текущей: активная новая не должна
            // исчезать из обзора, хотя обычная выдача верно скрывает её как нетекущую.
            File.Delete(Path.Combine(Folder(unknown), "fw.psl"));
            Directory.Delete(Folder(unknown));
            using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp.Path, Pooling = false }.ToString()))
            {
                raw.Open(); using var cmd = raw.CreateCommand();
                cmd.CommandText = "UPDATE fw_versions SET manual_current=$manual WHERE id=$id";
                cmd.Parameters.AddWithValue("$manual", manualCurrent ? 1 : 0);
                cmd.Parameters.AddWithValue("$id", disabledId); cmd.ExecuteNonQuery();
            }
            var profileWithDisabledCurrent = Path.Combine(root, "profile-disabled-current");
            FirmwareSandboxDatabaseBuilder.Create(temp.Path, profileWithDisabledCurrent, po);
            var disabledCurrentItems = System.Text.Json.JsonSerializer.Deserialize<FirmwareSandboxUnverified[]>(
                File.ReadAllText(Path.Combine(profileWithDisabledCurrent, "sandbox-unverified.json")))!;
            var activePreview = Assert.Single(disabledCurrentItems);
            Assert.Equal(known, activePreview.Version);
            Assert.True(activePreview.DisplayOnly);
            Assert.True(activePreview.DisabledCurrent);
            Assert.Contains("другая выключенная версия — текущая", activePreview.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(disabledCurrentItems, x => x.Version == disabled);
            Assert.Empty(InstructionUnverifiedSource.Parse(System.Text.Json.JsonSerializer.Serialize(disabledCurrentItems)));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var safeRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
            var absolute = Path.GetFullPath(root);
            if (!absolute.StartsWith(safeRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unsafe temporary path.");
            if (Directory.Exists(absolute)) Directory.Delete(absolute, true);
        }
    }

    [Fact]
    public void ScansMirrorAndReadsStatusFromMatchingSnapshotWithoutChangingIt()
    {
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        var group = db.GetAllEquipmentGroups().First(g => g.Name == "НГР");
        var sub = db.GetSubtypesForGroup(group.Id!.Value).First(s => s.Name == "КНС");
        var mod = db.GetAllModifications().First(m => m.ControllerName == "SMH4");
        const string version = "2.1.004.0001.20260101_0000";
        var root = Path.Combine(Path.GetTempPath(), "finder-match-plan-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "old");
        var sourceOther = Path.Combine(root, "old-other-execution");
        var po = Path.Combine(root, "new", "ПО");
        var mirror = Path.Combine(po, "НГР", "КНС", "SMH4", version);
        var oldDoc = Path.Combine(root, "old-docs", "ПО", "docs", "readme.pdf");
        var newDoc = Path.Combine(po, "docs", "readme.pdf");
        Directory.CreateDirectory(source); Directory.CreateDirectory(sourceOther); Directory.CreateDirectory(mirror);
        Directory.CreateDirectory(Path.GetDirectoryName(oldDoc)!); Directory.CreateDirectory(Path.GetDirectoryName(newDoc)!);
        File.WriteAllText(oldDoc, "original documentation"); File.WriteAllText(newDoc, "original documentation");
        File.WriteAllText(Path.Combine(source, "same.psl"), "contents");
        File.WriteAllText(Path.Combine(sourceOther, "same.psl"), "other execution");
        File.WriteAllText(Path.Combine(mirror, "same.psl"), "contents");
        try
        {
            var id = db.AddFwVersion(new FwVersionRecord { SubtypeId = sub.Id.Value,
                ControllerId = mod.ControllerId, EqPrefix = group.Prefix, SubPrefix = sub.Prefix,
                HwVersion = mod.HwVersion, SwVersion = 1, VersionRaw = version,
                Filename = "same.psl", DiskPath = source, InstructionsPath = oldDoc, Status = FwStatus.Disabled });
            db.AddFwVersion(new FwVersionRecord { SubtypeId = sub.Id.Value, ControllerId = mod.ControllerId,
                HwVersion = mod.HwVersion, SwVersion = 2, VersionRaw = "2.1.004.0002",
                Filename = "same.psl", DiskPath = sourceOther, Execution = "другое", Status = FwStatus.Active });
            var plan = FirmwareSandboxMatchPlan.Create(db, po);
            var entry = Assert.Single(plan.Entries);
            Assert.True(entry.Match.Kind == FirmwareTestContentMatch.MatchKind.Verified,
                $"{entry.Match.Reason}; candidate HW={entry.Candidate.Version.HwVersion}; source HW={mod.HwVersion}");
            Assert.Equal(FwStatus.Disabled, entry.Match.Record!.Status);
            Assert.Equal(FwStatus.Disabled, db.GetFwVersionById(id)!.Status);
            // Одинаковый каталог с двумя файлами не подтверждает, какой из них относится
            // к записи базы: сканер не должен присвоить статус первому попавшемуся файлу.
            File.WriteAllText(Path.Combine(source, "second.psl"), "different firmware");
            File.WriteAllText(Path.Combine(mirror, "second.psl"), "different firmware");
            var multiplePrimary = Assert.Single(FirmwareSandboxMatchPlan.Create(db, po).Entries).Match;
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Unknown, multiplePrimary.Kind);
            Assert.Null(multiplePrimary.Record);
            File.Delete(Path.Combine(source, "second.psl"));
            File.Delete(Path.Combine(mirror, "second.psl"));
            var renumbered = Path.Combine(po, "НГР", "КНС", "SMH4", "2.1.004.0002.20260101_0001");
            Directory.Move(mirror, renumbered);
            var renamedMatch = Assert.Single(FirmwareSandboxMatchPlan.Create(db, po).Entries).Match;
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Unknown, renamedMatch.Kind);
            Assert.Null(renamedMatch.Record);
            Directory.Move(renumbered, mirror);
            var duplicate = Path.Combine(po, "НГР", "КНС", "SMH4", "2.1.004.0002.20260101_0001");
            Directory.CreateDirectory(duplicate);
            File.WriteAllText(Path.Combine(duplicate, "same.psl"), "contents");
            var repeated = FirmwareSandboxMatchPlan.Create(db, po).Entries;
            Assert.Equal(2, repeated.Count);
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Verified, repeated.Single(e => e.Candidate.VersionDir == mirror).Match.Kind);
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Unknown, repeated.Single(e => e.Candidate.VersionDir == duplicate).Match.Kind);
            File.Delete(Path.Combine(duplicate, "same.psl"));
            Directory.Delete(duplicate);
            File.WriteAllText(Path.Combine(sourceOther, "same.psl"), "contents");
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Ambiguous, Assert.Single(FirmwareSandboxMatchPlan.Create(db, po).Entries).Match.Kind);
            File.WriteAllText(Path.Combine(sourceOther, "same.psl"), "other execution");
            using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp.Path, Pooling = false }.ToString()))
            {
                raw.Open(); using var cmd = raw.CreateCommand();
                cmd.CommandText = "UPDATE fw_versions SET manual_current=1 WHERE id=$id; CREATE TABLE test_paths(id INTEGER PRIMARY KEY, disk_path TEXT); INSERT INTO test_paths(disk_path) VALUES($path)";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$path", Path.Combine(root, "outside", "file")); cmd.ExecuteNonQuery();
            }
            var profile = Path.Combine(root, "profile");
            var prepared = FirmwareSandboxDatabaseBuilder.Create(temp.Path, profile, po);
            Assert.Equal(1, prepared.Verified);
            FirmwareSandboxGuard.Validate(profile, po);
            using (var sandbox = new Database(prepared.DatabasePath))
            {
                var preparedRow = Assert.Single(sandbox.GetAllFwVersionsWithNames(includeArchived: true));
                Assert.Equal(FwStatus.Disabled, preparedRow.Status);
                Assert.Equal(db.GetFwVersionSyncId(id), preparedRow.SyncId);
                Assert.True(preparedRow.ManualCurrent);
                Assert.Equal(mirror, preparedRow.DiskPath);
                Assert.Equal(newDoc, preparedRow.InstructionsPath);
            }
            using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = prepared.DatabasePath, Pooling = false }.ToString()))
            {
                raw.Open(); using var cmd = raw.CreateCommand(); cmd.CommandText = "SELECT disk_path FROM test_paths";
                Assert.Equal("", cmd.ExecuteScalar());
            }
            Assert.Equal(source, db.GetFwVersionById(id)!.DiskPath);
            File.WriteAllText(newDoc, "different documentation");
            var mismatchProfile = Path.Combine(root, "profile-doc-mismatch");
            var mismatch = FirmwareSandboxDatabaseBuilder.Create(temp.Path, mismatchProfile, po);
            using (var sandbox = new Database(mismatch.DatabasePath))
                Assert.Equal("", Assert.Single(sandbox.GetAllFwVersionsWithNames(includeArchived: true)).InstructionsPath);
            Assert.Contains(mismatch.Unverified, warning => warning.Contains("Инструкция"));
            File.WriteAllText(newDoc, "original documentation");
            // В одной линии подтверждённая выключенная текущая и неизвестная версия:
            // выключенная не должна вернуться через список непроверенных карточек.
            var extra = Path.Combine(po, "НГР", "КНС", "SMH4", "2.1.004.0002");
            Directory.CreateDirectory(extra);
            File.WriteAllText(Path.Combine(extra, "same.psl"), "unknown content");
            var mixedProfile = Path.Combine(root, "profile-mixed");
            FirmwareSandboxDatabaseBuilder.Create(temp.Path, mixedProfile, po);
            var mixedRows = System.Text.Json.JsonSerializer.Deserialize<FirmwareSandboxUnverified[]>(
                File.ReadAllText(Path.Combine(mixedProfile, "sandbox-unverified.json")))!;
            Assert.DoesNotContain(mixedRows, row => row.Folder == mirror);
            Assert.Contains(mixedRows, row => row.Folder == extra);
            Directory.Delete(extra, true);
            File.WriteAllText(Path.Combine(source, "same.psl"), "other");
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Unknown, Assert.Single(FirmwareSandboxMatchPlan.Create(db, po).Entries).Match.Kind);
            var unknownProfile = Path.Combine(root, "profile-unverified");
            var unknownResult = FirmwareSandboxDatabaseBuilder.Create(temp.Path, unknownProfile, po);
            Assert.Equal(0, unknownResult.Verified);
            var unknownRows = System.Text.Json.JsonSerializer.Deserialize<FirmwareSandboxUnverified[]>(
                File.ReadAllText(Path.Combine(unknownProfile, "sandbox-unverified.json")))!;
            var shown = Assert.Single(FirmwareSandboxUnverified.Search(unknownRows, "КНС SMH4"));
            Assert.Equal(mirror, shown.Folder);
            Assert.Empty(FirmwareSandboxUnverified.Search(unknownRows, "несуществующая"));
            Assert.Empty(FirmwareSandboxUnverified.Search(unknownRows, "КНС", exact: true));
            Assert.Empty(FirmwareSandboxUnverified.Search(unknownRows, "КНС", hasFilters: true));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }
}

[CollectionDefinition("Firmware sandbox environment", DisableParallelization = true)]
public class FirmwareSandboxEnvironmentCollection { }
