using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace AntarusPoFinder.Core.Services;

/// <summary>Разметка интерактивной инструкции: модель документа и сборщик самодостаточной страницы.
///
/// Скелет повторяет страницу, которую собрала лаборатория («ПЖ 4.36.4 — интерактивная инструкция
/// Амперус Лаб»): шапка с кнопкой печати, липкая навигация по разделам, разделы карточками, таблицы
/// с живым фильтром и счётчиком, подвал со ссылкой «наверх» и отпечатком исходника, один &lt;style&gt;
/// и один &lt;script&gt;, никаких внешних ресурсов.
///
/// Всё, что собирается здесь, ОБЯЗАНО проходить <see cref="InstructionHtmlPolicy.IsAllowed"/> —
/// иначе страницу нельзя выложить, и смысла в ней нет. Отсюда правила, которые легко нарушить
/// по невнимательности:
/// <list type="bullet">
/// <item><description>никаких адресов в src/href, кроме «#якорь» и data: картинок;</description></item>
/// <item><description>в CSS нет url(), в скрипте нет fetch/location/eval/Function и нет «//»
/// (проверка ищет их и в комментариях);</description></item>
/// <item><description>текст документа экранируется, но проверка сама раскодирует сущности обратно,
/// поэтому «&lt;» из текста может склеиться со следующим настоящим тегом в мнимый тег и утащить
/// туда «http://» из того же абзаца. Такой текст обезвреживается в <see cref="Text"/>.</description></item>
/// </list></summary>
public static class InstructionPage
{
    public enum BlockKind { Paragraph, Subheading, List, Table, Note }

    public sealed class Table
    {
        public List<string> Headers { get; } = new();
        public List<List<string>> Rows { get; } = new();
        public int ColumnCount => Math.Max(Headers.Count, Rows.Count == 0 ? 0 : Rows.Max(r => r.Count));
    }

    public sealed class Block
    {
        public BlockKind Kind { get; init; }
        public string Text { get; init; } = "";
        public List<string> Items { get; init; } = new();
        public Table? Grid { get; init; }
        /// <summary>Картинка из документа: data:-строка целиком, уже с префиксом. Пусто — не картинка.</summary>
        public string Image { get; init; } = "";
        public string ImageAlt { get; init; } = "";
    }

    public sealed class Section
    {
        public string Id { get; set; } = "";
        public string Heading { get; set; } = "";
        public List<Block> Blocks { get; } = new();
    }

    public sealed class Document
    {
        public string Title { get; set; } = "";
        public string Subtitle { get; set; } = "";
        public string Version { get; set; } = "";
        public string SourceName { get; set; } = "";
        public string SourceHash { get; set; } = "";
        public string Tool { get; set; } = "";
        /// <summary>Предупреждение в жёлтой плашке над разделами. Пусто — плашки нет.</summary>
        public string Notice { get; set; } = "";
        /// <summary>Исходный документ, вложенный ссылкой «скачать»: полная data:-строка.</summary>
        public string Attachment { get; set; } = "";
        public string AttachmentName { get; set; } = "";
        public List<Section> Sections { get; } = new();
    }

    /// <summary>Начиная со скольких строк таблица получает поле поиска. Меньше — фильтр только
    /// мешает: глазами быстрее.</summary>
    public const int FilterFromRows = 12;

    public static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>Якорь раздела: только ASCII, потому что «#раздел» в ссылке пришлось бы кодировать
    /// процентами, и проверка самодостаточности увидела бы в нём непонятный адрес.</summary>
    public static string Anchor(string heading, int ordinal)
    {
        var sb = new StringBuilder();
        foreach (var ch in heading.ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (Translit.TryGetValue(ch, out var latin)) sb.Append(latin);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
            if (sb.Length >= 28) break;
        }
        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "r" + ordinal : slug + "-" + ordinal;
    }

    private static readonly Dictionary<char, string> Translit = BuildTranslit();

