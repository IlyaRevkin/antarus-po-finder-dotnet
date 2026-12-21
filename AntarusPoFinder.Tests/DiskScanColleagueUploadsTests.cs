using System;
using System.IO;
using System.Linq;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>Жалоба: «позагружал прошивки на компе коллеги, у себя не вижу». Досмотр диска
/// (HierarchyService.PlanFwSync → ScanFwDisk → ImportFwCandidates) — единственный путь, которым
/// чужая версия попадает в эту базу без участия администратора, и он обязан донести версию целиком:
/// с тегами и описанием из CHANGELOG.md, а нестандартную (ОПЦ) — ещё и с признаком ОПЦ, номером
/// заявки и заводским SN, которые на диске записаны только в имени файла.</summary>
public class DiskScanColleagueUploadsTests : IDisposable
{
    private readonly TempDb _dbFile = new();
    private readonly TempRoot _tempRoot = new();
    private readonly Database _db;
    private readonly HierarchyService _hierarchy;
    private string Root => _tempRoot.Path;

    public DiskScanColleagueUploadsTests()
    {
        _db = new Database(_dbFile.Path);
        _hierarchy = new HierarchyService(_db);
        _hierarchy.EnsureStructure(Root);
    }

    public void Dispose()
    {
        _db.Dispose();
        _dbFile.Dispose();
        _tempRoot.Dispose();
    }

    private (EquipmentGroup group, EquipmentSubType subtype, ControllerModification mod) Cabinet()
    {
        var group = _db.GetAllEquipmentGroups().Single(g => g.Name == "ТГР");
        var subtype = _db.GetSubtypesForGroup(group.Id!.Value).Single(s => s.Name == "—");
        var mod = _db.GetAllModifications().Single(m => m.ControllerName == "SMH5" && m.DisplayName == "SMH5");
        return (group, subtype, mod);
    }

    /// <summary>Кладёт на диск папку версии ровно так, как её оставила бы загрузка с машины коллеги.</summary>
    private string SeedOnDisk(string versionRaw, bool isOpc, string filename, params string[] tags)
    {
        var (group, subtype, mod) = Cabinet();
        var dir = _hierarchy.FwPath(Root, group.Name, subtype.Name, mod.ControllerName, versionRaw, isOpc);
        return SeedFolder(dir, versionRaw, filename, tags);
    }

    /// <summary>То же, но в ПРЕЖНЮЮ папку «ОПЦ» на уровне подтипа (docs/hierarchy-rework-plan.md,
    /// этап 5). Она остаётся полностью читаемой, пока в конторе есть машины со старым клиентом, и
    /// именно у неё контроллер по-прежнему выводится из hw-числа: в пути его нет.</summary>
    private string SeedLegacyOpc(string versionRaw, string filename, params string[] tags)
    {
        var (group, subtype, _) = Cabinet();
        var dir = Path.Combine(HierarchyService.LegacyOpcFolder(Root, group.Name, subtype.Name), versionRaw);
        return SeedFolder(dir, versionRaw, filename, tags);
    }

