using System.IO;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>Переезд дерева прошивок: папку на диске переименовали, а в базе остались пути со
/// старым корнем. Приложение чинит это только на приёме чужого снимка конфига, поэтому на
/// собственный переезд нужна отдельная правка — см. tools/RootRemap.</summary>
public class RootRemapTests
{
    private static int AddVersion(Database db, string diskPath, string instructions = "")
    {
        var group = db.GetAllEquipmentGroups().First(g => g.Name == "ПЖ");
        var subtype = db.GetSubtypesForGroup(group.Id!.Value).First();
        var controller = db.GetAllModifications().First();
        return db.AddFwVersion(new FwVersionRecord
        {
            SubtypeId = subtype.Id!.Value,
            ControllerId = controller.ControllerId,
            EqPrefix = group.Prefix,
            SubPrefix = subtype.Prefix,
            HwVersion = controller.HwVersion,
            SwVersion = 1,
            DtStr = "20260101_0000",
            VersionRaw = "1.0.0001.0001",
            Filename = "fw.psl",
            DiskPath = diskPath,
            InstructionsPath = instructions,
            Status = "active",
        });
    }

    [Fact]
    public void Считает_Пути_Под_Старым_Корнем_По_Всем_Колонкам()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        AddVersion(db, @"Z:\Диск\Antarus Finder\new\ПО\ПЖ\2.0\SMH5\1.0.0001.0001",
            @"Z:\Диск\Antarus Finder\new\ПО\ПЖ\2.0\SMH5\Инструкция\и.pdf");
        AddVersion(db, @"Z:\Диск\Antarus Finder\ПО\ПЖ\2.0\SMH5\9.9.9999.9999");

        // Две колонки у первой записи, у второй — ни одной: её путь мимо старого корня.
        Assert.Equal(2, db.CountFwPathsUnder(@"Z:\Диск\Antarus Finder\new"));
    }

    [Fact]
    public void Переезд_Переписывает_Пути_И_Не_Трогает_Чужие()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var moved = AddVersion(db, @"Z:\Диск\Antarus Finder\new\ПО\ПЖ\2.0\SMH5\1.0.0001.0001",
            @"Z:\Диск\Antarus Finder\new\ПО\ПЖ\2.0\SMH5\Инструкция\и.pdf");
        var untouched = AddVersion(db, @"Z:\Другое\ПО\ПЖ\2.0\SMH5\9.9.9999.9999");

        db.RemapPathPrefix(@"Z:\Диск\Antarus Finder\new", @"Z:\Диск\Antarus Finder");

        Assert.Equal(0, db.CountFwPathsUnder(@"Z:\Диск\Antarus Finder\new"));
        Assert.Equal(@"Z:\Диск\Antarus Finder\ПО\ПЖ\2.0\SMH5\1.0.0001.0001",
            db.GetFwVersionById(moved)!.DiskPath);
        Assert.Equal(@"Z:\Диск\Antarus Finder\ПО\ПЖ\2.0\SMH5\Инструкция\и.pdf",
            db.GetFwVersionById(moved)!.InstructionsPath);
        Assert.Equal(@"Z:\Другое\ПО\ПЖ\2.0\SMH5\9.9.9999.9999",
            db.GetFwVersionById(untouched)!.DiskPath);
    }

    [Fact]
    public void Пустой_Корень_Ничего_Не_Считает()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        AddVersion(db, @"Z:\Диск\Antarus Finder\ПО\ПЖ\2.0\SMH5\1.0.0001.0001");

        Assert.Equal(0, db.CountFwPathsUnder(""));
    }
}
