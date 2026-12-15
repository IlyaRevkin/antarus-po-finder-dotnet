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

    [Fact]
    public void SeparatesOpcCabinetsAndDoesNotGuessMissingOrConflictingMarkers()
    {
        string Id(string folder, string file) => FirmwareTestGrouping.OpcIdentity(folder, file);
        Assert.Equal(Id(@"C:\ПО\ОПЦ\01312_SN00042", "2.1.0004.0002_(01312)_SN00042.psl"),
            Id(@"C:\ПО\другое\01312_SN00042", "2.1.0004.0003_(01312)_SN00042.psl"));
        Assert.NotEqual(Id(@"C:\ПО\ОПЦ\01312_SN00042", "2.1.0004.0002_(01312)_SN00042.psl"),
            Id(@"C:\ПО\ОПЦ\01312_SN00043", "2.1.0004.0002_(01312)_SN00043.psl"));
        Assert.StartsWith("PATH:", Id(@"C:\ПО\ОПЦ\01312", "2.1.0004.0002.psl"));
        Assert.StartsWith("PATH:", Id(@"C:\ПО\ОПЦ\01312_SN00042", "2.1.0004.0002_(01312)_SN00043.psl"));
        var rows = new[] {
            new FirmwareTestIndex.Row("НГР", "КНС", "SMH4", "v1", @"C:\ПО\ОПЦ\01312_SN00042", "2.1.0004.0002_(01312)_SN00042.psl", "", "", true),
            new FirmwareTestIndex.Row("НГР", "КНС", "SMH4", "v2", @"C:\ПО\ОПЦ\01312_SN00043", "2.1.0004.0002_(01312)_SN00043.psl", "", "", true),
            new FirmwareTestIndex.Row("НГР", "КНС", "SMH4", "v3", @"C:\ПО\ОПЦ\01312", "2.1.0004.0002.psl", "", "", true),
        };
        var groups = FirmwareTestGrouping.Create(rows, r => r.Group, r => r.Subtype, r => r.Controller,
            r => r.IsOpc, r => FirmwareTestGrouping.OpcIdentity(r.Folder, r.Filename));
        Assert.Equal(3, groups.Count);
        Assert.All(groups, g => Assert.Single(g.Versions));
    }
}
