using System.IO;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class ExactFirmwareVersionTests
{
    private static void Build(string dir)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "project.lfs"), "x");
    }

    [Theory]
    [InlineData("1.2.3.4.20261209_1200")]
    [InlineData("1.2.9.4.20261210_1200")]
    public void SameNumberOrTimestampAlone_DoesNotIdentifyFirmware(string neighbourName)
    {
        using var root = new TempRoot();
        const string version = "1.2.3.4.20261210_1200";
        var missing = Path.Combine(root.Path, version);
        Build(Path.Combine(root.Path, neighbourName));
        Assert.Null(FirmwareDiskPresence.ResolveVersionDir(missing, version, requireExactVersion: true));
    }

    [Fact]
    public void UnambiguousRenamedFolderOfExactBuild_IsAllowed()
    {
        using var root = new TempRoot();
        const string version = "1.2.3.4.20261210_1200";
        var renamed = Path.Combine(root.Path, version + "_ОТКАТАНО");
        Build(renamed);
        Assert.Equal(renamed, FirmwareDiskPresence.ResolveVersionDir(Path.Combine(root.Path, version),
            version, requireExactVersion: true));
    }

    [Fact]
    public void AmbiguousCopies_AreNotChosenAlphabetically()
    {
        using var root = new TempRoot();
        const string version = "1.2.3.4.20261210_1200";
        Build(Path.Combine(root.Path, version + "_копия1"));
        Build(Path.Combine(root.Path, version + "_копия2"));
        Assert.Null(FirmwareDiskPresence.ResolveVersionDir(Path.Combine(root.Path, version),
            version, requireExactVersion: true));
    }

    [Fact]
    public void ExactEmptyFolder_IsNotReplacedByAnotherBuild()
    {
        using var root = new TempRoot();
        const string version = "1.2.3.4.20261210_1200";
        var own = Path.Combine(root.Path, version);
        Directory.CreateDirectory(own);
        Build(Path.Combine(root.Path, "1.2.3.4.20261209_1200"));
        Assert.Equal(own, FirmwareDiskPresence.ResolveVersionDir(own, version, requireExactVersion: true));
    }
}
