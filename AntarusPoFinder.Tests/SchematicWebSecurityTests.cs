using System.Security.Principal;
using AntarusPoFinder.App.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

public class SchematicWebSecurityTests
{
    [Fact]
    public void SettingsPersistLocallyWithoutPasswordOrAutostart()
    {
        var root = Path.Combine(Path.GetTempPath(), "schematic-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "settings.json");
            var before = new SchematicWebLocalSettings("10.0.67.61", 8766, new[] { @"ELITA\designer", @"ELITA\engineer" });
            before.Save(path);
            var after = SchematicWebLocalSettings.Load(path);
            Assert.Equal(before.Address, after.Address);
            Assert.Equal(before.Port, after.Port);
            Assert.Equal(before.Allowed, after.Allowed);
            var json = File.ReadAllText(path);
            Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("enabled", json, StringComparison.OrdinalIgnoreCase);
            File.WriteAllText(path, "{ broken");
            Assert.Empty(SchematicWebLocalSettings.Load(path).Allowed);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void RequiresPasswordAndDomainAccountInExplicitAllowListBeforeAdCheck()
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"ANTARUS\designer" };
        Assert.False(SchematicWebServer.IsEligibleForAdLogin("", "secret", allowed));
        Assert.False(SchematicWebServer.IsEligibleForAdLogin(@"ANTARUS\designer", "", allowed));
        Assert.False(SchematicWebServer.IsEligibleForAdLogin(@"ANTARUS\other", "secret", allowed));
        Assert.True(SchematicWebServer.IsEligibleForAdLogin(@"antarus\DESIGNER", "secret", allowed));
    }

    [Fact]
    public void OnlyExistingAllowedFileBelowRootCanBeServed()
    {
        var temp = Path.Combine(Path.GetTempPath(), "schematic-web-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(temp, "schematics");
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "scheme.pdf"); File.WriteAllText(file, "test");
            var wrong = Path.Combine(root, "secret.txt"); File.WriteAllText(wrong, "test");
            var outside = Path.Combine(temp, "outside.pdf"); File.WriteAllText(outside, "test");
            Assert.True(SchematicWebServer.IsSafePath(root, file));
            Assert.False(SchematicWebServer.IsSafePath(root, outside));
            Assert.False(SchematicWebServer.IsSafePath(root, wrong));
            Assert.False(SchematicWebServer.IsSafePath(root, Path.Combine(root, "..", "outside.pdf")));
        }
        finally { Directory.Delete(temp, true); }
    }
    [Fact]
    public void OpenedHandleMustResolveInsideTheConfiguredRoot()
    {
        var temp = Path.Combine(Path.GetTempPath(), "schematic-handle-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(temp, "schematics");
        Directory.CreateDirectory(root);
        try
        {
            var inside = Path.Combine(root, "scheme.pdf");
            var outside = Path.Combine(temp, "outside.pdf");
            File.WriteAllText(inside, "scheme");
            File.WriteAllText(outside, "private");
            using var safe = SchematicWebServer.OpenVerifiedFile(root, inside);
            using var escaped = SchematicWebServer.OpenVerifiedFile(root, outside);
            Assert.NotNull(safe);
            Assert.Null(escaped);
        }
        finally { Directory.Delete(temp, true); }
    }
    [Theory]
    [InlineData("drawing.PDF", "application/pdf")]
    [InlineData("drawing.png", "image/png")]
    [InlineData("drawing.dwg", null)]
    [InlineData("drawing.html", null)]
    public void OnlyBrowserSupportedFileTypesOpenInline(string path, string? contentType)
        => Assert.Equal(contentType, SchematicWebServer.BrowserContentType(path));
    [Fact]
    public void SearchWarnsAboutErrorsAndLimits()
    {
        Assert.False(SchematicWebServer.SearchIsIncomplete(false, 0, 0));
        Assert.True(SchematicWebServer.SearchIsIncomplete(true, 0, 0));
        Assert.True(SchematicWebServer.SearchIsIncomplete(false, 1, 0));
        Assert.True(SchematicWebServer.SearchIsIncomplete(false, 0, 200));
    }
}
