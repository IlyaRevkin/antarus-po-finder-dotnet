using System.IO;
using System.Reflection;
using System.Windows.Threading;
using AntarusPoFinder.App;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    public static IEnumerable<object[]> NotificationBannerCases()
    {
        foreach (var category in new[]
        {
            NotificationCategory.FirmwarePublished, NotificationCategory.UnknownEquipment,
            NotificationCategory.ConfigExchange, NotificationCategory.SyncConflicts,
            NotificationCategory.AppUpdateAvailable,
        })
        foreach (var show in new[] { false, true })
        foreach (var email in new[] { false, true })
            yield return new object[] { category, show, email };
    }

    private static object? InvokeNotificationMethod(object target, string name, params object[] args) =>
        target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);

    private static List<PendingEmail> NotificationMailQueue(MainWindowViewModel vm) =>
        (List<PendingEmail>)typeof(NotificationCenter).GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(vm.Notifications)!;

    // Run the real shell with timers disabled; pump async disk scans on the existing WPF test thread.
    private static void WithNotificationShell(Func<AppServices, MainWindowViewModel, TempRoot, Task> body)
    {
        Ui.Run(() =>
        {
            using var temp = new TempDb();
            using var root = new TempRoot();
            using var db = new Database(temp.Path);
            var cfg = new ConfigService(db);
            cfg.SetRole("superadmin");
            cfg.SetRootPath(root.Path);
            var services = new AppServices(db, cfg, new HierarchyService(db));
            var vm = new MainWindowViewModel(services, startBackgroundServices: false);
            cfg.SetEmailEnabled(true);
            cfg.SetSmtpHost("smtp.example.invalid");
            cfg.SetSmtpFrom("finder@example.invalid");
            cfg.SetEmailMode(EmailDeliveryMode.EveryNHours);
            cfg.SetEmailDigestHours(24); // queue only: no SMTP or external network
            foreach (var e in NotificationCategoryInfo.Events) cfg.SetEmailEventEnabled(e.Category, false);
            try
            {
                var task = body(services, vm, root);
                if (!task.IsCompleted)
                {
                    var dispatcher = Dispatcher.CurrentDispatcher;
                    var frame = new DispatcherFrame();
                    var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
                    timeout.Tick += (_, _) => frame.Continue = false;
                    _ = task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
                    timeout.Start();
                    Dispatcher.PushFrame(frame);
                    timeout.Stop();
                    Assert.True(task.IsCompleted, "Notification disk scan did not complete within 30 seconds");
                }
                task.GetAwaiter().GetResult();
            }
            finally
            {
                ((System.Threading.Timer?)typeof(NotificationCenter).GetField("_emailTimer", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(vm.Notifications))?.Dispose();
                ((DispatcherTimer?)typeof(MainWindowViewModel).GetField("_statusClearTimer", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(vm))?.Stop();
            }
        });
    }

    private static void AssertNotificationChannels(AppServices services, MainWindowViewModel vm,
        NotificationCategory category, bool show, bool email)
    {
        Assert.Equal(show ? 1 : 0, vm.Notifications.History.Count);
        Assert.Equal(show ? 1 : 0, services.Db.GetNotifications().Count);
        Assert.Equal(show ? 1 : 0, vm.Notifications.UnreadCount);
        if (show) Assert.Equal(category, Assert.Single(vm.Notifications.History).Category);
        Assert.Equal(email ? 1 : 0, NotificationMailQueue(vm).Count);
        if (email) Assert.Equal(category.ToString(), Assert.Single(NotificationMailQueue(vm)).Category);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NotificationShowStatus_RoutesMailIndependentlyOfDisplay(bool show, bool email)
    {
        WithNotificationShell((services, vm, _) =>
        {
            const NotificationCategory category = NotificationCategory.FirmwareReservations;
            services.Cfg.SetNotificationCategoryEnabled(category, show);
            services.Cfg.SetEmailEventEnabled(category, email);
            var reopened = false;
            ((IAppHost)vm).ShowStatus("Резерв номера истёк", category: category, reopen: () => reopened = true);
            Assert.Equal(show ? "Резерв номера истёк" : "", vm.StatusMessage);
            AssertNotificationChannels(services, vm, category, show, email);
            if (show)
            {
                Assert.Single(vm.Notifications.History).Reopen!();
                Assert.True(reopened);
            }
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void NotificationShowStatus_DefaultIsUserActions_AndLogsDoNotEnterHistoryOrMail()
    {
        WithNotificationShell((services, vm, _) =>
        {
            services.Cfg.SetEmailEventEnabled(NotificationCategory.UserActions, true);
            ((IAppHost)vm).ShowStatus("Диагностический лог", record: false);
            Assert.Equal("Диагностический лог", vm.StatusMessage);
            Assert.Empty(vm.Notifications.History);
            Assert.Empty(NotificationMailQueue(vm));
            ((IAppHost)vm).ShowStatus("Действие пользователя");
            AssertNotificationChannels(services, vm, NotificationCategory.UserActions, true, true);
            return Task.CompletedTask;
        });
    }

    [Theory]
    [MemberData(nameof(NotificationBannerCases))]
    public void NotificationBanners_RouteMailIndependentlyOfDisplay(NotificationCategory category, bool show, bool email)
    {
        WithNotificationShell(async (services, vm, root) =>
        {
            services.Cfg.SetNotificationCategoryEnabled(category, show);
            services.Cfg.SetEmailEventEnabled(category, email);
            bool visible;
            switch (category)
            {
                case NotificationCategory.FirmwarePublished:
                    var group = services.Db.GetAllEquipmentGroups().First();
                    var name = $"Notification-{Guid.NewGuid():N}";
                    var subtypeId = services.Db.UpsertEquipmentSubtype(new EquipmentSubType
                    {
                        GroupId = group.Id!.Value, Name = name, FolderName = name, Prefix = 90,
                    });
                    var mod = services.Db.GetAllModifications().First();
                    services.Db.AddFwVersion(new FwVersionRecord
                    {
                        SubtypeId = subtypeId, ControllerId = mod.ControllerId,
                        EqPrefix = group.Prefix, SubPrefix = 90, HwVersion = mod.HwVersion, SwVersion = 1,
                        DtStr = "20261201_0000", VersionRaw = "1.1.1.1.20261201_0000",
                        Filename = "firmware.psl", Status = "active",
                        AuthorId = services.Db.GetOrCreateUser("notification-test", "notification-test").Id,
                    });
                    var latest = Assert.Single(services.Db.GetLatestActiveFwVersions());
                    var cacheName = $"{latest.SubtypeFolder} {latest.CtrlName}".Trim();
                    Directory.CreateDirectory(Path.Combine(LocalFirmwareCache.DirFor(cacheName), "1.1.1.1.20260101_0000"));
                    vm.FwUpdateBannerVisible = true; // also clear a previously visible banner when muted
                    await (Task)InvokeNotificationMethod(vm, "CheckForFirmwareUpdatesAsync")!;
                    visible = vm.FwUpdateBannerVisible;
                    break;
                case NotificationCategory.UnknownEquipment:
                    Directory.CreateDirectory(Path.Combine(root.Path, "ПО"));
                    File.WriteAllText(Path.Combine(root.Path, "ПО", "unknown.txt"), "unknown");
                    vm.UnknownItemsBannerVisible = true;
                    await (Task)InvokeNotificationMethod(vm, "CheckForUnknownItemsAsync")!;
                    visible = vm.UnknownItemsBannerVisible;
                    break;
                case NotificationCategory.ConfigExchange:
                    vm.IncomingChangesBannerVisible = true;
                    InvokeNotificationMethod(vm, "ShowIncomingChangesBanner", new ConfigUpdateInfo("", "", "", 0,
                        new ImportCounts(), Changes: [new SyncChangeEntry { Description = "Изменён справочник" }]));
                    visible = vm.IncomingChangesBannerVisible;
                    break;
                case NotificationCategory.SyncConflicts:
                    InvokeNotificationMethod(services.Db, "RecordPendingConflict", "subtype", "notification-conflict", 1,
                        "Конфликт имён", "{}", "{}");
                    vm.HierarchyConflictBannerVisible = true;
                    InvokeNotificationMethod(vm, "CheckForHierarchyConflicts");
                    visible = vm.HierarchyConflictBannerVisible;
                    break;
                case NotificationCategory.AppUpdateAvailable:
                    services.Cfg.SetAppUpdatePath(root.Path);
                    services.Cfg.SetAppAutoUpdate(false);
                    var releaseName = $"AntarusPoFinder{(AppIdentity.IsBeta ? "Beta" : "")}-999.0.0.exe";
                    File.WriteAllText(Path.Combine(root.Path, releaseName), "test release, never installed");
                    vm.UpdateBannerVisible = true;
                    await (Task)InvokeNotificationMethod(vm, "CheckForAppUpdatesAsync")!;
                    visible = vm.UpdateBannerVisible;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(category));
            }
            Assert.Equal(show, visible);
            AssertNotificationChannels(services, vm, category, show, email);
            if (show && category is NotificationCategory.FirmwarePublished or NotificationCategory.AppUpdateAvailable)
            {
                services.Cfg.SetNotificationCategoryEnabled(category, false);
                Assert.Single(vm.Notifications.History).Reopen!();
                Assert.False(category == NotificationCategory.FirmwarePublished ? vm.FwUpdateBannerVisible : vm.UpdateBannerVisible);
            }
        });
    }
}
