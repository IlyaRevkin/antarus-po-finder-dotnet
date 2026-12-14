using System.Linq;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

public class SearchSourceNameTests
{
    private static int Add(Database db, string sourceName)
    {
        var group = db.GetAllEquipmentGroups().First(g => g.Name == "НГР");
        var subtype = db.GetSubtypesForGroup(group.Id!.Value).First(s => s.Name == "КНС");
        var mod = db.GetAllModifications().First(m => m.ControllerName == "SMH4");
        return db.AddFwVersion(new FwVersionRecord
        {
            SubtypeId = subtype.Id!.Value, ControllerId = mod.ControllerId,
            EqPrefix = group.Prefix, SubPrefix = subtype.Prefix, HwVersion = mod.HwVersion,
            SwVersion = 1, DtStr = "20260101_0000", VersionRaw = "2.1.001.0001.20260101_0000",
            Filename = "2.1.001.0001.psl", SourceName = sourceName, Status = "active"
        });
    }

    [Theory]
    [InlineData("ВИХРЬ", false)]
    [InlineData("вихрь-насос_42.psl", true)]
    public void FindsOriginalFilename(string query, bool exact)
    {
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        var id = Add(db, "Вихрь-насос_42.psl");
        var tokens = SearchService.Normalize(query).Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(db.SearchFwVersions(tokens, exactWord: exact, phrase: query), r => r.Row.Id == id);
    }

    [Fact]
    public void CorrectedNameRebuildsCachedSearchIndex()
    {
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        var id = Add(db, "Омега.psl");
        Assert.Contains(db.SearchFwVersions(new[] { "ОМЕГА" }, phrase: "омега"), r => r.Row.Id == id);
        db.UpdateFwVersion(id, sourceName: "Вихрь.psl");
        Assert.DoesNotContain(db.SearchFwVersions(new[] { "ОМЕГА" }, phrase: "омега"), r => r.Row.Id == id);
        Assert.Contains(db.SearchFwVersions(new[] { "ВИХРЬ" }, phrase: "вихрь"), r => r.Row.Id == id);
    }

    [Fact]
    public void MixedKeyboardLayoutIsCorrectedAgainstOriginalName()
    {
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        var id = Add(db, "Вихрь.psl");
        var query = "КНС db[h";
        var tokens = SearchService.Normalize(query).Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
        var hit = Assert.Single(db.SearchFwVersions(tokens, phrase: query).Where(r => r.Row.Id == id));
        Assert.Equal(2, hit.MatchedTokens);
    }
}
