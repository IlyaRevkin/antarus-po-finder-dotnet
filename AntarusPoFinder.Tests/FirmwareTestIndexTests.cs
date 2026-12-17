using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AntarusPoFinder.Tests;

public class FirmwareTestIndexTests
{
    [Fact]
    public void AuditCountsScaffoldServiceFoldersWithoutIssues()
    {
        using var root = new TempRoot();
        var po = Path.Combine(root.Path, "ПО");
        var subtype = Path.Combine(po, "НГР", "КНС");
        var controller = Path.Combine(subtype, "SMH4");
        var plan = new FwSyncPlan([new(1, 1, "НГР", "КНС", "SMH4", controller, new())]);
        Directory.CreateDirectory(controller);
        foreach (var folder in new[] { Path.Combine(subtype, HierarchyFolders.Passports),
                     Path.Combine(po, HierarchyFolders.UnknownFw), Path.Combine(po, HierarchyFolders.UnknownParams) })
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "file.bin"), "data");
        }

        var audit = FirmwareTestTreeAudit.Inspect(po, plan);
        Assert.True(audit.Complete);
        Assert.Empty(audit.Issues);
        Assert.Equal(7, audit.Directories);
        Assert.Equal(3, audit.Files);
    }

    [Theory]
    [InlineData("3.0.005.0777", null, "firmware.psl", false)]
    [InlineData("01312_SN00042", "3.0.005.0778", "firmware.psl", false)]
    [InlineData("01313", null, "3.0.005.0779_(01313).psl", false)]
    [InlineData("01314", null, "firmware.psl", true)]
    public void AuditFlagsOnlyOpcRequestsWithoutVersion(string folder, string? changelogVersion,
        string filename, bool needsReview)
    {
        using var root = new TempRoot();
        var po = Path.Combine(root.Path, "ПО");
        var controller = Path.Combine(po, "НГР", "КНС", "SMH4");
        var plan = new FwSyncPlan([new(1, 1, "НГР", "КНС", "SMH4", controller, new())]);
        var request = Path.Combine(OpcLayout.ControllerOpcFolder(controller), folder);
        var firmware = VersionLayout.FirmwareFolder(request);
        Directory.CreateDirectory(firmware);
        File.WriteAllText(Path.Combine(firmware, filename), "data");
        if (changelogVersion is not null)
            File.WriteAllText(Path.Combine(request, ChangelogFile.FileName), "# " + changelogVersion);

        var audit = FirmwareTestTreeAudit.Inspect(po, plan);
        Assert.True(audit.Complete);
        Assert.Equal(7, audit.Directories);
        Assert.Equal(changelogVersion is null ? 1 : 2, audit.Files);
        if (needsReview)
            Assert.Equal(new FirmwareTestTreeIssue(request, FirmwareTestTreeAudit.OpcNeedsReview), Assert.Single(audit.Issues));
        else
            Assert.Empty(audit.Issues);
    }

    [Fact]
    public void DedupTagRequiresFileAndExactTag()
    {
        const uint reparse = (uint)FileAttributes.ReparsePoint;
        Assert.True(FirmwareTestReparse.IsSafeDedupTag(reparse, 0x80000013));
        Assert.False(FirmwareTestReparse.IsSafeDedupTag(reparse, 0xA000000C));
        Assert.False(FirmwareTestReparse.IsSafeDedupTag(reparse | (uint)FileAttributes.Directory, 0x80000013));
        Assert.False(FirmwareTestReparse.IsSafeDedupTag(0, 0x80000013));
    }

    [Fact]
    public async Task PartialIndexNeverReadsThroughLinkedVersion()
    {
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        using var root = new TempRoot();
        using var outside = new TempRoot();
        var po = Path.Combine(root.Path, "new", "ПО");
        var controller = Path.Combine(po, "НГР", "КНС", "SMH4");
        var safe = Path.Combine(controller, "2.1.001.0001.20260101_0000");
        Directory.CreateDirectory(safe);
        File.WriteAllText(Path.Combine(safe, "safe.psl"), "safe");
        File.WriteAllText(Path.Combine(outside.Path, "outside.psl"), "outside");
        var linked = Path.Combine(controller, "2.1.001.0002.20260101_0000");
        var linkedFileVersion = Path.Combine(controller, "2.1.001.0003.20260101_0000");
        Directory.CreateDirectory(linkedFileVersion);
        try
        {
            Directory.CreateSymbolicLink(linked, outside.Path);
            File.CreateSymbolicLink(Path.Combine(linkedFileVersion, "linked.psl"), Path.Combine(outside.Path, "outside.psl"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        { return; } // Windows without developer mode / symlink privilege.
        var index = await FirmwareTestIndex.CreateAsync(new HierarchyService(db), po, Path.Combine(root.Path, "index"));
        Assert.True(index.IsPartial);
        Assert.Contains(index.Issues, i => i.Reason == FirmwareTestTreeAudit.LinkNotFollowed);
        var safeRow = Assert.Single(index.Search("safe.psl"));
        Assert.Throws<IOException>(() => FirmwareTestCache.Create(index, safeRow, Path.Combine(root.Path, "cache")));
        Assert.Empty(index.Search("outside.psl"));
        Assert.Empty(index.Search("linked.psl"));
        Assert.Equal("outside", File.ReadAllText(Path.Combine(outside.Path, "outside.psl")));
    }

    [Fact]
    public async Task IndexUsesOnlyTestFolderAndLeavesWorkingDatabaseAndFilesUntouched()
    {
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        var group = db.GetAllEquipmentGroups().First(g => g.Name == "НГР");
        var sub = db.GetSubtypesForGroup(group.Id!.Value).First(s => s.Name == "КНС");
        var mod = db.GetAllModifications().First(m => m.ControllerName == "SMH4");
        const string version = "2.1.001.0001.20260101_0000";
        var original = db.AddFwVersion(new FwVersionRecord { SubtypeId = sub.Id!.Value,
            ControllerId = mod.ControllerId, EqPrefix = group.Prefix, SubPrefix = sub.Prefix,
            HwVersion = mod.HwVersion, SwVersion = 1, DtStr = "20260101_0000", VersionRaw = version,
            Filename = "old.psl", Status = FwStatus.Disabled });
        var root = Path.Combine(Path.GetTempPath(), "finder-testindex-" + Guid.NewGuid().ToString("N"));
        var po = Path.Combine(root, "new", "ПО");
        var folder = Path.Combine(po, "НГР", "КНС", "SMH4", version);
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "new.psl");
        File.WriteAllText(file, "original bytes");
        var unknown = Path.Combine(po, "Новая группа", "legacy.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(unknown)!);
        File.WriteAllText(unknown, "legacy");
        try
        {
            var index = await FirmwareTestIndex.CreateAsync(new HierarchyService(db), po, Path.Combine(root, "local-index"));
            var row = Assert.Single(index.Search("НГР SMH4"));
            Assert.Equal(folder, row.Folder);
            Assert.Equal(folder, index.ExistingFolder(row));
            Assert.Equal(file, index.ExistingFile(row));
            var copy1 = FirmwareTestCache.Create(index, row, Path.Combine(root, "isolated-cache"));
            var copy2 = FirmwareTestCache.Create(index, row, Path.Combine(root, "isolated-cache"));
            Assert.NotEqual(copy1.VersionFolder, copy2.VersionFolder);
            Assert.Equal("original bytes", File.ReadAllText(copy1.SelectedFile));
            File.WriteAllText(copy1.SelectedFile, "changed in local cache");
            Assert.Equal("original bytes", File.ReadAllText(file));
            Assert.Equal("original bytes", File.ReadAllText(copy2.SelectedFile));
            Assert.Throws<IOException>(() => FirmwareTestCache.Create(index, row, Path.Combine(po, "bad-cache")));
            Assert.Equal("original bytes", File.ReadAllText(file));
            Assert.Equal(FwStatus.Disabled, db.GetFwVersionById(original)!.Status);
            Assert.Empty(index.Search("old.psl"));
            Assert.Single(index.Search("new.psl"));
            Assert.Single(index.Search("КНС SMH4"));
            Assert.Single(index.Search(""));
            Assert.Contains(index.Issues, issue => issue.Path.Contains("Новая группа"));
            using var indexDb = new SqliteConnection($"Data Source={index.IndexPath};Mode=ReadOnly;Pooling=False");
            indexDb.Open();
            using var command = indexDb.CreateCommand();
            command.CommandText = "SELECT count(*) FROM candidates";
            Assert.Equal(1L, command.ExecuteScalar());
            Assert.Null(index.ExistingFolder(row with { Folder = root }));
            Assert.Null(index.ExistingFile(row with { Filename = "..\\old.psl" }));
        }
        finally { Directory.Delete(root, true); }
    }
}
