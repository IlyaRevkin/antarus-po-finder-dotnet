using System.Net;
using System.Text.RegularExpressions;

namespace AntarusPoFinder.Core.Services;

/// <summary>Дополнение из того же макета и контактов, которыми рисуется PDF ServiceNote.</summary>
public static class InstructionHtmlServiceNote
{
    public const string Marker = "antarus-service-note-v1";

    public static string Append(string html, StubLayoutSet layouts, string? version)
    {
        if (Regex.IsMatch(html, "<section\\b[^>]*\\bid\\s*=\\s*[\"']" + Marker + "[\"']",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5))) return html;
        var sane = layouts.Sane();
        var layout = sane.For(StubKind.ServiceNote);
        string Text(string value) => WebUtility.HtmlEncode(layout.Fill(value, version, sane.Contacts));
        var block = $"""

            <section id="{Marker}" class="antarus-service-note" aria-label="Сервисная служба"
              style="display:block;position:static;max-width:52rem;margin:2rem auto;padding:1.25rem;border:1px solid #bbb;background:#fff;color:#222;font:16px/1.5 sans-serif;text-align:left;white-space:normal">
              <h2 class="antarus-service-title" style="font:600 1.4em/1.4 sans-serif;color:inherit;margin:0 0 .75rem">{Text(layout.Title)}</h2>
              <p class="antarus-service-hint" style="white-space:pre-wrap;color:inherit">{Text(layout.Hint)}</p>
              <p class="antarus-service-contacts" style="white-space:pre-wrap;color:inherit;font-weight:600">{Text(layout.Contacts)}</p>
              <p class="antarus-service-footer" style="white-space:pre-wrap;color:inherit">{Text(layout.Footer)}</p>
            </section>
            """;
        var end = Regex.Matches(html, @"</body\s*>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
        return end.Count == 0 ? html + block : html.Insert(end[^1].Index, block);
    }

    // Ограничение браузера дополняет статическую проверку: даже вычисленный JS-адрес
    // не разрешает fetch, внешние картинки, стили, шрифты, фреймы, формы или плагины.
    /// <summary>⚠️ blob: разрешён НАМЕРЕННО для картинок и медиа. Интерактивная инструкция рисует
    /// схемы на холсте и показывает их как картинку — такой адрес создаётся в самой странице уже во
    /// время показа, в разметке его нет, и статическая проверка его увидеть не может. Запретив blob:,
    /// мы получили бы документ, который проверку прошёл, выложился и сломался только на телефоне у
    /// шкафа. Сети это не открывает: blob живёт внутри самой страницы, наружу по нему не сходить, а
    /// connect-src, frame-src, worker-src и object-src остаются закрытыми.</summary>
    public static string RestrictResources(string html)
    {
        const string policy = "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; "
            + "script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:; font-src data:; "
            + "media-src data: blob:; connect-src 'none'; frame-src 'none'; worker-src 'none'; "
            + "object-src 'none'; base-uri 'none'; form-action 'none'\">";
        var head = Regex.Match(html, @"<head(?:\s[^>]*)?>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
        if (head.Success) return html.Insert(head.Index + head.Length, policy);
        var root = Regex.Match(html, @"<html(?:\s[^>]*)?>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
        return html.Insert(root.Index + root.Length, "<head>" + policy + "</head>");
    }
}
