using System.Security.Principal;
using AntarusPoFinder.App.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

public class SchematicWebSecurityTests
{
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
}
