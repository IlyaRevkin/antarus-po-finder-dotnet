using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

/// <summary>Отдельный допуск самодостаточного HTML инструкции. PDF-политика не меняется.</summary>
public static class InstructionHtmlPolicy
{
    public const string ContentType = "text/html; charset=utf-8";
    public static bool IsHtml(string path) => Path.GetExtension(path).Equals(".html", StringComparison.OrdinalIgnoreCase)
        || Path.GetExtension(path).Equals(".htm", StringComparison.OrdinalIgnoreCase);

    // Документ в слоте «Инструкция» — либо своей папки версии, либо ОБЩЕЙ папки линейки рядом с
    // папкой контроллера. Вторая здесь не из снисходительности: у линейки инструкция обычно одна,
    // версии без собственной читают именно её (VersionLayout.SlotBestReadFolder), и PDF оттуда
    // выкладывается давно. Пока допуск требовал непременно папку версии, интерактивную инструкцию
    // линейки нельзя было выложить вовсе — QR у всех версий, кроме одной, вёл на PDF.
    // Архивы, конфиг, тикеты и произвольная папка с именем «Инструкция» допуском по-прежнему
    // не становятся: путь обязан лежать в дереве «ПО» и упираться в слот не глубже версии.
    public static bool IsInstructionPath(string path, string diskRoot)
    {
        try
        {
            if (!IsHtml(path) || LabelLinkBuilder.RelativeTo(diskRoot, path) is not { } relative) return false;
            var parts = relative.Replace('\\', '/').Split('/');
            if (parts.Length < 5 || !parts[0].Equals(HierarchyService.FolderPo, StringComparison.OrdinalIgnoreCase)) return false;
            // Предпоследний сегмент обязан быть именно слотом «Инструкция»: файл лежит в нём
            // непосредственно, без вложенных папок вроде «Прежние редакции».
            if (!parts[^2].Equals(HierarchyFolders.Instructions, StringComparison.OrdinalIgnoreCase)) return false;
            var folder = Path.GetDirectoryName(Path.GetFullPath(path));
            var owner = Path.GetDirectoryName(folder);
            if (owner is null) return false;
            // Папка версии — прежнее правило. Иначе это общая папка линейки: между «ПО» и слотом
            // остаются группа/подтип/контроллер, то есть два или три сегмента, и не больше.
            // В ОПЦ папка шкафа заменяет номер версии только на штатной глубине
            // ПО / тип / [подтип /] контроллер / ОПЦ / шкаф / Инструкция / файл.
            var inOpc = parts.Length is 7 or 8
                && parts[^4].Equals(HierarchyFolders.Opc, StringComparison.OrdinalIgnoreCase);
            if (inOpc || FwVersionNumber.Parse(Path.GetFileName(owner)) is not null)
                return string.Equals(folder, VersionLayout.SlotFolder(owner, HierarchyFolders.Instructions), StringComparison.OrdinalIgnoreCase);
            return parts.Length is 5 or 6;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or NotSupportedException) { return false; }
    }

