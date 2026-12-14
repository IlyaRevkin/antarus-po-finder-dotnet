using System;
using System.IO;
using PdfSharp.Pdf;
using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

public class InstructionPdfPolicyTests
{
    private static byte[] ValidPdf()
    {
        using var document = new PdfDocument(); document.AddPage();
        using var stream = new MemoryStream(); document.Save(stream, false); return stream.ToArray();
    }

    [Fact]
    public void AllowsValidPdfButRejectsFirmwareAndFakePdfHeader()
    {
        Assert.True(InstructionPdfPolicy.IsAllowed(ValidPdf()));
        Assert.False(InstructionPdfPolicy.IsAllowed(new byte[] {1, 2, 3, 4}));
        Assert.False(InstructionPdfPolicy.IsAllowed("%PDF-psl-not-a-document"u8.ToArray()));
    }

    [Fact]
    public void RejectsPdfContainingEmbeddedFileReference()
    {
        using var document = new PdfDocument(); var page = document.AddPage();
        page.Elements["/EF"] = new PdfDictionary(document);
        using var stream = new MemoryStream(); document.Save(stream, false);
        Assert.False(InstructionPdfPolicy.IsAllowed(stream.ToArray()));
    }
}
