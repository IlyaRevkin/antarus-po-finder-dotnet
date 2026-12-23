using System.Linq;
using System.Threading;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>Переименование файла прошивки доезжает до коллег.
///
/// Файл лежит в папке версии на ОБЩЕМ диске, то есть имя у всех одно. Но переименовывает его
/// операция над диском («Перестроить структуру диска», чистильщик), а обмен конфигом обновлял
/// существующую запись узким списком полей, куда filename не входил: на диске файл уже назывался
/// по-новому, а у коллег в базе, в карточке и в поиске оставалось прежнее, уже не существующее имя.</summary>
public class FilenameSyncTests
{
    private const string Version = "2.1.001.0001.20260101_0000";

    private static int Seed(Database db, string filename)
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
            HwVersion = 1,
            SwVersion = 1,
            DtStr = "20260101_0000",
            VersionRaw = Version,
            Filename = filename,
            DiskPath = @"\\disk\ПО\НГР\КНС\SMH4\" + Version,
            Description = "тест",
        });
    }

    private static FwVersionRecord Row(Database db) =>
        db.GetAllFwVersionsWithNames().Single(v => v.VersionRaw == Version);

    [Fact]
    public void RenamingOnDiskStampsTheRecord()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var id = Seed(db, "пж_smh5_4.36.psl");

        db.RenameFirmwareFileRecords(db.GetFwVersionById(id)!.DiskPath, "пж_smh5_4.36.psl", $"{Version}.psl");

        var row = Row(db);
        Assert.Equal($"{Version}.psl", row.Filename);
        Assert.NotEqual("", row.FilenameChangedAt);
    }

    [Fact]
    public void TheNewNameReachesAColleagueWhoAlreadyHasTheVersion()
    {
        using var mine = new TempDb();
        using var theirs = new TempDb();
        using var sender = new Database(mine.Path);
        using var receiver = new Database(theirs.Path);
        var sent = Seed(sender, "пж_smh5_4.36.psl");
        Seed(receiver, "пж_smh5_4.36.psl");

        Thread.Sleep(5);
        sender.RenameFirmwareFileRecords(sender.GetFwVersionById(sent)!.DiskPath,
            "пж_smh5_4.36.psl", $"{Version}.psl");

        receiver.ImportHierarchyData(sender.ExportHierarchyData());

        Assert.Equal($"{Version}.psl", Row(receiver).Filename);
    }

    /// <summary>Обратная сторона того же правила: машина, которая о переименовании не знает, не
    /// возвращает старое имя обратно.</summary>
    [Fact]
    public void AnOlderSnapshotDoesNotUndoTheRename()
    {
        using var mine = new TempDb();
        using var theirs = new TempDb();
        using var stale = new Database(mine.Path);
        using var renamed = new Database(theirs.Path);
        Seed(stale, "пж_smh5_4.36.psl");
        var id = Seed(renamed, "пж_smh5_4.36.psl");

        Thread.Sleep(5);
        renamed.RenameFirmwareFileRecords(renamed.GetFwVersionById(id)!.DiskPath,
            "пж_smh5_4.36.psl", $"{Version}.psl");

        renamed.ImportHierarchyData(stale.ExportHierarchyData());

        Assert.Equal($"{Version}.psl", Row(renamed).Filename);
    }

    /// <summary>Снимок со старой версии программы отметки не содержит вовсе — имя у получателя
    /// не трогается, поведение ровно прежнее.</summary>
    [Fact]
    public void ASnapshotWithoutStampsLeavesTheNameAlone()
    {
        using var mine = new TempDb();
        using var theirs = new TempDb();
        using var sender = new Database(mine.Path);
        using var receiver = new Database(theirs.Path);
        Seed(sender, "чужое_имя.psl");
        Seed(receiver, "моё_имя.psl");

        var snapshot = sender.ExportHierarchyData();
        foreach (var v in snapshot.FwVersions) v.FilenameChangedAt = "";

        receiver.ImportHierarchyData(snapshot);

        Assert.Equal("моё_имя.psl", Row(receiver).Filename);
    }
}
