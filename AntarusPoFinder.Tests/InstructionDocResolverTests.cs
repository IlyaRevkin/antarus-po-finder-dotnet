using System;
using System.IO;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>Инструкция на карточке поиска — набор действий (папка / правка docx / PDF для печати /
/// печать) вместо одного «Открыть». Резолвер отвечает, что из этого доступно: где папка, есть ли
/// исходный docx для правки, есть ли pdf для печати, и не устарел ли pdf относительно docx (тогда его
/// надо пересобрать перед печатью).</summary>
public class InstructionDocResolverTests
{
    private static string Touch(string root, string name, DateTime? written = null)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        if (written is { } w) File.SetLastWriteTimeUtc(path, w);
        return path;
    }

    [Fact]
    public void DocxWithoutPdf_ReportedStaleAndPrintable()
    {
        using var root = new TempRoot();
        var shared = Path.Combine(root.Path, "Инструкция");
        var docx = Touch(shared, "инструкция.docx");

        var doc = InstructionDocResolver.Resolve(storedPath: null, shared);

        Assert.Equal(shared, doc.Folder);
        Assert.Equal(docx, doc.Docx);
        Assert.Null(doc.Pdf);
        Assert.True(doc.PdfStale);          // pdf ещё нет — собрать перед печатью
        Assert.True(doc.CanPrint);          // печатать есть чем (соберём из docx)
        Assert.True(doc.HasAny);
        Assert.Equal(Path.ChangeExtension(docx, ".pdf"), doc.ExpectedPdfPath);
    }

    [Fact]
    public void FreshPdf_NotStale()
    {
        using var root = new TempRoot();
        var shared = Path.Combine(root.Path, "Инструкция");
        Touch(shared, "инструкция.docx", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var pdf = Touch(shared, "инструкция.pdf", new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));

        var doc = InstructionDocResolver.Resolve(storedPath: null, shared);

        Assert.Equal(pdf, doc.Pdf);
        Assert.False(doc.PdfStale);         // pdf свежее docx — пересборка не нужна
    }

    [Fact]
    public void PdfOlderThanDocx_IsStale()
    {
        using var root = new TempRoot();
        var shared = Path.Combine(root.Path, "Инструкция");
        Touch(shared, "инструкция.docx", new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc));
        Touch(shared, "инструкция.pdf", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var doc = InstructionDocResolver.Resolve(storedPath: null, shared);

        Assert.True(doc.PdfStale);          // docx правили после сборки pdf — пересобрать
    }

    [Fact]
    public void PdfOnly_NoDocx_PrintableAndNotStale()
    {
        using var root = new TempRoot();
        var shared = Path.Combine(root.Path, "Инструкция");
        var pdf = Touch(shared, "инструкция.pdf");

        var doc = InstructionDocResolver.Resolve(storedPath: null, shared);

        Assert.Null(doc.Docx);
        Assert.Equal(pdf, doc.Pdf);
        Assert.False(doc.PdfStale);         // docx нет — из чего пересобирать, нечего сравнивать
        Assert.True(doc.CanPrint);
        Assert.Null(doc.ExpectedPdfPath);   // собирать не из чего
    }

    [Fact]
    public void LegacyFile_NotPrintableNotEditable_ButHasFolder()
    {
        using var root = new TempRoot();
        var shared = Path.Combine(root.Path, "Инструкция");
        Touch(shared, "инструкция.html");

        var doc = InstructionDocResolver.Resolve(storedPath: null, shared);

        Assert.True(doc.HasAny);            // файл инструкции есть — «Открыть папку»/«Открыть» доступны
        Assert.Null(doc.Docx);
        Assert.Null(doc.Pdf);
        Assert.False(doc.CanPrint);         // печатать/править нечем
        Assert.Equal(shared, doc.Folder);
    }

    [Fact]
    public void PicksNewestDocxAndPdfSeparately()
    {
        using var root = new TempRoot();
        var shared = Path.Combine(root.Path, "Инструкция");
        Touch(shared, "старая.docx", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var newDocx = Touch(shared, "новая.docx", new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc));
        var newPdf = Touch(shared, "новая.pdf", new DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc));

        var doc = InstructionDocResolver.Resolve(storedPath: null, shared);

        Assert.Equal(newDocx, doc.Docx);
        Assert.Equal(newPdf, doc.Pdf);
        Assert.False(doc.PdfStale);
    }

    [Fact]
    public void SharedFolderPreferredOverStoredPath()
    {
        using var root = new TempRoot();
        var stored = Touch(root.Path, "версия/старая-инструкция.docx", new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var shared = Path.Combine(root.Path, "Инструкция");
        Touch(shared, "актуальная.docx", new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc));

        var doc = InstructionDocResolver.Resolve(stored, shared);

        // Папка конвертации — общая папка «Инструкция», docx берётся из неё, а не из пути версии.
        Assert.Equal(shared, doc.Folder);
    }

    [Fact]
    public void NothingAtAll_EmptyDoc()
    {
        using var root = new TempRoot();

        var doc = InstructionDocResolver.Resolve(
            Path.Combine(root.Path, "нет.docx"), Path.Combine(root.Path, "нет-папки"));

        Assert.False(doc.HasAny);
        Assert.Null(doc.Folder);
        Assert.Null(doc.Docx);
        Assert.Null(doc.Pdf);
        Assert.False(doc.CanPrint);
        Assert.False(doc.PdfStale);
    }

    [Theory]
    [InlineData(false, ".html")]
    [InlineData(true, ".html")]
    [InlineData(true, ".HTML")]
    [InlineData(true, ".htm")]
    [InlineData(true, ".HtM")]
    public void HtmlAndPdf_ViewUsesPreference_RegardlessOfFileDates(bool interactive, string extension)
    {
        using var root = new TempRoot();
        var pdf = Touch(root.Path, "инструкция.pdf", new DateTime(2026, 1, 1));
        var html = Touch(root.Path, "ПЖ SMH5 4.36.Х — инструкция" + extension, new DateTime(2026, 2, 1));
        var doc = InstructionDocResolver.Resolve(pdf, root.Path);

        Assert.Equal(interactive ? html : pdf, doc.PathForViewing(interactive));
        File.SetLastWriteTimeUtc(pdf, new DateTime(2026, 3, 1));
        doc = InstructionDocResolver.Resolve(pdf, root.Path);
        Assert.Equal(interactive ? html : pdf, doc.PathForViewing(interactive));
        Assert.Equal(pdf, doc.Pdf); // отдельный путь «для печати (PDF)» остаётся PDF
        Assert.True(doc.CanPrint);
        Assert.True(doc.HasAny);
    }

    [Theory]
    [InlineData(false, ".pdf")]
    [InlineData(true, ".pdf")]
    [InlineData(false, ".HTML")]
    [InlineData(true, ".HTML")]
    [InlineData(true, ".htm")]
    public void SingleFormat_RemainsAvailable(bool interactive, string extension)
    {
        using var root = new TempRoot();
        var file = Touch(root.Path, "ПЖ SMH5 4.36.Х — инструкция" + extension);
        var doc = InstructionDocResolver.Resolve(null, root.Path);
        Assert.Equal(file, doc.PathForViewing(interactive));
        Assert.True(doc.HasAny);
        Assert.Equal(extension == ".pdf", doc.CanPrint);
        Assert.True(InstructionStub.HasRealInstruction(root.Path));
        Assert.True(InstructionStub.DocumentExists(root.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Stub_IsNotAnInstruction_AndRealHtmlWins(bool stamped)
    {
        using var root = new TempRoot();
        var stub = Touch(root.Path, stamped ? "инструкция_4.36.pdf" : InstructionStub.GenericFileName);
        if (stamped) File.WriteAllText(stub, "%PDF\n" + InstructionStub.Marker);
        var doc = InstructionDocResolver.Resolve(stub, root.Path);
        Assert.Null(doc.PathForViewing(true));
        Assert.False(doc.HasAny);
        Assert.False(doc.CanPrint);
        Assert.False(InstructionStub.HasRealInstruction(root.Path));
        Assert.False(InstructionStub.DocumentExists(root.Path));

        var html = Touch(root.Path, "ПЖ SMH5 4.36.Х — инструкция.HTML", new DateTime(2020, 1, 1));
        doc = InstructionDocResolver.Resolve(stub, root.Path);
        Assert.Equal(html, doc.PathForViewing(true));
        Assert.True(doc.HasAny);
        Assert.Null(doc.Pdf);
        Assert.False(doc.CanPrint);
        Assert.True(InstructionStub.HasRealInstruction(root.Path));
    }

    [Fact]
    public void ArchivedHtml_DoesNotOverrideCurrentPdf()
    {
        using var root = new TempRoot();
        var pdf = Touch(root.Path, "инструкция.pdf", new DateTime(2020, 1, 1));
        Touch(root.Path, Path.Combine(InstructionStorage.PreviousFolderName, "прежняя.HTML"));
        var doc = InstructionDocResolver.Resolve(pdf, root.Path);
        Assert.Null(doc.Html);
        Assert.Equal(pdf, doc.PathForViewing(true));
    }

    [Fact]
    public void WithoutHtml_DisabledPreferenceKeepsLegacyNewestSelection()
    {
        using var root = new TempRoot();
        var pdf = Touch(root.Path, "инструкция.pdf", new DateTime(2020, 1, 1));
        var docx = Touch(root.Path, "инструкция.docx");
        var doc = InstructionDocResolver.Resolve(pdf, root.Path);
        Assert.Equal(docx, doc.PathForViewing(false));
        Assert.Equal(DocFileResolver.Resolve(pdf, root.Path), doc.PathForViewing(false));
        Assert.Equal(pdf, doc.PathForViewing(true)); // включённый формат без HTML возвращается к PDF
    }

    [Fact]
    public void DisabledPreference_KeepsLegacySearchScope()
    {
        using var root = new TempRoot();
        var pdf = Touch(root.Path, "инструкция.pdf", new DateTime(2020, 1, 1));
        Touch(root.Path, Path.Combine(InstructionStorage.PreviousFolderName, "исходник.docx"));
        var doc = InstructionDocResolver.Resolve(pdf, root.Path, excludeSubfolder: null);
        Assert.Equal(DocFileResolver.Resolve(pdf, root.Path), doc.PathForViewing(false));
    }
}
