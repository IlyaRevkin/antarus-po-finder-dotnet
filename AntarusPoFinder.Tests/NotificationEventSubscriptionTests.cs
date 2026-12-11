using System.Reflection;
using AntarusPoFinder.App;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class NotificationEventSubscriptionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PublicationAndPlcSuccess_AreIndependent_InHistoryAndEmail(bool showPublication)
    {
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        var cfg = new ConfigService(db);
        cfg.SetEmailEnabled(true);
        cfg.SetSmtpHost("smtp.example.invalid");
        cfg.SetSmtpFrom("finder@example.invalid");
        cfg.SetEmailMode(EmailDeliveryMode.EveryNHours);
        cfg.SetEmailDigestHours(24); // queue only, never contact SMTP
        cfg.SetNotificationCategoryEnabled(NotificationCategory.FirmwarePublished, showPublication);
        cfg.SetNotificationCategoryEnabled(NotificationCategory.PlcTransferCompleted, !showPublication);
        cfg.SetEmailEventEnabled(NotificationCategory.FirmwarePublished, !showPublication);
        cfg.SetEmailEventEnabled(NotificationCategory.PlcTransferCompleted, showPublication);
        var center = new NotificationCenter(db, cfg);
        try
        {
            center.Add("Вышла новая прошивка", NotificationCategory.FirmwarePublished);
            center.Add("Прошивка загружена в ПЛК", NotificationCategory.PlcTransferCompleted);
            var shown = showPublication ? NotificationCategory.FirmwarePublished : NotificationCategory.PlcTransferCompleted;
            Assert.Equal(shown, Assert.Single(center.History).Category);
            Assert.Equal(shown, Assert.Single(db.GetNotifications()).Category);
            Assert.Equal(1, center.UnreadCount);
            var pending = (List<PendingEmail>)typeof(NotificationCenter)
                .GetField("_pending", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(center)!;
            Assert.Equal((showPublication ? NotificationCategory.PlcTransferCompleted : NotificationCategory.FirmwarePublished).ToString(),
                Assert.Single(pending).Category);
        }
        finally
        {
            ((System.Threading.Timer?)typeof(NotificationCenter).GetField("_emailTimer", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(center))?.Dispose();
        }
    }

    [Fact]
    public void Migration_InheritsEveryLegacyGroup_AndPreservesExplicitOverridesOnRestart()
    {
        using var temp = new TempDb();
        using (var db = new Database(temp.Path))
        {
            db.SetSetting("notification_categories_disabled", "[\"FirmwareAndParams\",\"Sync\"]");
            db.SetSetting("notification_categories_muted_unread", "[\"Inspection\"]");
            db.SetSetting("email_categories", "FirmwareAndParams,Inspection");
            db.SetSetting("my_email_categories", "Sync");
            var cfg = new ConfigService(db);
            cfg.MigrateNotificationEventPreferences();
            foreach (var e in NotificationCategoryInfo.Events)
            {
                Assert.Equal(e.LegacyCategory is not (NotificationCategory.FirmwareAndParams or NotificationCategory.Sync), cfg.IsNotificationCategoryEnabled(e.Category));
                Assert.Equal(e.LegacyCategory != NotificationCategory.Inspection, cfg.IsNotificationCategoryCountedUnread(e.Category));
                Assert.Equal(e.LegacyCategory is NotificationCategory.FirmwareAndParams or NotificationCategory.Inspection, cfg.IsEmailEventEnabled(e.Category));
                Assert.Equal(e.LegacyCategory == NotificationCategory.Sync, cfg.IsPersonalEmailEventEnabled(e.Category));
            }
            cfg.SetNotificationCategoryEnabled(NotificationCategory.FirmwarePublished, true);
            cfg.SetEmailEventEnabled(NotificationCategory.PlcTransferCompleted, false);
        }
        using (var db = new Database(temp.Path))
        {
            var cfg = new ConfigService(db);
            cfg.MigrateNotificationEventPreferences();
            var first = db.GetAllSettings().ToDictionary(x => x.Key, x => x.Value);
            cfg.MigrateNotificationEventPreferences();
            Assert.Equal(first.OrderBy(x => x.Key), db.GetAllSettings().OrderBy(x => x.Key));
            Assert.True(cfg.IsNotificationCategoryEnabled(NotificationCategory.FirmwarePublished));
            Assert.False(cfg.IsNotificationCategoryEnabled(NotificationCategory.PlcTransferCompleted));
            Assert.False(cfg.IsEmailEventEnabled(NotificationCategory.PlcTransferCompleted));
            Assert.True(cfg.IsEmailEventEnabled(NotificationCategory.FirmwarePublished));
        }
    }

    [Fact]
    public void AllEmailEventsCanBeDisabled_AndPersonalFilterOnlyAppliesToOwnAddress()
    {
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        var cfg = new ConfigService(db);
        cfg.SetMyEmail("me@example.org");
        foreach (var (category, _) in NotificationCategoryInfo.All)
        {
            cfg.SetEmailEventEnabled(category, false);
            cfg.SetPersonalEmailEventEnabled(category, false);
        }
        var now = DateTime.Now;
        var pending = NotificationCategoryInfo.All.Select(e => new PendingEmail(now, e.Category.ToString(), "event")).ToArray();
        Assert.False(EmailSchedule.Decide(cfg.EmailDelivery(), now, pending, now.AddDays(-1)).SendNow);
        cfg.SetEmailEventEnabled(NotificationCategory.FirmwarePublished, true);
        cfg.SetPersonalEmailEventEnabled(NotificationCategory.FirmwarePublished, true);
        Assert.Equal(nameof(NotificationCategory.FirmwarePublished), Assert.Single(
            EmailSchedule.Decide(cfg.EmailDelivery(), now, pending, now.AddDays(-1)).Items).Category);
        Assert.True(cfg.PersonalEmailAllows("ME@example.org", "FirmwarePublished"));
        Assert.False(cfg.PersonalEmailAllows("me@example.org", "PlcTransferCompleted"));
        Assert.True(cfg.PersonalEmailAllows("colleague@example.org", "PlcTransferCompleted"));
    }

    [Fact]
    public void LegacyHistoryNamesRemainReadable_WithoutRewritingOrLosingReadState()
    {
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        string[] legacy = ["General", "Sync", "FirmwareAndParams", "Inspection", "Hierarchy", "AppUpdates"];
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={temp.Path}"))
        {
            connection.Open();
            foreach (var name in legacy.Append("FutureCategory"))
            {
                using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO notifications(text,category,created_at,repeats,is_read) VALUES(@text,@category,'2026-12-01 10:00:00',3,1)";
                command.Parameters.AddWithValue("@text", name);
                command.Parameters.AddWithValue("@category", name);
                command.ExecuteNonQuery();
            }
        }
        var before = db.GetNotifications();
        new ConfigService(db).MigrateNotificationEventPreferences();
        foreach (var item in db.GetNotifications())
        {
            Assert.True(item.IsRead);
            Assert.Equal(3, item.Repeats);
            Assert.Equal(item.Text == "FutureCategory" ? NotificationCategory.General : Enum.Parse<NotificationCategory>(item.Text), item.Category);
            Assert.False(string.IsNullOrEmpty(NotificationCategoryInfo.Label(item.Category)));
        }
        Assert.Equal(before.Select(x => x.Id), db.GetNotifications().Select(x => x.Id));
    }

    [Fact]
    public void SameTextForDifferentEvents_DoesNotMergeTheirHistory()
    {
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        db.SaveNotification("Готово", NotificationCategory.FirmwarePublished, DateTime.Now);
        db.SaveNotification("Готово", NotificationCategory.PlcTransferCompleted, DateTime.Now);
        Assert.Equal(2, db.GetNotifications().Count);
    }

    [Fact]
    public void LegacyEmailRulesAndSchedule_IncludeDescendants_ButSpecificRulesDoNot()
    {
        var old = new EmailRule { Category = "FirmwareAndParams", Recipient = "old@example.org" };
        var specific = new EmailRule { Category = "FirmwarePublished", Recipient = "release@example.org" };
        Assert.Equal(2, EmailRouting.RecipientsFor("FirmwarePublished", [old, specific]).Count);
        Assert.Equal("old@example.org", Assert.Single(EmailRouting.RecipientsFor("PlcTransferCompleted", [old, specific])));
        Assert.True(new EmailScheduleSettings(Categories: ["FirmwareAndParams"]).CategoryAllowed("FirmwarePublished"));
        Assert.False(new EmailScheduleSettings(Categories: ["FirmwarePublished"]).CategoryAllowed("PlcTransferCompleted"));
    }

    [Fact]
    public void LocalEventPreferences_DoNotChangeSharedContentSignature()
    {
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        var cfg = new ConfigService(db);
        cfg.MigrateNotificationEventPreferences();
        var services = new AppServices(db, cfg, new HierarchyService(db));
        var before = ConfigSyncService.ComputeContentSignature(services);
        cfg.SetNotificationCategoryEnabled(NotificationCategory.FirmwarePublished, false);
        cfg.SetNotificationCategoryCountedUnread(NotificationCategory.FirmwarePublished, false);
        cfg.SetPersonalEmailEventEnabled(NotificationCategory.FirmwarePublished, false);
        Assert.Equal(before, ConfigSyncService.ComputeContentSignature(services));
        cfg.SetEmailEventEnabled(NotificationCategory.FirmwarePublished, false);
        Assert.NotEqual(before, ConfigSyncService.ComputeContentSignature(services));
    }

    [Fact]
    public void EmailEventFalseAndTrueSync_AsExplicitValues_LocalChoicesStayLocal()
    {
        using var machines = new TwoMachines();
        machines.SetSharedRoot();
        var a = machines.SvcA.Cfg;
        var b = machines.SvcB.Cfg;
        a.SetEmailEventEnabled(NotificationCategory.PlcTransferCompleted, false);
        a.SetNotificationCategoryEnabled(NotificationCategory.FirmwarePublished, false);
        a.SetPersonalEmailEventEnabled(NotificationCategory.FirmwarePublished, false);
        var root = machines.Root.Path;
        void Transfer()
        {
            ConfigSyncService.Export(machines.SvcA, root, "A");
            ConfigSyncService.Apply(machines.SvcB, ConfigSyncService.ConfigPathFor(root), root);
        }
        Transfer();
        Assert.False(b.IsEmailEventEnabled(NotificationCategory.PlcTransferCompleted));
        Assert.True(b.IsNotificationCategoryEnabled(NotificationCategory.FirmwarePublished));
        Assert.True(b.IsPersonalEmailEventEnabled(NotificationCategory.FirmwarePublished));
        a.SetEmailEventEnabled(NotificationCategory.PlcTransferCompleted, true);
        Transfer();
        Assert.True(b.IsEmailEventEnabled(NotificationCategory.PlcTransferCompleted));
        Assert.Equal("true", b.Get(ConfigService.EmailEventPrefix + NotificationCategory.PlcTransferCompleted));
    }
}
