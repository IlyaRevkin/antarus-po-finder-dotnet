using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace AntarusPoFinder.Core.Services;

/// <summary>Публикация выбранного готового PDF только в test/new без замены объектов.</summary>
public static class InstructionSandboxPublish
{
    public static async Task<S3Client.Result> PublishPdfAsync(S3Settings settings, string attachedDocx, string pdfPath, S3Client? client = null)
    {
        if (Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX") != "1") return S3Client.Result.Fail("Доступно только в тестовом профиле.");
        var source = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SOURCE");
        if (string.IsNullOrWhiteSpace(source)) return S3Client.Result.Fail("Не задана локальная копия ПО.");
        var po = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var docx = Path.GetFullPath(attachedDocx);
        if (po.StartsWith(@"\\", StringComparison.Ordinal) || !docx.StartsWith(po + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(docx) || !docx.EndsWith(".docx", StringComparison.OrdinalIgnoreCase))
            return S3Client.Result.Fail("Прикреплённый DOCX находится вне локальной копии ПО.");
        var root = Path.GetDirectoryName(po);
        if (root is null) return S3Client.Result.Fail("Не определён корень тестового диска.");
        var relative = LabelLinkBuilder.RelativeTo(root, docx);
        if (relative is null) return S3Client.Result.Fail("Не определён адрес инструкции.");
        byte[] bytes;
        try
        {
            if (settings.HardSizeLimit && new FileInfo(pdfPath).Length > settings.MaxFileBytes) return S3Client.Result.Fail("PDF превышает допустимый размер хранилища.");
            bytes = await File.ReadAllBytesAsync(pdfPath).ConfigureAwait(false);
        }
        catch (Exception ex) { return S3Client.Result.Fail("Не удалось прочитать PDF: " + ex.Message); }
        if (bytes.Length < 5 || Encoding.ASCII.GetString(bytes, 0, 5) != "%PDF-") return S3Client.Result.Fail("Выбранный файл не похож на PDF.");
        if (settings.HardSizeLimit && bytes.Length > settings.MaxFileBytes) return S3Client.Result.Fail("PDF превышает допустимый размер хранилища.");
        var key = settings.KeyFor(InstructionPublisher.AsPublishedName(relative));
        return await (client ?? new S3Client()).PutSandboxBytesIfAbsentAsync(settings, key, bytes, "application/pdf").ConfigureAwait(false);
    }
}
