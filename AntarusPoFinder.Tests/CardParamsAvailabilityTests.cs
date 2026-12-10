using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class CardParamsAvailabilityTests : IDisposable
{
    private readonly TempDb _file = new();
    private readonly Database _db;
    private const int SubtypeId = 7;
    private const string Folder = @"Z:\Параметры\ПЖ\Danfoss";

    public CardParamsAvailabilityTests() => _db = new Database(_file.Path);

    public void Dispose()
    {
        _db.Dispose();
        _file.Dispose();
    }

    private void AddFile(bool archived = false, int subtypeId = SubtypeId) =>
        _db.AddParamFile(new ParamFile
        {
            SubtypeId = subtypeId, DiskPath = Folder, Filename = "Настройки.par", Archived = archived,
        });

    private int AddAttachedTable(string subtypeIds = "") => _db.AddParamTable(new ParamTable
    {
        Name = "При файле", DiskPath = Folder, Filename = "Настройки.par", SubtypeIds = subtypeIds,
    });

    private SubtypeParams.Found Check(bool expected, int? subtypeId = SubtypeId)
    {
        var card = SubtypeParams.Load(_db).For(subtypeId);
        var window = SubtypeParams.For(_db, subtypeId);
        Assert.Equal(expected, !card.Empty);
        Assert.Equal(window.Files.Select(f => f.Id), card.Files.Select(f => f.Id));
        Assert.Equal(window.Tables.Select(t => t.Id), card.Tables.Select(t => t.Id));
        return card;
    }

    [Fact]
    public void StandaloneTableWithoutParamFiles_ShowsButton()
    {
        var id = _db.AddParamTable(new ParamTable { Name = "Отдельная", SubtypeIds = "7" });
        Assert.Empty(_db.GetParamFiles());
        Assert.Equal(id, Assert.Single(Check(true).Tables).Id);
    }

    [Fact]
    public void LegacyFileWithoutTable_ShowsButton()
    {
        AddFile();
        var found = Check(true);
        Assert.Single(found.Files);
        Assert.Empty(found.Tables);
    }

    [Fact]
    public void AttachedTable_InheritsFileSubtype()
    {
        AddFile();
        var id = AddAttachedTable();
        Assert.Equal(id, Assert.Single(Check(true).Tables).Id);
    }

    [Fact]
    public void OtherSubtypeFilesAndTables_DoNotShowButton()
    {
        AddFile(subtypeId: 9);
        AddAttachedTable();
        _db.AddParamTable(new ParamTable { Name = "Чужая", SubtypeIds = "9" });
        Check(false);
    }

    [Fact]
    public void EmptySubtype_DoesNotShowButton() => Check(false);

    [Fact]
    public void MissingSubtype_DoesNotShowButton()
    {
        AddFile();
        _db.AddParamTable(new ParamTable { Name = "Отдельная", SubtypeIds = "7" });
        Check(false, null);
    }

    [Fact]
    public void DeletedStandaloneTable_DoesNotShowButton()
    {
        var id = _db.AddParamTable(new ParamTable { Name = "Удалённая", SubtypeIds = "7" });
        _db.TombstoneParamTable(id);
        Check(false);
    }

    [Fact]
    public void ArchivedFileAndItsTable_DoNotShowButton()
    {
        AddFile(archived: true);
        AddAttachedTable();
        Check(false);
    }

    [Fact]
    public void ArchivedFile_DoesNotHideStandaloneTable()
    {
        AddFile(archived: true);
        _db.AddParamTable(new ParamTable { Name = "Отдельная", SubtypeIds = "7" });
        Assert.Single(Check(true).Tables);
    }

    [Fact]
    public void AttachedTableWithoutLiveFile_IgnoresOwnSubtypeIds()
    {
        AddAttachedTable(subtypeIds: "7");
        Check(false);
    }

    [Fact]
    public void FileKeys_UseSameNormalizationAsTableWindow()
    {
        AddFile();
        var id = _db.AddParamTable(new ParamTable
        {
            Name = "При файле", DiskPath = Folder.ToUpperInvariant() + @"\", Filename = "НАСТРОЙКИ.PAR",
        });
        Assert.Equal(id, Assert.Single(_db.GetParamTablesForFile(Folder, "Настройки.par")).Id);
        Assert.Equal(id, Assert.Single(Check(true).Tables).Id);
    }

    [Fact]
    public void DuplicateFileLinks_DoNotDuplicateTable()
    {
        AddFile();
        AddFile();
        AddAttachedTable();
        Assert.Single(Check(true).Tables);
    }

    [Fact]
    public void DeletedAttachedTable_LeavesLegacyFileAvailable()
    {
        AddFile();
        _db.TombstoneParamTable(AddAttachedTable());
        Assert.Empty(Check(true).Tables);
    }

    [Fact]
    public void MultipleSubtypeBindings_KeepEachSubtypeAvailable()
    {
        _db.AddParamTable(new ParamTable { Name = "Общая", SubtypeIds = "7,9" });
        Assert.Single(Check(true, 7).Tables);
        Assert.Single(Check(true, 9).Tables);
        Check(false, 8);
    }

    [Fact]
    public void SnapshotSelection_DoesNotQueryDatabasePerCard()
    {
        using var file = new TempDb();
        SubtypeParams.Snapshot snapshot;
        using (var db = new Database(file.Path))
        {
            db.AddParamTable(new ParamTable { Name = "Отдельная", SubtypeIds = "7" });
            snapshot = SubtypeParams.Load(db);
        }
        // После закрытия БД можно строить всю выдачу, включая повторные карточки одного шкафа.
        Assert.Single(snapshot.For(7).Tables);
        Assert.Single(snapshot.For(7).Tables);
        Assert.True(snapshot.For(9).Empty);
    }

    [Fact]
    public void Reload_ReflectsAddedAndDeletedTables()
    {
        Check(false);
        var id = _db.AddParamTable(new ParamTable { Name = "Новая", SubtypeIds = "7" });
        Check(true);
        _db.TombstoneParamTable(id);
        Check(false);
    }
}
