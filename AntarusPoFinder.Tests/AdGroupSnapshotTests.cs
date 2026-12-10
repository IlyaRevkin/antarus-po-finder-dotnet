using System.Text.Json;
using AntarusPoFinder.App;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Tests.TestHelpers;
using Microsoft.Data.Sqlite;

namespace AntarusPoFinder.Tests;

public class AdGroupSnapshotTests
{
    private const string Earlier = "2026-12-01T10:00:00.0000000Z";
    private const string Later = "2026-12-02T10:00:00.0000000Z";
    private const string Latest = "2026-12-03T10:00:00.0000000Z";

    [Fact]
    public void Migration_OldRosterIsPreserved_AndReopeningIsIdempotent()
    {
        using var file = new TempDb();
        using (var connection = new SqliteConnection($"Data Source={file.Path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE app_users (
                    id INTEGER PRIMARY KEY AUTOINCREMENT, ad_login TEXT UNIQUE NOT NULL COLLATE NOCASE,
                    role TEXT NOT NULL DEFAULT 'naladchik', first_login_at TEXT NOT NULL DEFAULT '',
                    last_login_at TEXT NOT NULL DEFAULT '', role_updated_at TEXT NOT NULL DEFAULT '',
                    sync_id TEXT NOT NULL DEFAULT '');
                INSERT INTO app_users(ad_login,role,sync_id) VALUES('user','administrator','old-sync');
                """;
            command.ExecuteNonQuery();
        }

        using (var db = new Database(file.Path))
        {
            var user = db.FindAppUserByLogin("user")!;
            Assert.Equal("administrator", user.Role);
            Assert.Equal("old-sync", user.SyncId);
            Assert.Empty(user.AdGroups);
            Assert.Empty(user.AdGroupsCapturedAt);
            Assert.Empty(user.AdGroupsAttemptedAt);
            Assert.Empty(user.AdGroupsStatus);
            Assert.Empty(user.AdGroupsDomain);
            db.RecordAppUserGroups("user", new[] { "Инженеры" }, "ДОМЕН", Earlier);
        }
        using (var db = new Database(file.Path))
        {
            var user = db.FindAppUserByLogin("user")!;
            Assert.Equal(new[] { "Инженеры" }, user.AdGroups);
            Assert.Equal(Earlier, user.AdGroupsCapturedAt);
            Assert.Equal("administrator", user.Role);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(20000)]
    public void StorageAndFullJsonExchange_PreserveEmptyUnicodeAndVeryLongLists(int count)
    {
        using var machines = new TwoMachines();
        var db = machines.DbA;
        var before = db.TouchOrCreateAppUser("user");
        var groups = Enumerable.Range(0, count).Select(i => $"Группа {i:00000} — \"Отдел\" \\ доступ\nстрока").ToList();
        db.RecordAppUserGroups("user", groups, "ДОМЕН", Earlier);
        var local = db.FindAppUserByLogin("user")!;
        Assert.Equal(groups, local.AdGroups);
        Assert.Equal(before.RoleUpdatedAt, local.RoleUpdatedAt);
        Assert.Equal(before.RoleSource, local.RoleSource);

        // Проходим именно JSON, чтобы проверить не только копирование объектов в памяти.
        var json = JsonSerializer.Serialize(db.ExportHierarchyData());
        var restored = JsonSerializer.Deserialize<HierarchyExportData>(json)!;
        machines.DbB.ImportHierarchyData(restored);
        machines.DbB.ImportHierarchyData(restored);
        var copied = Assert.Single(machines.DbB.GetAppUsers());
        Assert.Equal(groups, copied.AdGroups);
        Assert.Equal(Earlier, copied.AdGroupsCapturedAt);
        Assert.Equal(Earlier, copied.AdGroupsAttemptedAt);
        Assert.Equal("ДОМЕН", copied.AdGroupsDomain);
        Assert.Empty(copied.AdGroupsStatus);
        Assert.Equal("naladchik", copied.Role);
    }

    [Fact]
    public void NarrowPush_RoundTripPreservesSnapshotAndFailure_WithoutChangingRole()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        m.DbA.TouchOrCreateAppUser("user");
        m.DbA.RecordAppUserGroups("user", new[] { "Администраторы", "Domain Users" }, "ELITA", Earlier);
        var before = m.DbA.FindAppUserByLogin("user")!;
        ConfigSyncService.PushAppUsersOnly(m.SvcA, m.Root.Path, "A");
        ConfigSyncService.PushAppUsersOnly(m.SvcB, m.Root.Path, "B");
        Assert.Equal(before.AdGroups, m.DbB.FindAppUserByLogin("user")!.AdGroups);

        m.DbB.RecordAppUserGroups("user", null, "OTHER", Later, AdGroupSnapshot.Failed);
        ConfigSyncService.PushAppUsersOnly(m.SvcB, m.Root.Path, "B");
        ConfigSyncService.PushAppUsersOnly(m.SvcA, m.Root.Path, "A");
        var returned = m.DbA.FindAppUserByLogin("user")!;
        Assert.Equal(before.AdGroups, returned.AdGroups);
        Assert.Equal("ELITA", returned.AdGroupsDomain);
        Assert.Equal(Earlier, returned.AdGroupsCapturedAt);
        Assert.Equal(Later, returned.AdGroupsAttemptedAt);
        Assert.Equal(AdGroupSnapshot.Failed, returned.AdGroupsStatus);
        Assert.Equal(before.Role, returned.Role);
        Assert.Equal(before.RoleUpdatedAt, returned.RoleUpdatedAt);
        Assert.Equal(before.RoleSource, returned.RoleSource);
    }

    [Fact]
    public void Merge_SnapshotAndAttemptHaveIndependentClocks_AndOldClientsCannotEraseThem()
    {
        using var m = new TwoMachines();
        var user = m.DbA.TouchOrCreateAppUser("user");
        m.DbA.RecordAppUserGroups("user", new[] { "Старая группа" }, "OLD", Earlier);
        m.DbA.RecordAppUserGroups("user", null, "OLD", Latest, AdGroupSnapshot.Failed);
        m.DbA.MergeAppUsersOnly(new()
        {
            new() { AdLogin = "user", AdGroups = new() { "Новая группа" }, AdGroupsCapturedAt = Later,
                AdGroupsDomain = "NEW", AdGroupsAttemptedAt = Later, RoleUpdatedAt = "" },
        });
        // У старого отправителя новых полей нет вообще.
        m.DbA.MergeAppUsersOnly(JsonSerializer.Deserialize<List<ExportedAppUser>>(
            """[{"ad_login":"user","role":"superadmin"}]""")!);
        var merged = m.DbA.FindAppUserByLogin("user")!;
        Assert.Equal(new[] { "Новая группа" }, merged.AdGroups);
        Assert.Equal(Later, merged.AdGroupsCapturedAt);
        Assert.Equal("NEW", merged.AdGroupsDomain);
        Assert.Equal(Latest, merged.AdGroupsAttemptedAt);
        Assert.Equal(AdGroupSnapshot.Failed, merged.AdGroupsStatus);
        Assert.Equal(user.RoleUpdatedAt, merged.RoleUpdatedAt);
        Assert.Equal(user.Role, merged.Role);

        m.DbA.RecordAppUserGroups("user", Array.Empty<string>(), "NEW", Latest);
        Assert.Empty(m.DbA.FindAppUserByLogin("user")!.AdGroups);
        m.DbA.RecordAppUserGroups("user", new[] { "Поздний ответ старого запроса" }, "OLD", Earlier);
        Assert.Empty(m.DbA.FindAppUserByLogin("user")!.AdGroups);
    }

    [Fact]
    public void StorageAndOfflineSuggestions_CompareCyrillicIgnoringCase_AndKeepDomainsSeparate()
    {
        using var m = new TwoMachines();
        m.DbA.TouchOrCreateAppUser("user");
        m.DbA.RecordAppUserGroups("user", new[] { "Инженеры", "инженеры", " ГРУППА ", "группа", "Admins", "ADMINS" },
            "ДОМЕН", Earlier);
        var saved = m.DbA.FindAppUserByLogin("user")!;
        Assert.Equal(3, saved.AdGroups.Count);
        Assert.Contains("Инженеры", saved.AdGroups);
        var suggestions = AdGroupSnapshot.ObservedGroups(new[]
        {
            saved,
            new AppUser { AdLogin = "other", AdGroups = new() { "инженеры", "Не тот домен" },
                AdGroupsCapturedAt = Later, AdGroupsDomain = "OTHER" },
            new AppUser { AdLogin = "newer", AdGroups = new() { "инженеры" },
                AdGroupsCapturedAt = Later, AdGroupsDomain = "домен" },
        }, " домен ", "ИНЖЕН");
        var group = Assert.Single(suggestions);
        Assert.Equal("инженеры", group.Name);
        Assert.Contains("newer", group.Description);
        Assert.Contains(Later, group.Description);
        Assert.Empty(AdGroupSnapshot.ObservedGroups(new[] { saved }, "OTHER", ""));
    }

    [Fact]
    public async Task Collection_DoesNotWaitForDirectory_AndPersistsPartialResultLater()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var before = db.TouchOrCreateAppUser("user");
        var pending = new TaskCompletionSource<AdGroupList>(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = false;
        var saving = AdGroupSnapshot.SaveAsync(db, "user", "ELITA", pending.Task, () => published = true);
        Assert.False(saving.IsCompleted);
        Assert.Empty(db.FindAppUserByLogin("user")!.AdGroupsCapturedAt);
        pending.SetResult(new AdGroupList(new() { new("Администраторы", null) }, false, null, "Часть записей недоступна")
            { ObservedAt = Earlier });
        await saving;
        var saved = db.FindAppUserByLogin("user")!;
        Assert.True(published);
        Assert.Equal(Earlier, saved.AdGroupsCapturedAt);
        Assert.Contains("неполным", saved.AdGroupsStatus);
        Assert.Equal(before.Role, saved.Role);
        Assert.Equal(before.RoleUpdatedAt, saved.RoleUpdatedAt);
    }

    [Fact]
    public async Task CollectionFailureAndPublishFailure_DoNotThrow_AndNeverStoreExceptionDetails()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        db.TouchOrCreateAppUser("user");
        var failure = Task.FromException<AdGroupList>(new InvalidOperationException("sensitive-request-details"));
        await AdGroupSnapshot.SaveAsync(db, "user", "ELITA", failure, () => throw new IOException("share unavailable"));
        var saved = db.FindAppUserByLogin("user")!;
        Assert.Equal(AdGroupSnapshot.Failed, saved.AdGroupsStatus);
        Assert.NotEmpty(saved.AdGroupsAttemptedAt);
        Assert.Empty(saved.AdGroupsCapturedAt);
        Assert.DoesNotContain("sensitive-request-details", JsonSerializer.Serialize(db.ExportHierarchyData()));
    }
}
