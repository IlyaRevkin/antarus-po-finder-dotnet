using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

/// <summary>Жалоба Ильи 17.12.2026: «задал жёстко брать инструкцию из первой версии — всё равно
/// заглушка». Первую версию откатили, папка стала «…_ОТКАТАНО», а записанный у соседей путь остался
/// прежним. См. VersionPathRetarget.</summary>
public class VersionPathRetargetTests
{
    private static string Version(TempRoot root, string folderName)
    {
        var dir = Path.Combine(root.Path, "ПО", "ТГР", "ВНС", "SMH4", folderName);
        Directory.CreateDirectory(Path.Combine(dir, "Инструкция"));
        return dir;
    }

    [Fact]
    public void RolledBackFolderStillAnswersForTheStoredDocumentPath()
    {
        using var root = new TempRoot();
        var real = Version(root, "3.0.0004.0001_ОТКАТАНО");
        var document = Path.Combine(real, "Инструкция", "инструкция_3.0.0004.0001.pdf");
        File.WriteAllText(document, "%PDF-1.7");

        var stored = Path.Combine(root.Path, "ПО", "ТГР", "ВНС", "SMH4", "3.0.0004.0001",
            "Инструкция", "инструкция_3.0.0004.0001.pdf");
        Assert.False(File.Exists(stored));
        Assert.Equal(document, VersionPathRetarget.Fix(stored));
        Assert.Equal(document, DocFileResolver.Resolve(stored, null));
        Assert.Equal(document, InstructionDocResolver.Resolve(stored, null).Newest);
    }

    [Fact]
    public void OtherBuildsAreNeverSubstituted()
    {
        using var root = new TempRoot();
        var other = Version(root, "3.0.0004.0002_ОТКАТАНО");
        File.WriteAllText(Path.Combine(other, "Инструкция", "инструкция_3.0.0004.0002.pdf"), "%PDF-1.7");

        var stored = Path.Combine(root.Path, "ПО", "ТГР", "ВНС", "SMH4", "3.0.0004.0001",
            "Инструкция", "инструкция_3.0.0004.0001.pdf");
        Assert.Equal(stored, VersionPathRetarget.Fix(stored));
        Assert.Null(DocFileResolver.Resolve(stored, null));
    }

    [Fact]
    public void ExistingPathsAndNonVersionPathsAreLeftAlone()
    {
        using var root = new TempRoot();
        var real = Version(root, "3.0.0004.0003");
        var document = Path.Combine(real, "Инструкция", "инструкция_3.0.0004.0003.pdf");
        File.WriteAllText(document, "%PDF-1.7");
        Assert.Equal(document, VersionPathRetarget.Fix(document));

        // Папка версии на месте, а файла в ней нет — подменять нечего.
        var missing = Path.Combine(real, "Инструкция", "инструкция_другая.pdf");
        Assert.Equal(missing, VersionPathRetarget.Fix(missing));

        var outside = Path.Combine(root.Path, "Конфиг", "что-то.pdf");
        Assert.Equal(outside, VersionPathRetarget.Fix(outside));
        Assert.Null(VersionPathRetarget.Fix(null));
        Assert.Equal("", VersionPathRetarget.Fix(""));
    }

    /// <summary>Та же причина на уровень ниже: папка отката должна опознаваться как ТА ЖЕ версия.</summary>
    [Fact]
    public void RolledBackFolderIsRecognisedAsTheSameBuild()
    {
        using var root = new TempRoot();
        var real = Version(root, "3.0.0004.0001_ОТКАТАНО");
        File.WriteAllText(Path.Combine(real, "Инструкция", "инструкция_3.0.0004.0001.pdf"), "%PDF-1.7");
        var stored = Path.Combine(root.Path, "ПО", "ТГР", "ВНС", "SMH4", "3.0.0004.0001");
        Assert.Equal(real, FirmwareDiskPresence.ResolveVersionDir(stored, "3.0.0004.0001", requireExactVersion: true));
    }
}
