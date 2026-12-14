using System;
using System.IO;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace AntarusPoFinder.Core.Services;

/// <summary>Пропускает на хостинг только разбираемый PDF без вложенных файлов.
/// Проверка формата не может установить назначение содержимого документа.</summary>
public static class InstructionPdfPolicy
{
    public static bool IsAllowed(byte[] bytes)
    {
        if (bytes is null || bytes.Length < 5 || !bytes.AsSpan(0, 5).SequenceEqual("%PDF-"u8)) return false;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return Check(stream);
        }
        catch (Exception) { return false; }
    }

    public static bool IsAllowedFile(string path)
    {
        try
        {
            if (!string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase)) return false;
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[5];
            if (stream.Read(header) != header.Length || !header.SequenceEqual("%PDF-"u8)) return false;
            stream.Position = 0;
            return Check(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
        catch (Exception) { return false; }
    }

    private static bool Check(Stream stream)
    {
        using var document = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
        if (document.PageCount == 0) return false;
        foreach (var obj in document.Internals.GetAllObjects())
        {
            if (obj is not PdfDictionary dict) continue;
            if (dict.Elements.ContainsKey("/EmbeddedFiles") || dict.Elements.ContainsKey("/EF") ||
                dict.Elements.ContainsKey("/AF") || dict.Elements.GetName("/Type") == "/EmbeddedFile" ||
                dict.Elements.GetName("/Subtype") == "/FileAttachment") return false;
        }
        return true;
    }
}
