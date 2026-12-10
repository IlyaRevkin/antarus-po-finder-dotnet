using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class AuthenticationPolicyTests
{
    private static readonly string[] PolicyKeys =
    [
        "ad_domain", "ad_auth_mode", "ad_http_url",
        "ad_group_superadmin", "ad_group_administrator", "ad_group_programmer", "ad_group_naladchik",
        "oidc_authority", "oidc_client_id", "oidc_groups_claim", "ad_require_login",
    ];

    [Theory]
    [InlineData("administrator", false)]
    [InlineData("programmer", false)]
    [InlineData("naladchik", false)]
    [InlineData(null, false)]
    [InlineData("superadmin", true)]
    public void SavingPolicy_ChecksActorAtPersistenceBoundary(string? role, bool allowed)
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        Assert.Equal(allowed, AuthenticationPolicy.CanEdit(role));

        foreach (var key in PolicyKeys)
        {
            cfg.Set(key, "original");
            Assert.True(AuthenticationPolicy.IsPolicyKey(key));
            Assert.Equal(allowed, cfg.TrySaveAuthenticationPolicy(role,
                new Dictionary<string, string> { [key] = "replacement" }, out var message));
            Assert.Equal(allowed ? "replacement" : "original", db.GetSetting(key));
            Assert.Equal(allowed ? "" : AuthenticationPolicy.SaveDeniedMessage, message);
        }
    }

    [Fact]
    public void AdminCannotPromoteOwnGroup_EvenAfterOpeningSettingsAsSuperAdmin()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        var changes = new Dictionary<string, string>
        {
            ["ad_group_superadmin"] = "MyAdmins",
            ["ad_domain"] = "UntrustedDomain",
            ["ad_auth_mode"] = "http",
            ["ad_http_url"] = "https://untrusted.example",
        };
        cfg.Set("ad_group_administrator", "MyAdmins");
        cfg.SetRole("superadmin");
        Assert.True(AuthenticationPolicy.CanEdit(cfg.CurrentRole()));
        cfg.SetRole("administrator");
        var before = changes.Keys.ToDictionary(key => key, cfg.Get);

        Assert.False(cfg.TrySaveAuthenticationPolicy(cfg.CurrentRole(), changes, out _));
        foreach (var (key, value) in before) Assert.Equal(value, cfg.Get(key));
        Assert.Equal("administrator", RoleFromGroups.Detect(cfg, new[] { "MyAdmins" }));

        Assert.True(cfg.TrySaveAuthenticationPolicy("superadmin", changes, out _));
        Assert.Equal("superadmin", RoleFromGroups.Detect(cfg, new[] { "MyAdmins" }));
    }

    [Theory]
    [InlineData("server_url")]
    [InlineData("server_key")]
    [InlineData("ad_require_login_default_days")]
    public void OtherConnectionSettings_KeepTheirExistingAccess(string key)
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        cfg.SetRole("administrator");
        Assert.False(AuthenticationPolicy.IsPolicyKey(key));
        cfg.Set(key, "changed");
        Assert.Equal("changed", cfg.Get(key));
    }
}
