using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

public class FirmwareSyncSafetyTests
{
    [Fact]
    public void CopyToLocal_DoesNotCacheAnotherBuildUnderRequestedVersionName()
    {
        using var root = new AntarusPoFinder.Tests.TestHelpers.TempRoot();
        const string version = "1.2.3.4.20261210_1200";
        var other = Path.Combine(root.Path, "1.2.3.4.20261209_1200");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "other.lfs"), "чужая сборка");
        var name = "sync_exact_" + Guid.NewGuid().ToString("N");

        // Чужой LFS нельзя даже копировать под именем выбранной версии: после этого карточка
        // видела бы формально правильный путь к локальной копии и уже не распознала бы подмену.
        Assert.Throws<DirectoryNotFoundException>(() => FirmwareSync.CopyToLocal(new HierarchyResult
        {
            Name = name,
            VersionRaw = version,
            FirmwareDir = Path.Combine(root.Path, version),
        }));
        Assert.False(Directory.Exists(LocalFirmwareCache.DirFor(name)));
    }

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
