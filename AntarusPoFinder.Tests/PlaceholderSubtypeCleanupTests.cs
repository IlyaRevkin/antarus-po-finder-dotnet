using System.Text.Json;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Tests.TestHelpers;
using Microsoft.Data.Sqlite;

namespace AntarusPoFinder.Tests;

public class PlaceholderSubtypeCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reopening_VzuPlaceholderWithAllUserRecords_PreservesRecordsAndIdentity(bool archived)
    {
        using var file = new TempDb();
        int groupId;
        int subtypeId;
        string syncId;
        using (var db = new Database(file.Path))
        {
            groupId = db.GetAllEquipmentGroups().Single(g => g.Name == "ВЗУ").Id!.Value;
            var subtype = db.GetSubtypesForGroup(groupId).Single(s => s.Name == "—");
            subtypeId = subtype.Id!.Value;
            syncId = subtype.SyncId;
        }

        var tables = new[] { "fw_versions", "param_files", "passports" };
        foreach (var table in tables)
            SeedUserRecord(file.Path, table, subtypeId, archived);
        var before = tables.Select(table => ReadRows(file.Path, table, subtypeId)).ToArray();

        for (var restart = 0; restart < 2; restart++)
        {
            using var reopened = new Database(file.Path);
            var subtype = reopened.GetSubtypesForGroup(groupId).Single(s => s.Name == "—");
            Assert.Equal(subtypeId, subtype.Id);
            Assert.Equal(syncId, subtype.SyncId);
            Assert.Equal(before, tables.Select(table => ReadRows(file.Path, table, subtypeId)).ToArray());
        }
    }

    [Fact]
    public void Reopening_EmptyCataloguePlaceholders_PreservesIdentityEvenWithNamedSibling()
    {
        using var file = new TempDb();
        var expected = new List<EquipmentSubType>();
        using (var db = new Database(file.Path))
        {
            foreach (var entry in HierarchyDefaultsData.SubTypes.Where(s => s.Name == "—"))
            {
                var groupId = db.GetAllEquipmentGroups().Single(g => g.Name == entry.GroupName).Id!.Value;
                expected.Add(db.GetSubtypesForGroup(groupId).Single(s => s.Name == "—"));
                db.UpsertEquipmentSubtype(new EquipmentSubType
                {
                    GroupId = groupId, Name = "Пользовательский", FolderName = "Пользовательский", Prefix = 99
                });
            }
        }

        for (var restart = 0; restart < 2; restart++)
        {
            using var reopened = new Database(file.Path);
            foreach (var original in expected)
            {
                var subtype = reopened.GetSubtypesForGroup(original.GroupId).Single(s => s.Name == "—");
                Assert.Equal(original.Id, subtype.Id);
                Assert.Equal(original.SyncId, subtype.SyncId);
            }
        }
    }

    [Fact]
    public void Reopening_EmptyCustomPlaceholderWithNamedSibling_RemovesOnlyPlaceholder()
    {
        using var file = new TempDb();
        int groupId;
        int namedId;
        using (var db = new Database(file.Path))
        {
            (groupId, _) = AddCustomPlaceholder(db);
            namedId = db.GetSubtypesForGroup(groupId).Single(s => s.Name == "Именованный").Id!.Value;
        }

        using var reopened = new Database(file.Path);
        Assert.Equal(namedId, Assert.Single(reopened.GetSubtypesForGroup(groupId)).Id);
    }

    [Theory]
    [InlineData("fw_versions", false)]
    [InlineData("param_files", false)]
    [InlineData("passports", false)]
    [InlineData("fw_versions", true)]
    [InlineData("param_files", true)]
    [InlineData("passports", true)]
    [InlineData("fw_subtype_executions", false)]
    [InlineData("fw_version_reservations", false)]
    public void Reopening_CustomPlaceholderWithAnyUserRecord_PreservesRecordsAndIdentity(string table, bool archived)
    {
        using var file = new TempDb();
        int groupId;
        int subtypeId;
        string syncId;
        using (var db = new Database(file.Path))
        {
            (groupId, subtypeId) = AddCustomPlaceholder(db);
            syncId = db.GetSubtypesForGroup(groupId).Single(s => s.Id == subtypeId).SyncId;
        }
        SeedUserRecord(file.Path, table, subtypeId, archived);
        var before = ReadRows(file.Path, table, subtypeId);

        for (var restart = 0; restart < 2; restart++)
        {
            using var reopened = new Database(file.Path);
            var subtype = reopened.GetSubtypesForGroup(groupId).Single(s => s.Name == "—");
            Assert.Equal(subtypeId, subtype.Id);
            Assert.Equal(syncId, subtype.SyncId);
            Assert.Equal(before, ReadRows(file.Path, table, subtypeId));
        }
    }

    [Fact]
    public void Reopening_EmptyCustomPlaceholderWithoutSibling_PreservesIdentity()
    {
        using var file = new TempDb();
        int groupId;
        int subtypeId;
        using (var db = new Database(file.Path))
            (groupId, subtypeId) = AddCustomPlaceholder(db, withSibling: false);

        using var reopened = new Database(file.Path);
        Assert.Equal(subtypeId, Assert.Single(reopened.GetSubtypesForGroup(groupId)).Id);
    }

    private static (int GroupId, int SubtypeId) AddCustomPlaceholder(Database db, bool withSibling = true)
    {
        var groupId = db.UpsertEquipmentGroup(new EquipmentGroup { Name = "Пользовательская группа", Prefix = 77 });
        var subtypeId = db.UpsertEquipmentSubtype(new EquipmentSubType
        {
            GroupId = groupId, Name = "—", FolderName = "Пользовательская группа"
        });
        if (withSibling)
            db.UpsertEquipmentSubtype(new EquipmentSubType
            {
                GroupId = groupId, Name = "Именованный", FolderName = "Именованный", Prefix = 1
            });
        return (groupId, subtypeId);
    }

    // У паспортов нет публичного CRUD API: проверяем сохранность всех столбцов напрямую в SQLite.
    private static void SeedUserRecord(string path, string table, int subtypeId, bool archived)
    {
        using var conn = new SqliteConnection($"Data Source={path}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        if (table == "fw_subtype_executions")
            cmd.CommandText = "INSERT INTO fw_subtype_executions (subtype_id, name) VALUES (@s, 'Пользовательское исполнение')";
        else if (table == "fw_version_reservations")
            cmd.CommandText = """
                INSERT INTO fw_version_reservations (subtype_id, controller_id, version_raw, reserved_by)
                VALUES (@s, (SELECT MIN(id) FROM controller_models), '77.0.4.1', 'Пользователь')
                """;
        else
        {
            cmd.CommandText = $"""
                INSERT INTO {table} (subtype_id, filename, disk_path, description, upload_date, archived, sync_id)
                VALUES (@s, 'пользовательский файл', 'C:\данные', 'Сохранить описание', '2026-12-10', @a, @sync)
                """;
            cmd.Parameters.AddWithValue("@a", archived ? 1 : 0);
            cmd.Parameters.AddWithValue("@sync", Guid.NewGuid().ToString());
        }
        cmd.Parameters.AddWithValue("@s", subtypeId);
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    private static string ReadRows(string path, string table, int subtypeId)
    {
        using var conn = new SqliteConnection($"Data Source={path}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT * FROM {table} WHERE subtype_id=@s ORDER BY rowid";
        cmd.Parameters.AddWithValue("@s", subtypeId);
        using var reader = cmd.ExecuteReader();
        var rows = new List<object[]>();
        while (reader.Read())
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }
        return JsonSerializer.Serialize(rows);
    }
}
