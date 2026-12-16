namespace AntarusPoFinder.Core.Services;

public enum InstructionLinkFormat { Pdf, Interactive }

/// <summary>Один выбранный адрес для QR, копирования и проверки хостинга.
/// Старую PDF-ссылку и её ledger вызывающий получает прежним способом.</summary>
public sealed record InstructionLabelLink(string Content, string? DocumentPath, string? Warning)
{
    public string CopyContent => Content;

    public static InstructionLabelLink Select(InstructionLinkFormat format, string pdfContent,
        string? pdfPath, S3Settings settings, string diskRoot, StubLayoutSet? layouts = null)
    {
        if (format != InstructionLinkFormat.Interactive) return new(pdfContent, pdfPath, null);
        var files = InstructionHtmlPolicy.Companions(pdfPath, diskRoot);
        string? refusal = null;
        if (files.Length == 1 && InstructionPublisher.PlannedUrl(settings, files[0], diskRoot) is { } url)
        {
            try
            {
                if (InstructionHtmlPolicy.HasReparsePoint(files[0], diskRoot))
                    refusal = "HTML находится за символической ссылкой или недоступен";
                else if (settings.HardSizeLimit && new FileInfo(files[0]).Length > settings.MaxFileBytes)
                    refusal = "HTML больше разрешённого предела и не может быть выложен";
                else
                {
                    var bytes = File.ReadAllBytes(files[0]);
                    if (InstructionHtmlPolicy.IsAllowed(bytes, out var reason))
                    {
                        var html = System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
                        html = InstructionHtmlServiceNote.Append(html, layouts ?? StubLayoutSet.Default,
                            InstructionNaming.VersionFromFileName(files[0]));
                        html = InstructionHtmlServiceNote.RestrictResources(html);
                        if (!settings.HardSizeLimit || System.Text.Encoding.UTF8.GetByteCount(html) <= settings.MaxFileBytes)
                            return new(url, files[0], null);
                        refusal = "HTML с блоком сервиса больше разрешённого предела и не может быть выложен";
                    }
                    else refusal = reason;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.RegularExpressions.RegexMatchTimeoutException)
            { refusal = "HTML не удалось прочитать или проверить"; }
        }
        var why = files.Length switch
        {
            0 => "Интерактивная инструкция (HTML) рядом с PDF не найдена",
            > 1 => "Рядом с PDF найдено несколько HTML — выбрать инструкцию однозначно нельзя",
            _ => "Адрес интерактивной инструкции не настроен",
        };
        return new(pdfContent, pdfPath, (refusal ?? why) + ". На наклейке будет старая ссылка на PDF.");
    }
}
