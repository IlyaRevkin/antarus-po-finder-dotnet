using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

/// <summary>В общей папке «Инструкция» рядом с папкой контроллера лежат документы сразу нескольких
/// версий линейки. Выбор «самого свежего файла» отдавал старой версии интерактивную инструкцию
/// новой, а новой — старый PDF: жалоба «инструкции старая новая не везде норм подтянулись, для той
/// же пожарки пришлось вручную манипулировать данными». Документ своей версии узнаётся по
/// каноническому имени (см. InstructionNaming).</summary>
public class InstructionVersionPickTests
{
    private const string Old = "2.1.0042.0001.20250210_1010";
    private const string New = "2.1.0043.0001.20260801_0900";

    private static string Shared(TempRoot root)
    {
        var folder = VersionLayout.SlotFolder(
            Path.Combine(root.Path, "ПО", "ПЖ", "2.0", "SMH5"), HierarchyFolders.Instructions);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static string Put(string folder, string name, DateTime written)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(path, written);
        return path;
    }

    [Fact]
    public void OldVersion_KeepsItsPdf_EvenWhenNewerHtmlLiesNextToIt()
    {
        using var root = new TempRoot();
        var folder = Shared(root);
        var oldPdf = Put(folder, InstructionNaming.BuildFileName(Old, ".pdf"), new DateTime(2025, 2, 10));
        Put(folder, InstructionNaming.BuildFileName(New, ".html"), new DateTime(2026, 8, 1));

        var doc = InstructionDocResolver.Resolve(null, folder, versionRaw: Old);
        Assert.Equal(oldPdf, doc.Pdf);
        Assert.Null(doc.Html);
        Assert.Equal(oldPdf, doc.PathForViewing(preferInteractive: true));
        Assert.Equal(oldPdf, doc.PathForViewing(preferInteractive: false));
    }

    [Fact]
    public void NewVersion_GetsItsHtml_EvenWhenAnotherPdfIsNewer()
    {
        using var root = new TempRoot();
        var folder = Shared(root);
        var newHtml = Put(folder, InstructionNaming.BuildFileName(New, ".html"), new DateTime(2026, 1, 1));
        Put(folder, InstructionNaming.BuildFileName(Old, ".pdf"), new DateTime(2026, 9, 9));

        var doc = InstructionDocResolver.Resolve(null, folder, versionRaw: New);
        Assert.Equal(newHtml, doc.Html);
        Assert.Null(doc.Pdf);
        Assert.Equal(newHtml, doc.PathForViewing(preferInteractive: true));
    }

    [Fact]
    public void VersionWithoutOwnFiles_StillInheritsLineInstruction()
    {
        using var root = new TempRoot();
        var folder = Shared(root);
        var shared = Put(folder, "Инструкция на линейку.pdf", new DateTime(2025, 5, 5));
        Put(folder, InstructionNaming.BuildFileName(New, ".html"), new DateTime(2026, 8, 1));

        var doc = InstructionDocResolver.Resolve(null, folder, versionRaw: Old);
        Assert.True(doc.HasAny);
        Assert.Equal(shared, doc.Pdf);
    }

    [Fact]
    public void UnnamedCompanionStaysWithItsVersion()
    {
        using var root = new TempRoot();
        var folder = Shared(root);
        var ownPdf = Put(folder, InstructionNaming.BuildFileName(Old, ".pdf"), new DateTime(2025, 2, 10));
        var loose = Put(folder, "черновик.docx", new DateTime(2025, 2, 11));

        var doc = InstructionDocResolver.Resolve(null, folder, versionRaw: Old);
        Assert.Equal(ownPdf, doc.Pdf);
        Assert.Equal(loose, doc.Docx);
    }

    [Fact]
    public void WithoutVersion_BehaviourIsUnchanged()
    {
        using var root = new TempRoot();
        var folder = Shared(root);
        Put(folder, InstructionNaming.BuildFileName(Old, ".pdf"), new DateTime(2025, 2, 10));
        var newest = Put(folder, InstructionNaming.BuildFileName(New, ".html"), new DateTime(2026, 8, 1));

        var doc = InstructionDocResolver.Resolve(null, folder);
        Assert.Equal(newest, doc.Html);
    }

    [Fact]
    public void NamingKnowsWhoseFileItIs()
    {
        var own = InstructionNaming.BuildFileName(Old, ".pdf");
        Assert.True(InstructionNaming.BelongsTo(own, Old));
        Assert.False(InstructionNaming.BelongsTo(own, New));
        Assert.True(InstructionNaming.BelongsToAnotherVersion(own, New));
        Assert.False(InstructionNaming.BelongsToAnotherVersion("инструкция на линейку.pdf", New));
        Assert.False(InstructionNaming.BelongsToAnotherVersion(own, null));
    }
}