    private string SeedFolder(string dir, string versionRaw, string filename, string[] tags)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, filename), "dummy");
        ChangelogFile.Write(dir, FwVersionNumber.Parse(versionRaw)!, new[] { "УПП" }, "правки коллеги", tags);
        return dir;
    }

    private SyncFromDiskResult Scan() =>
        _hierarchy.ImportFwCandidates(HierarchyService.ScanFwDisk(_hierarchy.PlanFwSync(Root)));

    private FwVersionRecord Stored(string versionRaw) =>
        _db.GetFwVersions(includeArchived: true, includeRolledBack: true).Single(v => v.VersionRaw == versionRaw);

    // ── Папка ОПЦ ─────────────────────────────────────────────────────────

    [Fact]
    public void OpcImport_InheritsOrdinarySw_EvenWhenScannedFirst_AndDoesNotReimport()
    {
        var (group, subtype, mod) = Cabinet();
        SeedOnDisk("3.0.0005.0004", false, "base.psl");
        SeedOnDisk("3.0.0006.0099", false, "other.psl");
        foreach (var request in new[] { "06219", "32277" })
        {
            var dir = _hierarchy.FwPath(Root, group.Name, subtype.Name, mod.ControllerName,
                "3.0.0005.0050", isOpc: true, requestNum: request);
            SeedFolder(dir, "3.0.0005.0050", "custom.psl", Array.Empty<string>());
        }
        SeedLegacyOpc("3.0.0005.0049.20260818_1020", "old.psl");
        var scan = HierarchyService.ScanFwDisk(_hierarchy.PlanFwSync(Root));
        scan.Candidates.Reverse();
        Assert.Equal(5, _hierarchy.ImportFwCandidates(scan).Added);
        var opc = _db.GetFwVersions().Where(v => v.IsOpc).ToList();
        Assert.Equal(3, opc.Count);
        Assert.All(opc, v => Assert.Equal(4, v.SwVersion));
        Assert.Equal(2, opc.Count(v => v.VersionRaw == "3.0.0005.0004"));
        Assert.Contains(opc, v => v.VersionRaw == "3.0.0005.0004.20260818_1020");
        Assert.Equal(5, _db.GetNextSwVersion(subtype.Id!.Value, mod.ControllerId, 5));
        Assert.Equal(0, Scan().Added);
    }

    [Fact]
    public void OpcRenumber_ReservesDatesBeforeShiftingAndReportsMissingFiles()
    {
        var (_, subtype, mod) = Cabinet();
        int Add(int sw, string upload, string dt = "")
        {
            var id = _db.AddFwVersion(new FwVersionRecord
            {
                SubtypeId = subtype.Id!.Value, ControllerId = mod.ControllerId,
                EqPrefix = 3, SubPrefix = 0, HwVersion = 5, SwVersion = sw,
                VersionRaw = $"3.0.0005.{sw:D4}", DtStr = dt, IsOpc = true,
                DiskPath = Root, Filename = $"{sw}.psl"
            });
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbFile.Path}");
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE fw_versions SET upload_date=@upload WHERE id=@id";
            cmd.Parameters.AddWithValue("@upload", upload);
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
            return id;
        }

        var dated = Add(1, "2024-01-01 10:11:12", "20260101_2359");
        var upload = Add(2, "2026-01-01 23:59:40");
        var disk = Add(3, "");
        var missing = Add(4, "");
        var folder = VersionLayout.FirmwareFolder(Root);
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "3.psl");
        File.WriteAllText(file, "test");
        File.SetLastWriteTime(file, new DateTime(2026, 1, 2, 0, 0, 23));

        var preview = Assert.Single(_db.RenumberOpc());
        var line = Assert.Single(_db.RenumberOpc(apply: true));
        Assert.Equal(preview.Mismatches, line.Mismatches);
        var collision = Assert.Single(line.Collisions);
        Assert.Equal(dated, collision.OccupiedBy);
        Assert.Equal(upload, collision.Id);
        Assert.Equal("20260101_2359", _db.GetFwVersionById(dated)!.DtStr);
        Assert.Equal("20260102_0000", _db.GetFwVersionById(disk)!.DtStr);
        Assert.Equal("3.0.0005.0001.20260102_0001", _db.GetFwVersionById(upload)!.VersionRaw);
        Assert.Equal("2026-01-01 23:59:40", _db.GetFwVersionById(upload)!.UploadDate);
        Assert.Equal("3.0.0005.0004", _db.GetFwVersionById(missing)!.VersionRaw);
        Assert.Contains("файла", line.Mismatches.Single(r => r.Id == missing).SkipReason);
        Assert.Equal(4, _db.GetFwVersions().Where(v => v.IsOpc).Select(v => v.VersionRaw).Distinct().Count());
        Assert.Empty(line.RemainingDuplicates);
        Assert.Equal(missing, Assert.Single(Assert.Single(_db.RenumberOpc()).Mismatches).Id);

        var otherMissing = Add(4, "");
        var unresolved = Assert.Single(_db.RenumberOpc());
        Assert.All(unresolved.Mismatches, r => Assert.NotNull(r.SkipReason));
        var duplicate = Assert.Single(unresolved.RemainingDuplicates);
        Assert.Contains($"#{missing}", duplicate);
        Assert.Contains($"#{otherMissing}", duplicate);
    }

    [Fact]
    public void OpcRenumber_PreviewsThenRepairsOnlyMismatches_KeepingDateAndPaths()
    {
        var (_, subtype, mod) = Cabinet();
        int Add(int hw, int sw, string raw, bool opc = true) => _db.AddFwVersion(new FwVersionRecord
        {
            SubtypeId = subtype.Id!.Value, ControllerId = mod.ControllerId,
            EqPrefix = 3, SubPrefix = 0, HwVersion = hw, SwVersion = sw,
            VersionRaw = raw, DtStr = FwVersionNumber.Parse(raw)?.DtStr ?? "",
            IsOpc = opc, DiskPath = Path.Combine(Root, raw), Filename = "original.psl"
        });
        var ordinary = Add(5, 4, "3.0.0005.0004", false);
        var dated = Add(5, 50, "3.0.0005.0050.20260818_1020");
        var noBase = Add(6, 9, "3.0.0006.0009");
        Add(5, 4, "3.0.0005.0004");
        var bad = Add(5, 7, "3.0.0005.0007.20261301_0000");

        using var snapshot = Database.OpenMemorySnapshot(_dbFile.Path);
        var preview = snapshot.RenumberOpc();
        Assert.Equal(2, preview.Count);
        Assert.Equal(4, preview.Sum(l => l.Mismatches.Count));
        Assert.Equal(50, snapshot.GetFwVersionById(dated)!.SwVersion);
        Assert.Equal(50, _db.GetFwVersionById(dated)!.SwVersion);

        var report = _db.RenumberOpc(apply: true);
        Assert.Equal(3, report.SelectMany(l => l.Mismatches).Count(r => r.NewRaw != null));
        var repaired = _db.GetFwVersionById(dated)!;
        Assert.Equal(4, repaired.SwVersion);
        Assert.Equal("3.0.0005.0004.20260818_1020", repaired.VersionRaw);
        Assert.Equal("20260818_1020", repaired.DtStr);
        Assert.Equal(Path.Combine(Root, "3.0.0005.0050.20260818_1020"), repaired.DiskPath);
        Assert.Equal("original.psl", repaired.Filename);
        Assert.Matches(@"^3\.0\.0006\.0001\.\d{8}_\d{4}$", _db.GetFwVersionById(noBase)!.VersionRaw);
        Assert.Equal(4, _db.GetFwVersionById(ordinary)!.SwVersion);
        var skipped = Assert.Single(_db.RenumberOpc().SelectMany(l => l.Mismatches));
        Assert.Equal(bad, skipped.Id);
        Assert.NotNull(skipped.SkipReason);
    }

    /// <summary>Папка «ОПЦ» лежит рядом с папками контроллеров и общая на все — досмотр её вообще не
    /// открывал, и нестандартная версия коллеги не появлялась здесь никогда.</summary>
    [Fact]
    public void OpcFolder_IsScanned_AndControllerComesFromTheHwNumber()
    {
        var (_, _, mod) = Cabinet();
        SeedOnDisk("3.0.005.0777", isOpc: true, "3.0.005.0777_20260101_1200.PSL");

        var result = Scan();

        Assert.Equal(1, result.Added);
        var stored = Stored("3.0.0005.0001");
        Assert.Equal(mod.ControllerId, stored.ControllerId);
        Assert.True(stored.IsOpc);
    }

    [Fact]
    public void OpcVersion_KeepsRequestNumberAndCabinetSerialFromTheFilename()
    {
        SeedOnDisk("3.0.005.0778", isOpc: true, "3.0.005.0778_(01312)_SN00042_20260101_1200.PSL");

        Scan();

        var stored = Stored("3.0.0005.0001");
        Assert.Equal("01312", stored.RequestNum);
        Assert.Equal("00042", stored.CabinetSn);
    }

    /// <summary>Контроллер у ПРЕЖНЕЙ общей папки выводится из hw-номера версии, потому что в пути его
    /// нет. Незнакомый hw — версия пропускается: завести её не тому контроллеру хуже, чем не завести
    /// вовсе.</summary>
    [Fact]
    public void LegacyOpcVersion_WithUnknownHwNumber_IsSkippedRatherThanGuessed()
    {
        SeedLegacyOpc("3.0.999.0001", "3.0.999.0001.PSL");

        var result = Scan();

        Assert.Equal(0, result.Added);
        Assert.Empty(_db.GetFwVersions(includeArchived: true, includeRolledBack: true));
    }

    /// <summary>А в новой раскладке (ОПЦ внутри контроллера, этап 5) тот же незнакомый hw ничему не
    /// мешает: контроллер читается из пути. Это и есть починка жалобы «ОПЦ-версия коллеги у меня не
    /// появилась» — раньше такая папка молча пропускалась.</summary>
    [Fact]
    public void OpcInsideController_WithUnknownHwNumber_IsImportedAnyway()
    {
        var (_, _, mod) = Cabinet();
        SeedOnDisk("3.0.999.0001", isOpc: true, "3.0.999.0001.PSL");

        var result = Scan();

        Assert.Equal(1, result.Added);
        var stored = Stored("3.0.0999.0001");
        Assert.Equal(mod.ControllerId, stored.ControllerId);
        Assert.True(stored.IsOpc);
    }

    /// <summary>Имя папки ОПЦ в новой раскладке — номер заявки и заводской SN, а не строка версии.
    /// Номер версии восстанавливается из CHANGELOG.md, заявка с SN — из имени папки: у версии
    /// коллеги имя файла может быть каким угодно, а имя папки строит сама программа.</summary>
    [Fact]
    public void OpcFolderNamedByRequestAndSerial_RestoresVersionFromChangelog()
    {
        var (group, subtype, mod) = Cabinet();
        var dir = _hierarchy.FwPath(Root, group.Name, subtype.Name, mod.ControllerName,
            "3.0.005.0781", isOpc: true, requestNum: "01312", cabinetSn: "00042");
        Assert.EndsWith(Path.Combine("ОПЦ", "01312_SN00042"), dir);
        SeedFolder(dir, "3.0.005.0781", "как_назвал_коллега.psl", Array.Empty<string>());

        var result = Scan();

        Assert.Equal(1, result.Added);
        var stored = Stored("3.0.0005.0001");
        Assert.Equal("01312", stored.RequestNum);
        Assert.Equal("00042", stored.CabinetSn);
        Assert.Equal(mod.ControllerId, stored.ControllerId);
    }

    /// <summary>Обычная версия под папкой контроллера нестандартной не становится — иначе признак ОПЦ
    /// проставился бы всему, что приехало с диска.</summary>
    [Fact]
    public void OrdinaryVersion_IsNotMarkedAsOpc()
    {
        SeedOnDisk("3.0.005.0779", isOpc: false, "3.0.005.0779_20260101_1200.PSL");

        Scan();

        var stored = Stored("3.0.005.0779");
        Assert.False(stored.IsOpc);
        Assert.Equal("", stored.RequestNum);
        Assert.Equal("", stored.CabinetSn);
    }

    // ── Теги из CHANGELOG.md ──────────────────────────────────────────────

    [Fact]
    public void TagsWrittenByTheOtherMachine_ArriveWithTheVersion()
    {
        SeedOnDisk("3.0.005.0780", isOpc: false, "3.0.005.0780.PSL", "ТГР", "SMH5");

        Scan();

        var tags = TagString.Parse(Stored("3.0.005.0780").Tags);
        Assert.Contains("ТГР", tags);
        Assert.Contains("SMH5", tags);
    }

    /// <summary>Многословный тег (полное название шкафа) обязан пережить дорогу через диск целиком —
    /// ради него в CHANGELOG.md разделитель «; », а не пробел.</summary>
    [Fact]
    public void MultiWordTag_SurvivesTheTripThroughTheDisk_AndIsSearchable()
    {
        const string cabinet = "шкаф управления пожарными насосами Антарус ПЖ-ПП-2";
        SeedOnDisk("3.0.005.0781", isOpc: false, "3.0.005.0781.PSL", cabinet, "ТГР");

        Scan();

        Assert.Contains(cabinet, TagString.Parse(Stored("3.0.005.0781").Tags));
        var hit = Assert.Single(SearchService.Search(_db, cabinet, exactWord: true));
        Assert.Equal("3.0.005.0781", hit.VersionRaw);
    }

    /// <summary>Тег доезжает и в справочник тегов — иначе он не появился бы ни в фильтре, ни в
    /// подсказках при вводе, и найти версию можно было бы только напечатав тег вслепую.</summary>
    [Fact]
    public void TagsFromDisk_JoinTheTagDictionary()
    {
        SeedOnDisk("3.0.005.0782", isOpc: false, "3.0.005.0782.PSL", "пожарный резерв");

        Scan();

        Assert.Contains("пожарный резерв", _db.GetAllTags());
        Assert.Contains("пожарный резерв", _db.GetTagsInUse());
    }

    [Fact]
    public void DescriptionFromChangelog_ReplacesThePlaceholder()
    {
        SeedOnDisk("3.0.005.0783", isOpc: false, "3.0.005.0783.PSL");

        Scan();

        Assert.Equal("правки коллеги", Stored("3.0.005.0783").Description);
    }
}
