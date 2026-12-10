using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Infrastructure;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class SuperAdminTests
{
    [Theory]
    [InlineData("superadmin", true, true)]
    [InlineData("administrator", true, false)]
    [InlineData("programmer", false, false)]
    [InlineData("naladchik", false, false)]
    [InlineData(null, false, false)]
    public void AdministrativeHierarchy(string? role, bool admin, bool superAdmin)
    {
        Assert.Equal(admin, AppSessions.IsAdmin(role));
        Assert.Equal(superAdmin, AppSessions.IsSuperAdmin(role));
    }

    [Theory]
    [InlineData("superadmin", 3, true)]
    [InlineData("administrator", 2, false)]
    [InlineData("programmer", 2, false)]
    [InlineData("naladchik", 2, false)]
    public void Sessions_OwnLoginAcrossMachines_OnlySuperAdminSeesAndTerminatesOthers(
        string role, int count, bool canTerminate)
    {
        var now = new DateTime(2026, 12, 9, 12, 0, 0);
        // Машины задаём явно: пустые имена означали бы один ключ склейки, а здесь проверяются две машины.
        var own = new AppSession { SessionId = "mine", MachineName = "PC-1", UserLogin = "Revkin.I", HeartbeatAt = "2026-12-09 12:00:00" };
        var otherMachine = new AppSession { SessionId = "other-pc", MachineName = "PC-2", UserLogin = "revkin.i", HeartbeatAt = own.HeartbeatAt };
        var foreign = new AppSession { SessionId = "foreign", UserLogin = "petrov", HeartbeatAt = own.HeartbeatAt };
        var visible = AppSessions.Visible(new[] { own, otherMachine, foreign }, role, "REVKIN.I", now);

        Assert.Equal(count, visible.Count);
        Assert.Contains(visible, s => s.SessionId == own.SessionId);
        Assert.Contains(visible, s => s.SessionId == otherMachine.SessionId);
        Assert.Equal(canTerminate, AppSessions.CanTerminate(role, foreign, own.SessionId, now));
        Assert.False(AppSessions.CanTerminate(role, own, own.SessionId, now));
    }

    [Theory]
    [InlineData("SuperAdmins")]
    [InlineData("/Antarus/superadmins")]
    [InlineData(" SuperAdmins ")]
    public void GroupResolution_SuperAdminWinsOverEveryOtherGroup(string group)
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        Assert.Equal("", cfg.Get("ad_group_superadmin"));
        cfg.Set("ad_group_superadmin", "SuperAdmins");
        cfg.Set("ad_group_administrator", "Admins");
        cfg.Set("ad_group_programmer", "Programmers");
        cfg.Set("ad_group_naladchik", "Operators");

        Assert.Equal(new[] { "superadmin", "administrator", "programmer", "naladchik" }, RoleFromGroups.RolesHighestFirst);
        Assert.Equal("superadmin", RoleFromGroups.Detect(cfg, new[] { "Operators", "Admins", "Programmers", group }));
        var roles = AdRosterSync.ResolveRoles(new[]
        {
            new AdGroupMember("administrator", "revkin.i"),
            new AdGroupMember("superadmin", "revkin.i"),
            new AdGroupMember("programmer", "revkin.i"),
        });
        Assert.Equal("superadmin", roles["revkin.i"]);
    }

    [Fact]
    public void Password_DefaultIsHashed_SeparateAndPersisted()
    {
        using var file = new TempDb();
        string stored;
        using (var db = new Database(file.Path))
        {
            var cfg = new ConfigService(db);
            Assert.True(PasswordHasher.IsHashed(cfg.SuperAdminPassword()));
            Assert.True(cfg.VerifySuperAdminPassword("12345"));
            Assert.False(cfg.VerifySuperAdminPassword(""));
            Assert.False(cfg.VerifySuperAdminPassword("wrong"));
            cfg.SetAdminPassword("AdminOnly");
            cfg.SetSuperAdminPassword("SuperOnly");
            stored = cfg.SuperAdminPassword();
            Assert.True(PasswordHasher.IsHashed(stored));
            Assert.NotEqual("SuperOnly", stored);
            Assert.True(cfg.VerifySuperAdminPassword("SuperOnly"));
            Assert.False(cfg.VerifySuperAdminPassword("AdminOnly"));
            Assert.False(cfg.VerifyAdminPassword("SuperOnly"));
            Assert.True(cfg.VerifyAdminPassword("AdminOnly"));
        }
        using var reopened = new Database(file.Path);
        var loaded = new ConfigService(reopened);
        Assert.Equal(stored, loaded.SuperAdminPassword());
        Assert.True(loaded.VerifySuperAdminPassword("SuperOnly"));
        Assert.False(loaded.VerifySuperAdminPassword("12345"));
    }

    [Fact]
    public void Password_ExistingDatabaseWithoutSuperAdminHash_KeepsPasswordLoginDisabled()
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path))
        {
            var cfg = new ConfigService(db);
            cfg.SetAdminPassword("ExistingAdmin");
            db.SetSetting("superadmin_password", "");
        }
        // Повторное открытие проверяет и результат обновления, и его идемпотентность.
        for (var i = 0; i < 2; i++)
        {
            using var reopened = new Database(file.Path);
            var loaded = new ConfigService(reopened);
            Assert.Equal("", loaded.SuperAdminPassword());
            Assert.False(loaded.VerifySuperAdminPassword("12345"));
            Assert.False(loaded.VerifySuperAdminPassword(""));
            Assert.True(loaded.VerifyAdminPassword("ExistingAdmin"));
        }
    }

    [Fact]
    public void Password_DefaultWarning_FollowsActualPassword()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        Assert.True(cfg.IsSuperAdminPasswordDefault());
        cfg.SetSuperAdminPassword("UniquePassword");
        Assert.False(cfg.IsSuperAdminPasswordDefault());
        // Соль меняется: предупреждение нельзя вычислять сравнением двух строк хешей.
        cfg.SetSuperAdminPassword("12345");
        Assert.True(cfg.IsSuperAdminPasswordDefault());
        db.SetSetting("superadmin_password", "");
        Assert.False(cfg.IsSuperAdminPasswordDefault());
    }

    [Theory]
    [InlineData("administrator")]
    [InlineData("superadmin")]
    public void BothAdminsKeepExistingPermissions(string role)
    {
        // У супер-администратора появился собственный раздел «ИТ», но прежние права общие.
        Assert.True(RolesConfig.RoleAccess["administrator"].IsSubsetOf(RolesConfig.RoleAccess[role]));
        Assert.True(FirmwareFileReplace.CanReplace(role));
        Assert.True(ParamTableEditing.CanEdit(role));
        Assert.True(ParamGroupEditing.CanEdit(role));
        var ticket = new Ticket { Type = TicketType.Bug, CreatedBy = "someone-else" };
        Assert.True(TicketVisibility.CanSee(ticket, role, "me"));
        Assert.True(TicketVisibility.CanModerate(ticket, role, "me"));
    }

    [Theory]
    [InlineData("superadmin", "administrator", "superadmin", true)]
    [InlineData("superadmin", "superadmin", "administrator", true)]
    // Роли раздаёт только супер-администратор: обычному администратору отказываем и в тех
    // назначениях, что раньше были ему позволены, — иначе он сам себе выпишет высшую роль.
    [InlineData("administrator", "naladchik", "administrator", false)]
    [InlineData("administrator", "naladchik", "programmer", false)]
    [InlineData("administrator", "administrator", "superadmin", false)]
    [InlineData("administrator", "superadmin", "administrator", false)]
    [InlineData("programmer", "naladchik", "administrator", false)]
    public void AssigningRoles_OnlySuperAdminAssignsAnyRole(string actor, string current, string next, bool allowed) =>
        Assert.Equal(allowed, RolesConfig.CanAssignUserRole(actor, current, next));
}
