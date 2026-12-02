using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

public class FirmwareSyncSafetyTests
{
    [Fact]
    public void CopyToLocal_CopyFailsAfterFirstFile_PreservesOldCopyAndCleansStaging()
    {
        var name = "sync_test_" + Guid.NewGuid().ToString("N");
        var source = Path.Combine(Path.GetTempPath(), name);
        var local = LocalFirmwareCache.DirFor(name);
        var destination = Path.Combine(local, "1.0");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destination);
        try
        {
            File.WriteAllText(Path.Combine(destination, "old.psl"), "working");
            File.WriteAllText(Path.Combine(source, "a.psl"), "new");
            File.WriteAllText(Path.Combine(source, "b.psl"), "locked");
            var files = Directory.GetFiles(source);
            using var locked = new FileStream(files[1], FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.ThrowsAny<IOException>(() => FirmwareSync.CopyToLocal(new HierarchyResult
                { Name = name, VersionRaw = "1.0", FirmwareDir = source }));
            Assert.Equal("working", File.ReadAllText(Path.Combine(destination, "old.psl")));
            Assert.Single(Directory.GetDirectories(local));
            Assert.Single(Directory.GetFiles(destination));
        }
        finally
        {
            Directory.Delete(source, true);
            if (Directory.Exists(local)) Directory.Delete(local, true);
        }
    }

    [Fact]
    public void CopyToLocal_KeptVersion_PreservesMarkerAndReplacesFiles()
    {
        var name = "sync_test_" + Guid.NewGuid().ToString("N");
        var source = Path.Combine(Path.GetTempPath(), name);
        var local = LocalFirmwareCache.DirFor(name);
        var destination = Path.Combine(local, "1.0");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destination);
        try
        {
            File.WriteAllText(Path.Combine(source, "new.psl"), "new");
            File.WriteAllText(Path.Combine(destination, "old.psl"), "old");
            LocalFirmwareCache.SetKept(name, "1.0", true);
            FirmwareSync.CopyToLocal(new HierarchyResult
                { Name = name, VersionRaw = "1.0", FirmwareDir = source });
            Assert.True(LocalFirmwareCache.IsKept(name, "1.0"));
            Assert.Equal("new", File.ReadAllText(Path.Combine(destination, "new.psl")));
            Assert.False(File.Exists(Path.Combine(destination, "old.psl")));
        }
        finally
        {
            Directory.Delete(source, true);
            if (Directory.Exists(local)) Directory.Delete(local, true);
        }
    }
}
