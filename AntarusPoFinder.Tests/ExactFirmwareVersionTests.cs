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

    /// <summary>Метку сборки дописали к имени папки уже существующей версии (или срезали при
    /// перекладке диска): номер тот же, метка есть только с одной стороны. Папка та самая, и
    /// прятать её от заливки не за что — иначе после переезда на перестроенный диск карточка
    /// видна, а кнопки не работают. Ровно это и нашлось при сверке старого ПО с перестроенным.</summary>
    [Theory]
    [InlineData("1.2.3.4", "1.2.3.4.20261210_1200")]
    [InlineData("1.2.3.4.20261210_1200", "1.2.3.4")]
    public void BuildStampAddedOrDroppedOnOneSideOnly_StillIdentifiesTheSameBuild(string version, string folderName)
    {
        using var root = new TempRoot();
        var actual = Path.Combine(root.Path, folderName);
        Build(actual);
        Assert.Equal(actual, FirmwareDiskPresence.ResolveVersionDir(Path.Combine(root.Path, version),
            version, requireExactVersion: true));
    }

    /// <summary>А вот две папки с одним номером — по-прежнему отказ: какая из них та самая, отсюда
    /// не видно, и выбирать папку для заливки в ПЛК по алфавиту нельзя.</summary>
    [Fact]
    public void StampOnOneSide_ButTwoCandidates_IsStillRefused()
    {
        using var root = new TempRoot();
        const string version = "1.2.3.4";
        Build(Path.Combine(root.Path, "1.2.3.4.20261210_1200"));
        Build(Path.Combine(root.Path, "1.2.3.4.20261211_0900"));
        Assert.Null(FirmwareDiskPresence.ResolveVersionDir(Path.Combine(root.Path, version),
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
