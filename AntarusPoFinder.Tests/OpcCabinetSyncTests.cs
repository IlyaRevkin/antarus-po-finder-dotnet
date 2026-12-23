using System.Linq;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>Заводской номер шкафа у ОПЦ доезжает до коллег.
///
/// Жалоба коллеги на 3.0.4.0: «исходные названия файлов не перенеслись». Разбор: поле cabinet_sn не
/// участвовало в обмене конфигом ВООБЩЕ — ни в выгрузке, ни в приёме. Номер заявки ездил, серийник
/// нет, а имя файла ОПЦ и строка «Копировать» на карточке строятся из обоих
/// (FirmwareNaming.BuildFirmwareFilename/CopyableVersionName). У коллеги получалось имя без хвоста
/// «_SN…», то есть не совпадающее с тем, что лежит на диске, и поиск по серийнику не находил ничего.</summary>
public class OpcCabinetSyncTests
{
    private const string Version = "2.1.0004.0004.20261221_1359";

    private static int Seed(Database db, string cabinetSn)
    {
        var group = db.GetAllEquipmentGroups().First(g => g.Name == "НГР");
        var subtype = db.GetSubtypesForGroup(group.Id!.Value).First();
        var mod = db.GetAllModifications().First();
        return db.AddFwVersion(new FwVersionRecord
        {
            SubtypeId = subtype.Id!.Value,
            ControllerId = mod.ControllerId,
            EqPrefix = group.Prefix,
            SubPrefix = subtype.Prefix,
            HwVersion = 4,
            SwVersion = 4,
            DtStr = "20261221_1359",
            VersionRaw = Version,
            Filename = "fw.psl",
            Description = "тест",
            IsOpc = true,
            RequestNum = "70102",
            CabinetSn = cabinetSn,
        });
    }

    [Fact]
    public void TheCabinetSerialLeavesInTheSharedConfig()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        Seed(db, "Ш261235936");

        var fw = db.ExportHierarchyData().FwVersions.Single(v => v.VersionRaw == Version);
        Assert.Equal("70102", fw.RequestNum);
        Assert.Equal("Ш261235936", fw.CabinetSn);
    }

    [Fact]
    public void ANewcomerGetsTheWholeCabinetAddress()
    {
        using var mine = new TempDb();
        using var theirs = new TempDb();
        using var sender = new Database(mine.Path);
        using var receiver = new Database(theirs.Path);
        Seed(sender, "Ш261235936");

        receiver.ImportHierarchyData(sender.ExportHierarchyData());

        var row = receiver.GetAllFwVersionsWithNames().Single(v => v.VersionRaw == Version);
        Assert.Equal("Ш261235936", row.CabinetSn);
        // Ровно то, на что жаловался коллега: имя файла на диске достраивается из обеих меток.
        Assert.Equal($"{Version}_(70102)_SNШ261235936.psl",
            FirmwareNaming.BuildFirmwareFilename(FwVersionNumber.Parse(Version)!, ".psl", row.RequestNum, row.CabinetSn));
    }

    /// <summary>У коллеги запись уже есть и серийника в ней нет — тот самый случай, в котором поле
    /// раньше оставалось пустым навсегда.</summary>
    [Fact]
    public void AnExistingRowIsFilledIn()
    {
        using var mine = new TempDb();
        using var theirs = new TempDb();
        using var sender = new Database(mine.Path);
        using var receiver = new Database(theirs.Path);
        Seed(sender, "Ш261235936");
        Seed(receiver, "");

        receiver.ImportHierarchyData(sender.ExportHierarchyData());

        Assert.Equal("Ш261235936",
            receiver.GetAllFwVersionsWithNames().Single(v => v.VersionRaw == Version).CabinetSn);
    }

    /// <summary>Чужое молчание не стирает уже записанный серийник.</summary>
    [Fact]
    public void AnEmptyIncomingValueDoesNotWipeOurs()
    {
        using var mine = new TempDb();
        using var theirs = new TempDb();
        using var sender = new Database(mine.Path);
        using var receiver = new Database(theirs.Path);
        Seed(sender, "");
        Seed(receiver, "Ш261235936");

        receiver.ImportHierarchyData(sender.ExportHierarchyData());

        Assert.Equal("Ш261235936",
            receiver.GetAllFwVersionsWithNames().Single(v => v.VersionRaw == Version).CabinetSn);
    }
}
