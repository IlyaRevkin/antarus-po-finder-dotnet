using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

public class MobileSchematicSearchTests
{
    [Fact]
    public void BackgroundSearchFindsSchemeAfterTwentyThousandOtherFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "mobile-scheme-large-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // These are not schemes, but still must be traversed to reach later items.
            for (var i = 0; i < 20100; i++)
                using (File.Create(Path.Combine(root, $"{i:D5}.tmp"))) { }
            File.WriteAllText(Path.Combine(root, "zzz-target.pdf"), "sample");
            using var service = new MobileSchematicSearch();
            var result = service.Search(root, new[] { ".pdf" }, "zzz-target");
            Assert.True(SpinWait.SpinUntil(() => !(result = service.Search(root, new[] { ".pdf" }, "zzz-target")).Running, TimeSpan.FromSeconds(30)));
            Assert.False(result.Incomplete);
            Assert.Equal("zzz-target.pdf", Assert.Single(result.Hits).FileName);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void SearchUsesConfiguredExtensionsAndOpaqueLinks_AndOpenIsBoundToRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "mobile-scheme-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var cabinet = Path.Combine(root, "КНС-123"); Directory.CreateDirectory(cabinet);
            File.WriteAllText(Path.Combine(cabinet, "Электрическая.pdf"), "sample");
            File.WriteAllText(Path.Combine(cabinet, "Параметры.txt"), "secret");
            using var service = new MobileSchematicSearch();
            var result = service.Search(root, new[] { ".pdf" }, "КНС 123");
            Assert.True(SpinWait.SpinUntil(() => !(result = service.Search(root, new[] { ".pdf" }, "КНС 123")).Running, TimeSpan.FromSeconds(5)));
            var hit = Assert.Single(result.Hits);
            Assert.Equal("КНС-123", hit.Name);
            Assert.DoesNotContain(root, hit.Id);
            Assert.Null(service.Open(root, "../../Параметры.txt"));
            Assert.Null(service.Open(Path.GetTempPath(), hit.Id));
            var opened = service.Open(root, hit.Id);
            Assert.NotNull(opened);
            using (opened!.Value.Stream) Assert.Equal("Электрическая.pdf", opened.Value.FileName);
            var noDwg = service.Search(root, new[] { ".dwg" }, "КНС");
            Assert.True(SpinWait.SpinUntil(() => !(noDwg = service.Search(root, new[] { ".dwg" }, "КНС")).Running, TimeSpan.FromSeconds(5)));
            Assert.Empty(noDwg.Hits);
            Assert.Null(service.Open(root, hit.Id));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void SchemeTabPreservesQueryAndEscapesResults()
    {
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        var main = MobileSite.Render(db, "", "?q=P0-10", "/token");
        Assert.Contains("/token/s?q=P0-10", main.Html);
        var result = new MobileSite.SchematicResult(new[] { new MobileSite.SchematicItem("abc", "<script>", "x.pdf") });
        var page = MobileSite.Render(db, "s", "?q=abc", "/token", schematics: result);
        Assert.Contains("/token/s/file/abc", page.Html);
        Assert.Contains("&lt;script&gt;", page.Html);
        Assert.DoesNotContain("<script>", page.Html);
        Assert.DoesNotContain("8766", page.Html);
        var running = MobileSite.Render(db, "s", "?q=abc", "/token", schematics: new(Array.Empty<MobileSite.SchematicItem>(), Running: true));
        Assert.Contains("Поиск продолжается", running.Html);
        Assert.Contains("/token/s?q=abc", running.Html);
    }
}
