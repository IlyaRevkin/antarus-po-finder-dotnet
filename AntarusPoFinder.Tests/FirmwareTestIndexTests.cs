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
