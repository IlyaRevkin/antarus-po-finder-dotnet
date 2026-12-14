using System.Linq;
using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

public class FirmwareTestGroupingTests
{
    [Fact]
    public void GroupsByEquipmentAndControllerWithoutLosingVersionsOrMixingOpc()
    {
        var rows = new[] {
            new FirmwareTestIndex.Row("НГР", "КНС", "SMH4", "1.0.0004.0001", "a", "a.psl", "", "", false),
            new FirmwareTestIndex.Row("нгр", "кнс", "smh4", "1.0.0004.0002", "b", "b.psl", "", "", false),
            new FirmwareTestIndex.Row("НГР", "КНС", "SMH4", "1.0.0004.0003", "opc", "c.psl", "", "", true),
            new FirmwareTestIndex.Row("НГР", "КНС", "SMH5", "1.0.0005.0001", "d", "d.psl", "", "", false),
        };
        var groups = FirmwareTestGrouping.Create(rows, r => r.Group, r => r.Subtype, r => r.Controller, r => r.IsOpc);
        Assert.Equal(3, groups.Count);
        Assert.Equal(new[] { "a", "b" }, groups[0].Versions.Select(v => v.Folder));
        Assert.Single(groups[1].Versions);
        Assert.True(groups[1].IsOpc);
        Assert.Equal(rows.Length, groups.Sum(g => g.Versions.Count));
    }
}
