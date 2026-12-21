using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security;
using System.Text;
using System.Xml;

namespace AntarusPoFinder.Core.Services;

/// <summary>Экспорт черновика в редактируемый Word; корпоративные шаблоны и автопубликация не применяются.</summary>
public static class InstructionDraftDocx
{
    public static void Write(Stream destination, InstructionDraft draft)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(draft);
        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        Put(zip, "[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>");
        Put(zip, "_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
        var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>");
        Paragraph(xml, "Черновик инструкции", true);
        Paragraph(xml, draft.Firmware, true);
        if (draft.CabinetDetails.Length > 0) Paragraph(xml, draft.CabinetDetails, true);
        foreach (var block in draft.Blocks)
        {
            Paragraph(xml, block.Title, true);
            foreach (var line in (block.Text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')) Paragraph(xml, line, false);
            if (block.Signals is { Count: > 0 })
            {
                xml.Append("<w:tbl><w:tblPr><w:tblW w:w=\"0\" w:type=\"auto\"/><w:tblBorders><w:top w:val=\"single\" w:sz=\"4\"/><w:left w:val=\"single\" w:sz=\"4\"/><w:bottom w:val=\"single\" w:sz=\"4\"/><w:right w:val=\"single\" w:sz=\"4\"/><w:insideH w:val=\"single\" w:sz=\"4\"/><w:insideV w:val=\"single\" w:sz=\"4\"/></w:tblBorders></w:tblPr><w:tblGrid><w:gridCol w:w=\"1800\"/><w:gridCol w:w=\"1800\"/><w:gridCol w:w=\"2200\"/><w:gridCol w:w=\"3200\"/></w:tblGrid>");
                TableRow(xml, "Устройство", "Канал", "Тип сигнала", "Назначение");
                foreach (var s in block.Signals) TableRow(xml, s.Device, s.Channel, s.Type, s.Name);
                xml.Append("</w:tbl>");
            }
            if (string.Equals(block.Title, "Титульный лист", StringComparison.OrdinalIgnoreCase))
                xml.Append("<w:p><w:r><w:br w:type=\"page\"/></w:r></w:p>");
        }
        xml.Append("<w:sectPr><w:pgSz w:w=\"11906\" w:h=\"16838\"/><w:pgMar w:top=\"1134\" w:right=\"850\" w:bottom=\"1134\" w:left=\"1134\"/></w:sectPr></w:body></w:document>");
        Put(zip, "word/document.xml", xml.ToString());
    }
    private static void TableRow(StringBuilder xml, params string[] cells)
    {
        xml.Append("<w:tr>");
        foreach (var cell in cells) { xml.Append("<w:tc><w:tcPr><w:tcW w:w=\"0\" w:type=\"auto\"/></w:tcPr>"); Paragraph(xml, cell, false); xml.Append("</w:tc>"); }
        xml.Append("</w:tr>");
    }
    private static void Paragraph(StringBuilder xml, string? value, bool bold)
    {
        var clean = new string((value ?? "").Where(XmlConvert.IsXmlChar).ToArray());
        xml.Append("<w:p><w:r>"); if (bold) xml.Append("<w:rPr><w:b/></w:rPr>");
        xml.Append("<w:t xml:space=\"preserve\">").Append(SecurityElement.Escape(clean)).Append("</w:t></w:r></w:p>");
    }
    private static void Put(ZipArchive zip, string name, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false)); writer.Write(content);
    }
}