    private static Dictionary<char, string> BuildTranslit()
    {
        const string cyr = "абвгдежзийклмнопрстуфхцчшщъыьэюяё";
        var latin = new[] { "a", "b", "v", "g", "d", "e", "zh", "z", "i", "j", "k", "l", "m", "n", "o", "p",
            "r", "s", "t", "u", "f", "h", "c", "ch", "sh", "sch", "", "y", "", "e", "yu", "ya", "e" };
        var map = new Dictionary<char, string>();
        for (var i = 0; i < cyr.Length; i++) map[cyr[i]] = latin[i];
        return map;
    }

    /// <summary>Экранирование текста документа. Кроме обычного HtmlEncode обезвреживается пара
    /// «&lt;» + «//» в одном абзаце: проверка самодостаточности раскодирует сущности обратно и
    /// читает получившееся как тег, внутри которого вдруг оказывается сетевой адрес. Сам адрес
    /// остаётся читаемым — между косыми встаёт нулевой пробел.</summary>
    public static string Text(string? value)
    {
        var raw = value ?? "";
        if (raw.Contains('<'))
        {
            raw = System.Text.RegularExpressions.Regex.Replace(raw, @"\b(https?|file|ftp|wss?):",
                "$1:\u200b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            raw = raw.Replace("//", "/\u200b/");
        }
        return WebUtility.HtmlEncode(raw);
    }

    public static string Build(Document doc)
    {
        var sb = new StringBuilder();
        sb.Append("<!doctype html>\n<html lang=\"ru\"><head>\n");
        sb.Append("<meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">\n");
        sb.Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; script-src 'unsafe-inline'; ");
        sb.Append("style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'\">\n");
        sb.Append("<title>").Append(Text(doc.Title)).Append("</title>\n<style>\n").Append(Css).Append("</style>\n</head>\n");
        sb.Append("<body id=\"top\"><header><div>\n");
        sb.Append("<div class=\"top\"><b>Antarus</b>");
        if (doc.SourceHash.Length > 0) sb.Append("<span>Исходник ").Append(Text(doc.SourceHash[..Math.Min(12, doc.SourceHash.Length)])).Append("</span>");
        sb.Append("<button id=\"print\" type=\"button\" title=\"Открыть окно печати\">Печать / сохранить PDF</button></div>\n");
        sb.Append("<h1>").Append(Text(doc.Title)).Append("</h1>");
        if (doc.Subtitle.Length > 0) sb.Append("<p>").Append(Text(doc.Subtitle)).Append("</p>");
        var small = string.Join(" \u00b7 ", new[] { doc.Tool, doc.Version.Length > 0 ? "версия " + doc.Version : "" }
            .Where(s => s.Length > 0));
        if (small.Length > 0) sb.Append("<small>").Append(Text(small)).Append("</small>");
        sb.Append("\n</div></header>\n");

        if (doc.Sections.Count > 0)
        {
            sb.Append("<nav aria-label=\"Разделы\"><div class=\"nav\">");
            foreach (var s in doc.Sections)
                sb.Append("<a href=\"#").Append(s.Id).Append("\">").Append(Text(s.Heading)).Append("</a>");
            sb.Append("</div></nav>\n");
        }

        sb.Append("<main>");
        if (doc.Notice.Length > 0) sb.Append("<aside>").Append(Text(doc.Notice)).Append("</aside>");
        sb.Append("<noscript>Поиск по таблицам не работает без скриптов. Печать — Ctrl+P.</noscript>\n");

        var table = 0;
        foreach (var s in doc.Sections)
        {
            sb.Append("<section id=\"").Append(s.Id).Append("\"><h2>").Append(Text(s.Heading)).Append("</h2>\n");
            foreach (var b in s.Blocks) Append(sb, b, ref table);
            sb.Append("</section>\n");
        }
        sb.Append("</main>\n<footer><a href=\"#top\">Наверх \u2191</a>");
        var foot = new List<string>();
        if (doc.SourceName.Length > 0) foot.Add("Исходный документ: " + doc.SourceName);
        if (doc.SourceHash.Length > 0) foot.Add("SHA-256 " + doc.SourceHash);
        sb.Append(Text(string.Join(" \u00b7 ", foot)));
        if (doc.Attachment.Length > 0)
            sb.Append("<p><a class=\"dl\" download=\"").Append(Text(doc.AttachmentName)).Append("\" href=\"")
              .Append(doc.Attachment).Append("\">Скачать исходный PDF</a></p>");
        sb.Append("</footer>\n<script>\n").Append(Script).Append("</script></body></html>\n");
        return sb.ToString();
    }

    private static void Append(StringBuilder sb, Block b, ref int table)
    {
        switch (b.Kind)
        {
            case BlockKind.Subheading:
                sb.Append("<h3>").Append(Text(b.Text)).Append("</h3>\n");
                break;
            case BlockKind.Note:
                sb.Append("<aside>").Append(Text(b.Text)).Append("</aside>\n");
                break;
            case BlockKind.List:
                sb.Append("<ul>");
                foreach (var item in b.Items) sb.Append("<li>").Append(Text(item)).Append("</li>");
                sb.Append("</ul>\n");
                break;
            case BlockKind.Table when b.Grid is { } grid:
                AppendTable(sb, grid, ++table);
                break;
            default:
                if (b.Image.Length > 0)
                {
                    sb.Append("<p class=\"shot\"><img src=\"").Append(b.Image).Append("\" alt=\"")
                      .Append(Text(b.ImageAlt.Length > 0 ? b.ImageAlt : "Иллюстрация из инструкции")).Append("\"></p>\n");
                    break;
                }
                if (b.Text.Length > 0) sb.Append("<p>").Append(Text(b.Text)).Append("</p>\n");
                break;
        }
    }

    private static void AppendTable(StringBuilder sb, Table grid, int ordinal)
    {
        var id = "t" + ordinal;
        if (grid.Rows.Count >= FilterFromRows)
            sb.Append("<div class=\"tools\"><label>Поиск <input type=\"search\" data-table=\"").Append(id)
              .Append("\" placeholder=\"слово или число\" autocomplete=\"off\"></label><output aria-live=\"polite\">")
              .Append(grid.Rows.Count).Append(" из ").Append(grid.Rows.Count)
              .Append("</output><button type=\"button\" class=\"clear\">Очистить</button></div>\n");
        sb.Append("<div class=\"scroll\"><table id=\"").Append(id).Append("\">");
        if (grid.Headers.Count > 0)
        {
            sb.Append("<thead><tr>");
            foreach (var h in grid.Headers) sb.Append("<th scope=\"col\">").Append(Text(h)).Append("</th>");
            sb.Append("</tr></thead>");
        }
        sb.Append("<tbody>");
        var columns = grid.ColumnCount;
        foreach (var row in grid.Rows)
        {
            sb.Append("<tr>");
            for (var i = 0; i < columns; i++) sb.Append("<td>").Append(Text(i < row.Count ? row[i] : "")).Append("</td>");
            sb.Append("</tr>");
        }
        sb.Append("</tbody></table></div>\n");
    }

    // Ни одного url() и ни одной пары косых: и то и другое проверка самодостаточности читает как
    // попытку подгрузить ресурс. Блок печати — не украшение: инструкцию у шкафа печатают.
    private const string Css = """
        *{box-sizing:border-box}html{scroll-padding-top:74px}
        body{margin:0;background:#f1f5f7;color:#152f40;font:16px/1.53 "Segoe UI",Arial,sans-serif}
        header{background:#103344;color:white}header>div,main,footer,.nav{width:min(1190px,94%);margin:auto}
        header>div{padding:26px 0 22px}
        .top{display:flex;align-items:center;gap:12px;flex-wrap:wrap;font-size:14px;color:#cbe1ea}
        .top b{color:#71e2cb;letter-spacing:.07em;margin-right:auto}
        button{background:#086f62;cursor:pointer;color:#fff;border:0;border-radius:6px;padding:10px 15px;font:600 14px "Segoe UI",Arial}
        header button{background:#85ebcd;color:#103344}button:hover{filter:brightness(.92)}
        h1{font-size:clamp(23px,3vw,34px);line-height:1.2;letter-spacing:-.02em;margin:19px 0 8px}
        header p{margin:4px 0;color:#d9e8ef}header small{color:#bbcfd8}
        nav{background:white;border-bottom:1px solid #d6e1e6;position:sticky;top:0;z-index:2}
        .nav{display:flex;gap:24px;overflow-x:auto;padding:14px 0;white-space:nowrap}
        a{font-weight:600;color:#046d60;text-decoration:none}a:hover{text-decoration:underline}
        section,aside{background:white;border:1px solid #dbe5e8;border-radius:11px;padding:24px 28px;margin:20px auto}
        aside{background:#fff8e9;border-color:#ecd8ac;color:#704d17;padding:12px 20px;white-space:pre-line}
        h2{font-size:23px;margin:0 0 14px;letter-spacing:-.01em}
        h3{font-size:17px;margin:19px 0 5px;color:#006653}
        p{margin:6px 0 12px;max-width:98ch}li{margin:6px 0}
        .shot{max-width:none}.shot img{max-width:100%;height:auto;border:1px solid #dbe5e8;border-radius:6px}
        .scroll{overflow:auto;max-height:70vh}
        table{width:100%;border-spacing:0;font:14px/1.38 "Segoe UI",Arial;text-align:left}
        th,td{border-bottom:1px solid #dce5e9;padding:9px 11px;vertical-align:top}
        th{position:sticky;top:0;background:#e2eef2;z-index:1;color:#274859}
        tr:nth-child(even){background:#f5f8fa}tbody tr:hover{background:#e2faf3}
        td{overflow-wrap:anywhere;white-space:pre-line}
        .tools{display:flex;align-items:center;gap:16px;flex-wrap:wrap;margin:20px 0 13px;font-size:14px}
        .tools label{display:flex;gap:8px;align-items:center}.tools output{margin-left:auto;font-weight:600}
        input{padding:9px;border:1px solid #9aafba;border-radius:5px;font:inherit;background:white;width:min(50vw,330px)}
        footer{padding:7px 0 32px;color:#4e6673;font-size:13px;overflow-wrap:anywhere}
        footer a{float:right}footer a.dl{float:none}noscript{display:block;padding:10px}
        @media(max-width:700px){section{padding:16px}.nav{gap:17px}td,th{padding:8px 6px}.top span{display:none}
        .tools{gap:8px}.tools output{margin-left:0}footer a{float:none;display:block}}
        @page{size:A4;margin:12mm 12mm 15mm}
        @media print{html,body{background:white;color:black;font:10.5pt/1.25 Arial;scroll-padding:0}
        button,nav,.tools,footer a,noscript,.top b{display:none!important}
        header,header p,header small,aside,h3,footer{background:white;color:#162f3d}
        header>div,main,footer{width:100%;padding:0}section,aside{padding:0;border:none;margin:10pt 0}
        h1{font-size:18pt;margin:5pt 0}h2{font-size:15pt;margin:8pt 0}h3{font-size:12pt}
        h1,h2,h3{break-after:avoid}.scroll{overflow:visible;max-height:none}
        table{font:9pt/1.22 Arial}th,td{padding:4pt;border:0.6pt solid #c9d3d9}
        th{position:static;background:#e5edf0}thead{display:table-header-group}tr{break-inside:avoid}}
        """;

    // Ровно то, что умеет скрипт лабораторной страницы: кнопка печати и живой фильтр таблицы со
    // счётчиком «сколько из скольких». Ничего сетевого здесь быть не может — да и проверка
    // самодостаточности не пропустит.
    private const string Script = """
        document.getElementById('print').addEventListener('click',()=>window.print());
        for(const box of document.querySelectorAll('.tools')){
         const input=box.querySelector('input'), grid=document.getElementById(input.dataset.table);
         const rows=Array.from(grid.tBodies[0].rows,row=>({row,text:Array.from(row.cells,c=>c.textContent.toLowerCase()).join(' ')}));
         function filter(){
          let count=0;const terms=input.value.toLowerCase().trim().split(/\s+/);
          for(const entry of rows){
           entry.row.hidden=terms.some(s=>!entry.text.includes(s));
           if(!entry.row.hidden)count++;
          }
          box.querySelector('output').textContent=count+' из '+rows.length;
         }
         input.addEventListener('input',filter);
         box.querySelector('button').addEventListener('click',()=>{input.value='';filter();input.focus()});
        }
        """;
}
