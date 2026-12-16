using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Microsoft.Data.Sqlite;

namespace AntarusPoFinder.Tests;

public class NotificationActionTests
{
    [Fact]
    public void ActionTag_SurvivesDatabaseRestart()
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path))
        {
            var saved = db.SaveNotification("обновление", NotificationCategory.AppUpdateStatus,
                DateTime.Now, actionTag: "whatsnew:3.1.1.20");
            Assert.Equal("whatsnew:3.1.1.20", saved.ActionTag);
        }

        using var reopened = new Database(file.Path);
        Assert.Equal("whatsnew:3.1.1.20", Assert.Single(reopened.GetNotifications()).ActionTag);
    }

    [Theory]
    [InlineData(null, "whatsnew:3.1.1.20")]
    [InlineData("", "whatsnew:3.1.1.20")]
    [InlineData("  ", "whatsnew:3.1.1.20")]
    [InlineData("whatsnew:3.1.1.21", "whatsnew:3.1.1.21")]
    public void RepeatedText_PreservesOrReplacesActionTag(string? incoming, string expected)
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var first = db.SaveNotification("обновление", NotificationCategory.AppUpdateStatus,
            DateTime.Now, actionTag: "whatsnew:3.1.1.20");
        var repeated = db.SaveNotification(first.Text, first.Category, DateTime.Now, actionTag: incoming);

        Assert.Equal(first.Id, repeated.Id);
        Assert.Equal(2, repeated.Repeats);
        Assert.Equal(expected, repeated.ActionTag);
        Assert.Equal(expected, Assert.Single(db.GetNotifications()).ActionTag);
    }

    [Theory]
    [InlineData("AppUpdates", "Обновление до версии 3.1.1.20. Нажмите…", "whatsnew:3.1.1.20")]
    [InlineData("AppUpdateStatus", "Обновление до версии 3.1.1.20. Нажмите…", "whatsnew:3.1.1.20")]
    [InlineData("AppUpdateStatus", "Обновление до версии 3.1. Нажмите…", "whatsnew:3.1")]
    [InlineData("AppUpdateStatus", "Обновление до версии 3.1.1. Нажмите…", "whatsnew:3.1.1")]
    [InlineData("General", "Обновление до версии 3.1.1.20. Нажмите…", null)]
    [InlineData("AppUpdateStatus", "Обновление до версии неизвестно. Нажмите…", null)]
    [InlineData("AppUpdateStatus", "Обновление до версии 3. Нажмите…", null)]
    [InlineData("AppUpdateStatus", "Обновление до версии 3.1.1.20.5. Нажмите…", null)]
    [InlineData("AppUpdateStatus", "Обновление до версии 3.1beta. Нажмите…", null)]
    [InlineData("AppUpdateStatus", "Обновление до версии 3..1. Нажмите…", null)]
    [InlineData("AppUpdateStatus", "Обновление до версии 3.1", null)]
    public void Migration_AddsColumnAndBackfillsOnlyStrictLegacyUpdates(string category, string text, string? expected)
    {
        using var file = new TempDb();
        using (var conn = new SqliteConnection($"Data Source={file.Path}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            // Схема установленной версии: столбца action ещё нет.
            cmd.CommandText = """
                CREATE TABLE notifications (
                    id INTEGER PRIMARY KEY AUTOINCREMENT, text TEXT NOT NULL, category TEXT NOT NULL,
                    created_at TEXT NOT NULL, repeats INTEGER NOT NULL, is_read INTEGER NOT NULL);
                INSERT INTO notifications(text, category, created_at, repeats, is_read)
                VALUES (@text, @category, '2026-12-01 10:00:00', 4, 1);
                """;
            cmd.Parameters.AddWithValue("@text", text);
            cmd.Parameters.AddWithValue("@category", category);
            cmd.ExecuteNonQuery();
        }

        // Повторное открытие проверяет идемпотентность и схемы, и заполнения.
        for (var i = 0; i < 2; i++)
        {
            using var db = new Database(file.Path);
            var entry = Assert.Single(db.GetNotifications());
            Assert.Equal(expected, entry.ActionTag);
            Assert.Equal(text, entry.Text);
            Assert.Equal(4, entry.Repeats);
            Assert.True(entry.IsRead);
            Assert.Equal(new DateTime(2026, 12, 1, 10, 0, 0), entry.When);
        }
    }

    [Theory]
    [InlineData(null, "whatsnew:3.1.1.20")]
    [InlineData("", "whatsnew:3.1.1.20")]
    [InlineData("  ", "whatsnew:3.1.1.20")]
    [InlineData("future:keep-me", "future:keep-me")]
    public void Migration_FillsEmptyTagsButPreservesExistingOnes(string? initial, string expected)
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path))
            db.SaveNotification("Обновление до версии 3.1.1.20. Нажмите…",
                NotificationCategory.AppUpdateStatus, DateTime.Now);
        using (var conn = new SqliteConnection($"Data Source={file.Path}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE notifications SET action=@a";
            cmd.Parameters.AddWithValue("@a", (object?)initial ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        using var reopened = new Database(file.Path);
        Assert.Equal(expected, Assert.Single(reopened.GetNotifications()).ActionTag);
    }

    [Fact]
    public void Resolver_SelectsExactVersionAndBodyFromHistory()
    {
        AppChangelogEntry[] history =
        [
            new("3.1.1.21", "другой релиз", DateTime.Today),
            new("3.1.1.20", "нужные заметки", DateTime.Today.AddDays(-1)),
        ];
        var result = WhatsNewNotificationAction.Resolve("whatsnew:3.1.1.20", history);
        Assert.NotNull(result);
        Assert.Equal("3.1.1.20", result.Version);
        Assert.Equal("нужные заметки", result.Notes);
    }

    [Theory]
    [InlineData("3.1")]
    [InlineData("3.1.1")]
    [InlineData("3.1.1.20")]
    public void Resolver_AcceptsTwoToFourVersionComponents(string version)
    {
        var entry = new AppChangelogEntry(version, "заметки", DateTime.Today);
        Assert.Equal(entry, WhatsNewNotificationAction.Resolve($"whatsnew:{version}", [entry]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown:3.1.1.20")]
    [InlineData("whatsnew:3")]
    [InlineData("whatsnew:v3.1.1.20")]
    [InlineData("whatsnew:3.1.1.20.5")]
    [InlineData("whatsnew:3.1.1.20-beta")]
    [InlineData("whatsnew:3..1")]
    [InlineData("whatsnew:3.1.1.20\n")]
    [InlineData(" whatsnew:3.1.1.20")]
    public void Resolver_RejectsMalformedTagsEvenIfHistoryContainsMatchingText(string? tag)
    {
        var version = tag?.Replace("whatsnew:", "") ?? "";
        Assert.Null(WhatsNewNotificationAction.Resolve(tag,
            [new AppChangelogEntry(version, "заметки", DateTime.Today)]));
    }

    [Fact]
    public void Resolver_ReturnsNullForMissingOrEmptyNotes()
    {
        Assert.Null(WhatsNewNotificationAction.Resolve("whatsnew:3.1.1.20", []));
        Assert.Null(WhatsNewNotificationAction.Resolve("whatsnew:3.1.1.20",
            [new AppChangelogEntry("3.1.1.21", "другой релиз", DateTime.Today)]));
        Assert.Null(WhatsNewNotificationAction.Resolve("whatsnew:3.1.1.20",
            [new AppChangelogEntry("3.1.1.20", "  ", DateTime.Today)]));
    }

    [Fact]
    public void Center_RestoresLoadedHistoryWhenResolverIsAssigned_WithoutInvokingActions()
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path))
        {
            new ConfigService(db).AddAppChangelogEntry("3.1.1.20", "заметки", DateTime.Today);
            db.SaveNotification("обновление", NotificationCategory.AppUpdateStatus,
                DateTime.Now, actionTag: "whatsnew:3.1.1.20");
            db.SaveNotification("нет записи", NotificationCategory.AppUpdateStatus,
                DateTime.Now, actionTag: "whatsnew:3.1.1.21");
            db.SaveNotification("неизвестная метка", NotificationCategory.General,
                DateTime.Now, actionTag: "future:action");
        }
        using var reopened = new Database(file.Path);
        var cfg = new ConfigService(reopened);
        var center = new NotificationCenter(reopened, cfg);
        Assert.All(center.History, e => Assert.False(e.CanReopen));
        var called = false;
        center.ActionResolver = tag => WhatsNewNotificationAction.Resolve(tag, cfg.AppChangelogHistory()) is null
            ? null : (() => { called = true; }, true);

        var entry = center.History.Single(e => e.Text == "обновление");
        Assert.True(entry.CanReopen);
        Assert.True(entry.ReopenIsModal);
        Assert.All(center.History.Where(e => e != entry), e => Assert.False(e.CanReopen));
        Assert.False(called);
        entry.Reopen!();
        Assert.True(called);
    }

    [Fact]
    public void Center_ResolvesNewTagsAndRepeats_PreservesLiveActionsOnUntaggedRepeats()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var center = new NotificationCenter(db, new ConfigService(db));
        var called = "";
        center.ActionResolver = tag => tag.StartsWith("whatsnew:")
            ? (() => { called = tag; }, true) : null;

        var entry = center.Add("обновление", NotificationCategory.AppUpdateStatus, actionTag: "whatsnew:3.1.1.20")!;
        Assert.True(entry.CanReopen);
        Assert.True(entry.ReopenIsModal);
        var originalAction = entry.Reopen;
        Assert.Same(entry, center.Add(entry.Text, entry.Category));
        Assert.Same(originalAction, entry.Reopen);
        Assert.Equal("whatsnew:3.1.1.20", entry.ActionTag);

        center.Add(entry.Text, entry.Category, actionTag: "whatsnew:3.1.1.21");
        entry.Reopen!();
        Assert.Equal("whatsnew:3.1.1.21", called);
        center.Add(entry.Text, entry.Category, actionTag: "future:action");
        Assert.False(entry.CanReopen);

        Action banner = () => { called = "banner"; };
        var live = center.Add("баннер", NotificationCategory.General, reopen: banner)!;
        center.Add(live.Text, live.Category);
        Assert.Same(banner, live.Reopen);
        Assert.False(live.ReopenIsModal);
    }
}
