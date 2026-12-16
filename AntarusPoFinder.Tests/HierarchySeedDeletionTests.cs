using System.Text.Json;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Tests.TestHelpers;
using Microsoft.Data.Sqlite;

namespace AntarusPoFinder.Tests;

public class HierarchySeedDeletionTests
{
    private const string Custom = "custom-seed-deletion-test";
    private static readonly string Group = HierarchyDefaultsData.EquipmentGroups[0].Name;
    private static readonly DefaultSubType Subtype = HierarchyDefaultsData.SubTypes[0];
    private static readonly string Controller = HierarchyDefaultsData.Controllers[0].Name;
    private static readonly DefaultModification Modification = HierarchyDefaultsData.Modifications[0];

    private static int GroupId(Database db) => db.GetAllEquipmentGroups().Single(g => g.Name == Group).Id!.Value;
    private static int ControllerId(Database db) => db.GetAllControllerModels().Single(c => c.Name == Controller).Id!.Value;

    private static string Name(string kind) => kind switch
    {
        "group" => Group, "subtype" => Subtype.Name, "controller" => Controller,
        "modification" => Modification.DisplayName, _ => throw new ArgumentException(kind),
    };

    private static int Count(Database db, string kind, bool custom = false)
    {
        var name = custom ? Custom : Name(kind);
        return kind switch
        {
            "group" => db.GetAllEquipmentGroups().Count(x => x.Name == name),
            "subtype" => db.GetSubtypesForGroup(GroupId(db)).Count(x => x.Name == name),
            "controller" => db.GetAllControllerModels().Count(x => x.Name == name),
            "modification" => db.GetModificationsForController(ControllerId(db)).Count(x => x.DisplayName == name),
            _ => throw new ArgumentException(kind),
        };
    }

    private static void Add(Database db, string kind, bool custom = false)
    {
        var name = custom ? Custom : Name(kind);
        switch (kind)
        {
            case "group": db.UpsertEquipmentGroup(new EquipmentGroup { Name = name, Prefix = custom ? 99 : 1 }); break;
            case "subtype": db.UpsertEquipmentSubtype(new EquipmentSubType { GroupId = GroupId(db), Name = name, FolderName = name }); break;
            case "controller": db.UpsertControllerModel(new ControllerModel { Name = name }); break;
            case "modification": db.AddControllerModification(ControllerId(db), name, custom ? 9999 : Modification.HwVersion); break;
            default: throw new ArgumentException(kind);
        }
    }

    private static void Delete(Database db, string kind, bool custom = false)
    {
        var name = custom ? Custom : Name(kind);
        switch (kind)
        {
            case "group": db.DeleteEquipmentGroup(db.GetAllEquipmentGroups().Single(x => x.Name == name).Id!.Value); break;
            case "subtype": db.DeleteEquipmentSubtype(db.GetSubtypesForGroup(GroupId(db)).Single(x => x.Name == name).Id!.Value); break;
            case "controller": db.DeleteControllerModel(db.GetAllControllerModels().Single(x => x.Name == name).Id!.Value); break;
            case "modification": db.DeleteControllerModification(db.GetModificationsForController(ControllerId(db)).Single(x => x.DisplayName == name).Id!.Value); break;
            default: throw new ArgumentException(kind);
        }
    }

    private static HierarchyExportData RoundTrip(Database db) =>
        JsonSerializer.Deserialize<HierarchyExportData>(JsonSerializer.Serialize(db.ExportHierarchyData()))!;