    public static bool HasReparsePoint(string path, string diskRoot)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(diskRoot));
            for (var entry = Path.GetFullPath(path); !string.Equals(entry, root, StringComparison.OrdinalIgnoreCase);
                 entry = Path.GetDirectoryName(entry) ?? throw new IOException("HTML вне разрешённой зоны"))
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) return true;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }

    public static string[] Companions(string? pdf, string diskRoot)
    {
        if (string.IsNullOrWhiteSpace(pdf)) return Array.Empty<string>();
        try
        {
            var folder = Directory.Exists(pdf) ? pdf : Path.GetDirectoryName(pdf);
            if (folder is null || !Directory.Exists(folder)) return Array.Empty<string>();
            return Directory.GetFiles(folder).Where(p => IsInstructionPath(p, diskRoot))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return Array.Empty<string>(); }
    }

    /// <summary>Проверяется именно отправляемый снимок байтов, без гонки между проверкой и чтением.
    /// UTF-8 обязателен: именно эта кодировка объявляется в HTTP.</summary>
    public static bool IsAllowed(byte[] bytes, out string reason)
    {
        try { return Check(bytes, out reason); }
        catch (RegexMatchTimeoutException)
        { reason = "HTML слишком сложный для проверки самодостаточности"; return false; }
    }

    private static bool Check(byte[] bytes, out string reason)
    {
        reason = "";
        string html;
        try { html = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { reason = "HTML должен быть в кодировке UTF-8"; return false; }
        if (!Match(html, @"<html(?:\s|>)") || !Match(html, @"</html\s*>"))
        { reason = "файл не является полным HTML-документом"; return false; }

        // Нормализация сущностей и JS/CSS escape-последовательностей закрывает замаскированные
        // http&#58;, h\u0074tp, CSS \68 ttps. Сканирование намеренно консервативное:
        // подозрительный текст в комментарии тоже требует исправления в генераторе.
        var normalized = WebUtility.HtmlDecode(html);
        // Не ищем слова JavaScript и // внутри мегабайт base64 растров/шрифтов.
        normalized = Regex.Replace(normalized,
            @"data:(image/(?:png|jpeg|gif|webp|avif)|font/(?:woff2?|ttf|otf)|application/(?:font-woff|x-font-ttf)|audio/(?:mpeg|wav|ogg)|video/(?:mp4|webm));base64,[a-z0-9+/=\r\n]+",
            "data:$1;base64,AA==", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
        normalized = Regex.Replace(normalized, @"\\u\{([0-9a-f]{1,6})\}|\\u([0-9a-f]{4})|\\x([0-9a-f]{2})|\\([0-9a-f]{1,6})\s?", m =>
        {
            var hex = m.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value;
            var value = Convert.ToInt32(hex, 16);
            return value <= 0x10ffff && value is not (>= 0xd800 and <= 0xdfff) ? char.ConvertFromUtf32(value) : "";
        }, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));

        // Любые внешние адреса, включая CSS, SVG, srcset, JS-строки и meta refresh.
        // XML namespace сам по себе ничего не загружает.
        normalized = Regex.Replace(normalized, "xmlns(?::[\\w-]+)?\\s*=\\s*([\"'])http://www\\.w3\\.org/[^\"']*\\1", "", RegexOptions.IgnoreCase);
        // Обычный текст (в том числе контакты сервиса) не является загрузкой ресурса.
        var active = string.Join("\n", Regex.Matches(normalized,
            @"<script\b[^>]*>[\s\S]*?</script\s*>|<style\b[^>]*>[\s\S]*?</style\s*>|<[^>]*>",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5)).Select(m => m.Value));
        if (Match(active, @"(?:https?|file|ftp|wss?):\s*[/\\]|(?:[""'=(:\s])//[\w\[]"))
        { reason = "HTML содержит внешнюю ссылку или ресурс (http/https, //, file или другой сетевой адрес)"; return false; }
        // Не только абсолютные адреса: относительный ресурс тоже нарушает самодостаточность.
        // Ищем атрибуты ТОЛЬКО внутри тегов. Тело <script> и <style> отсюда вырезано: иначе
        // обычное присваивание в скрипте (im.src=doc.images[n]) читается как атрибут с
        // относительным адресом, и самодостаточный документ отбраковывается ни за что.
        // Сами скрипты и стили при этом проверяются отдельно — чуть ниже и чуть выше.
        // Незакрытый <script> съедает остаток документа и в браузере — значит, разметки там уже нет.
        var markup = Regex.Replace(normalized, @"(<(script|style)\b[^>]*>)[\s\S]*?(?:</\2\s*>|\z)", "$1",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
        foreach (Match tag in Regex.Matches(markup, "<[^>]*>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5)))
        {
            var download = Match(tag.Value, @"\sdownload(?:\s|=|>|\z)");
            foreach (Match attribute in Regex.Matches(tag.Value,
                         "\\b(?:src|href|xlink:href|poster|background|action|formaction|data)\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s>]+))", RegexOptions.IgnoreCase))
            {
                var value = attribute.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value.Trim();
                if (value.Length == 0 || value.StartsWith('#') || IsPassiveData(value)) continue;
                if (download && IsAttachedPdf(value, ref reason))
                {
                    if (reason.Length > 0) return false;
                    continue;
                }
                reason = "HTML содержит внешний или относительный ресурс в src/href/action (разрешены только #якоря и встроенные data-ресурсы)";
                return false;
            }
        }
        if (Match(normalized, @"\b(?:srcset|srcdoc|ping)\s*=|<\s*(?:base|iframe|frame|object|embed|applet)\b|http-equiv\s*=\s*['""]?refresh\b|@import\b"))
        { reason = "HTML содержит подгрузку другого документа, перенаправление или импорт ресурсов"; return false; }
        foreach (Match url in Regex.Matches(normalized, @"\burl\s*\(\s*['""]?([^)'""]+)", RegexOptions.IgnoreCase))
            if (!IsPassiveData(url.Groups[1].Value.Trim())
                && !url.Groups[1].Value.Trim().StartsWith('#'))
            { reason = "HTML содержит внешний или относительный CSS-ресурс"; return false; }
        var scripts = string.Join("\n", Regex.Matches(normalized,
            @"<script\b[^>]*>[\s\S]*?(?:</script\s*>|$)|\bon[a-z]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5)).Select(m => m.Value));
        // Конструктор Function пишется с большой буквы, и отличать его от ключевого слова function
        // обязательно: с игнором регистра под запрет попадала вообще любая объявленная функция,
        // то есть любой скрипт, а значит и весь живой документ целиком.
        if (Match(scripts, @"\b(?:fetch|XMLHttpRequest|WebSocket|EventSource|WebTransport|RTCPeerConnection|sendBeacon|importScripts|Worker|SharedWorker|serviceWorker|import|eval|atob)\b|\blocation\s*(?:[.=\[]|\b)|\bwindow\s*\.\s*open\b")
            || Regex.IsMatch(scripts, @"\bFunction\s*\(|\bnew\s+Function\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5)))
        { reason = "HTML содержит сетевой API, навигацию или динамическую загрузку JavaScript"; return false; }
        return true;
    }

    private static bool Match(string text, string pattern) => Regex.IsMatch(text, pattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    /// <summary>Исходный PDF, вложенный в страницу ссылкой «скачать». Это не ресурс, который
    /// страница подгружает сама: без атрибута download браузер такую ссылку верхнего уровня просто
    /// не открывает. Содержимое при этом проходит ровно ту же проверку, что и PDF, выкладываемый
    /// отдельно, — разбирается ли он и нет ли внутри вложенных файлов.</summary>
    /// <returns>true, если значение вообще является вложенным PDF; причина заполняется, только
    /// если этот PDF проверку не прошёл.</returns>
    private static bool IsAttachedPdf(string value, ref string reason)
    {
        if (!Match(value, @"\Adata:application/pdf;base64,[a-z0-9+/=\s]+\z")) return false;
        try
        {
            var payload = value[(value.IndexOf(",", StringComparison.Ordinal) + 1)..];
            if (InstructionPdfPolicy.IsAllowed(Convert.FromBase64String(payload))) return true;
        }
        catch (FormatException) { }
        reason = "вложенный в HTML исходный PDF не разбирается или содержит вложенные файлы";
        return true;
    }

    // Активные документы и скрипты в data: тоже могли бы скрывать сетевые подгрузки.
    private static bool IsPassiveData(string value) => Match(value,
        @"\Adata:(?:image/(?:png|jpeg|gif|webp|avif)|font/(?:woff2?|ttf|otf)|application/(?:font-woff|x-font-ttf)|audio/(?:mpeg|wav|ogg)|video/(?:mp4|webm));base64,[a-z0-9+/=\s]+\z");
}