    [Theory]
    [InlineData("group")]
    [InlineData("subtype")]
    [InlineData("controller")]
    [InlineData("modification")]
    public void Deleted_seed_stays_deleted_after_reopen(string kind)
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path))
        {
            Delete(db, kind);
            Assert.Equal(0, Count(db, kind));
            Assert.Contains(db.ExportHierarchyData().HierarchySeedState!, s => s.Kind == kind && s.Name == Name(kind) && s.IsDeleted);
        }
        for (var i = 0; i < 2; i++)
        {
            using var db = new Database(file.Path);
            Assert.Equal(0, Count(db, kind));
        }
    }

    [Theory]
    [InlineData("group")]
    [InlineData("subtype")]
    [InlineData("controller")]
    [InlineData("modification")]
    public void Deleted_custom_value_keeps_previous_behavior(string kind)
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path))
        {
            Add(db, kind, custom: true);
            Delete(db, kind, custom: true);
            Assert.DoesNotContain(db.ExportHierarchyData().HierarchySeedState!, s => s.Name == Custom);
        }
        using var reopened = new Database(file.Path);
        Assert.Equal(0, Count(reopened, kind, custom: true));
        Assert.Equal(1, Count(reopened, kind));
    }

    [Theory]
    [InlineData("group")]
    [InlineData("subtype")]
    [InlineData("controller")]
    [InlineData("modification")]
    public void Manual_add_clears_tombstone_and_does_not_duplicate_on_reopen(string kind)
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path))
        {
            Delete(db, kind);
            Add(db, kind);
            var state = Assert.Single(db.ExportHierarchyData().HierarchySeedState!, s => s.Kind == kind && s.Name == Name(kind));
            Assert.False(state.IsDeleted);
            Assert.Empty(state.DeletedAt);
            Assert.NotEmpty(state.RevivedAt);
        }
        using var reopened = new Database(file.Path);
        Assert.Equal(1, Count(reopened, kind));
    }

    [Theory]
    [InlineData("group")]
    [InlineData("subtype")]
    [InlineData("controller")]
    [InlineData("modification")]
    public void Config_carries_deletion_and_revival_and_rejects_stale_snapshots(string kind)
    {
        using var fileA = new TempDb();
        using var fileB = new TempDb();
        using var a = new Database(fileA.Path);
        var b = new Database(fileB.Path);
        HierarchyExportData deleted;
        try
        {
            // Независимые базы ещё не согласовали sync_id: preview должен узнавать строки и по имени.
            var stale = RoundTrip(b);
            stale.HierarchySeedState = null; // старый формат конфига без новой секции
            Delete(a, kind);
            deleted = RoundTrip(a);
            var before = JsonSerializer.Serialize(b.ExportHierarchyData());
            var preview = b.PreviewImportHierarchyData(deleted);
            Assert.Equal(before, JsonSerializer.Serialize(b.ExportHierarchyData()));
            var applied = b.ImportHierarchyData(deleted);
            Assert.True(applied.SeedHierarchyStatesChanged > 0);
            Assert.Equal(preview.TotalChanges, applied.TotalChanges);
            Assert.Equal(0, Count(b, kind));
            b.Dispose();
            b = new Database(fileB.Path);
            Assert.Equal(0, Count(b, kind));

            // Снимок живой машины, не знающей об удалении, не отменяет надгробие.
            a.ImportHierarchyData(stale);
            Assert.Equal(0, Count(a, kind));
            Assert.Equal(0, Count(b, kind));

            Add(a, kind);
            b.ImportHierarchyData(RoundTrip(a));
            Assert.Equal(1, Count(b, kind));
            // Старое событие удаления проигрывает явному ручному восстановлению.
            b.ImportHierarchyData(deleted);
            Assert.Equal(1, Count(b, kind));
            var state = Assert.Single(b.ExportHierarchyData().HierarchySeedState!, s => s.Kind == kind && s.Name == Name(kind));
            Assert.False(state.IsDeleted);
            Assert.Empty(state.DeletedAt);
        }
        finally { b.Dispose(); }
        using var reopened = new Database(fileB.Path);
        Assert.False(Assert.Single(reopened.ExportHierarchyData().HierarchySeedState!, s => s.Kind == kind && s.Name == Name(kind)).IsDeleted);
    }

    [Fact]
    public void Fresh_database_contains_entire_seed_catalogue()
    {
        using var file = new TempDb();
        for (var i = 0; i < 2; i++)
        {
            using var db = new Database(file.Path);
            Assert.Equal(HierarchyDefaultsData.EquipmentGroups.Length, db.GetAllEquipmentGroups().Count);
            Assert.Equal(HierarchyDefaultsData.SubTypes.Length, db.GetAllEquipmentSubtypes().Count);
            Assert.Equal(HierarchyDefaultsData.Controllers.Length, db.GetAllControllerModels().Count);
            Assert.Equal(HierarchyDefaultsData.Modifications.Length, db.GetAllModifications().Count);
            foreach (var s in HierarchyDefaultsData.SubTypes)
                Assert.Single(db.GetSubtypesForGroup(db.GetAllEquipmentGroups().Single(g => g.Name == s.GroupName).Id!.Value), x => x.Name == s.Name);
            foreach (var m in HierarchyDefaultsData.Modifications)
                Assert.Single(db.GetAllModifications(), x => x.ControllerName == m.ControllerName && x.DisplayName == m.DisplayName && x.HwVersion == m.HwVersion);
            Assert.Empty(db.ExportHierarchyData().HierarchySeedState!);
        }
    }

    [Theory]
    [InlineData("group")]
    [InlineData("subtype")]
    [InlineData("controller")]
    [InlineData("modification")]
    public void Config_keeps_referenced_data_without_resurrecting_deleted_seed_on_sender(string kind)
    {
        using var fileA = new TempDb();
        using var fileB = new TempDb();
        using var a = new Database(fileA.Path);
        using var b = new Database(fileB.Path);
        b.AddFwVersion(new FwVersionRecord
        {
            SubtypeId = b.GetSubtypesForGroup(GroupId(b)).Single(x => x.Name == Subtype.Name).Id!.Value,
            ControllerId = ControllerId(b), HwVersion = Modification.HwVersion, SwVersion = 1,
            DtStr = "20260101_0000", VersionRaw = "1.0.4.1.20260101_0000", Filename = "local.psl",
            DiskPath = "", Status = "active",
        });
        Delete(a, kind);
        b.ImportHierarchyData(RoundTrip(a));
        Assert.Equal(1, Count(b, kind));
        Assert.Single(b.GetAllFwVersionsWithNames(includeArchived: true));
        a.ImportHierarchyData(RoundTrip(b));
        Assert.Equal(0, Count(a, kind));
    }

    [Fact]
    public void Subtype_deletion_is_scoped_to_parent_group()
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path)) Delete(db, "subtype");
        using var reopened = new Database(file.Path);
        Assert.Equal(0, Count(reopened, "subtype"));
        var otherGroup = reopened.GetAllEquipmentGroups().Single(g => g.Name == "НГР");
        Assert.Single(reopened.GetSubtypesForGroup(otherGroup.Id!.Value), s => s.Name == Subtype.Name);
    }

    [Fact]
    public void Ensure_defaults_preserves_existing_customized_values()
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path))
        {
            db.UpsertEquipmentGroup(new EquipmentGroup { Name = Group, Prefix = 99, SortOrder = 98 });
            db.UpsertEquipmentSubtype(new EquipmentSubType { GroupId = GroupId(db), Name = Subtype.Name, Prefix = 97, FolderName = "edited", SortOrder = 96 });
            db.UpsertControllerModel(new ControllerModel { Name = Controller, Prefix = 95, SortOrder = 94 });
            var mod = db.GetModificationsForController(ControllerId(db)).Single(m => m.DisplayName == Modification.DisplayName);
            db.UpdateControllerModification(mod.Id!.Value, ControllerId(db), mod.DisplayName, 93, "edited");
        }
        using var reopened = new Database(file.Path);
        var group = reopened.GetAllEquipmentGroups().Single(g => g.Name == Group);
        Assert.Equal((99, 98), (group.Prefix, group.SortOrder));
        var subtype = reopened.GetSubtypesForGroup(GroupId(reopened)).Single(s => s.Name == Subtype.Name);
        Assert.Equal((97, "edited", 96), (subtype.Prefix, subtype.FolderName, subtype.SortOrder));
        var controller = reopened.GetAllControllerModels().Single(c => c.Name == Controller);
        Assert.Equal((95, 94), (controller.Prefix, controller.SortOrder));
        var modification = reopened.GetModificationsForController(ControllerId(reopened)).Single(m => m.DisplayName == Modification.DisplayName);
        Assert.Equal((93, "edited"), (modification.HwVersion, modification.Description));
    }

    [Fact]
    public void Empty_groups_table_does_not_trigger_resurrection_via_initial_seed()
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path))
            foreach (var group in db.GetAllEquipmentGroups()) db.DeleteEquipmentGroup(group.Id!.Value);
        using var reopened = new Database(file.Path);
        Assert.Empty(reopened.GetAllEquipmentGroups());
        Assert.Empty(reopened.GetAllEquipmentSubtypes());
    }

    [Fact]
    public void Deleted_seed_placeholder_is_not_recreated_by_fallback()
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path))
        {
            var group = db.GetAllEquipmentGroups().Single(x => x.Name == "ТГР");
            db.DeleteEquipmentSubtype(db.GetSubtypesForGroup(group.Id!.Value).Single().Id!.Value);
        }
        using var reopened = new Database(file.Path);
        Assert.Empty(reopened.GetSubtypesForGroup(reopened.GetAllEquipmentGroups().Single(x => x.Name == "ТГР").Id!.Value));
    }

    [Fact]
    public void Existing_database_gets_additive_idempotent_schema_migration()
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path)) Add(db, "group", custom: true);
        using (var connection = new SqliteConnection($"Data Source={file.Path}"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DROP TABLE hierarchy_seed_state";
            cmd.ExecuteNonQuery();
        }
        using (var upgraded = new Database(file.Path))
        {
            Assert.Equal(1, Count(upgraded, "group", custom: true));
            Delete(upgraded, "controller");
        }
        using var reopened = new Database(file.Path);
        Assert.Equal(0, Count(reopened, "controller"));
        Assert.Equal(1, Count(reopened, "group", custom: true));
    }
}
