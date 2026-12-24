using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AntarusPoFinder.Core.Services;

/// <summary>Сборка интерактивной инструкции-читалки: один самодостаточный HTML, внутри которого
/// лежат страницы исходного PDF картинками и их текстовый слой для поиска.
///
/// Скелет повторяет страницу лаборатории «ПЖ SMH5 4.36.Х — инструкция»: в скрипте один объект
/// <c>doc</c> с тремя массивами (имена, тексты, картинки), слева поиск и список страниц, справа
/// лист с кнопками «назад/вперёд» и зумом, отдельный скрытый блок для печати и — если его описали
/// руками — макет панели с кликабельными зонами.
///
/// Здесь только то, что не требует ни PDF, ни картинок: разметка, нормализация поиска, выбор имени
/// страницы и разбор panel.json. Сам рендер страниц живёт в tools/InstructionHtml, чтобы нативная
/// библиотека pdfium не приехала в приложение, которое собирается одним файлом.
///
/// <b>Ловушка, на которой тут легко провалиться.</b> Проверка самодостаточности
/// (<see cref="InstructionHtmlPolicy"/>) читает тело &lt;script&gt; целиком и ищет в нём сетевые
/// адреса. Текстовый слой инструкции — это текст из чужого документа, и адрес сайта компании в нём
/// совершенно обычное дело. Поэтому всё, что уезжает в скрипт строками, проходит через
/// <see cref="JsString"/>: там же разрывается и «&lt;/», которое иначе закрыло бы скрипт раньше
/// времени. Экранировать сущностями бесполезно — проверка раскодирует их обратно.</summary>
public static class InstructionReaderPage
{
    public sealed class Page
    {
        public string Name { get; set; } = "";
        public string Text { get; set; } = "";
        /// <summary>Готовая строка «data:image/jpeg;base64,…».</summary>
        public string Image { get; set; } = "";
    }

    public sealed class Document
    {
        public string Title { get; set; } = "";
        public string Subtitle { get; set; } = "";
        public string Version { get; set; } = "";
        public string SourceName { get; set; } = "";
        public string SourceHash { get; set; } = "";
        public string Tool { get; set; } = "";

        /// <summary>Сам исходный PDF, вшитый в страницу для скачивания. Нужен человеку у шкафа без
        /// сети: он сможет отдать файл дальше — в почту, на флешку, в переписку. Плюс примерно
        /// треть к весу, поэтому это выбор, а не обязанность: пусто — ссылки просто нет.</summary>
        public byte[]? SourcePdf { get; set; }

        public List<Page> Pages { get; } = new();
        public PanelLayout? Panel { get; set; }
    }

    // ───────────────────────── макет панели (необязательный panel.json) ─────────────────────────

    /// <summary>Описание макета панели: что показывать и куда класть кликабельные зоны. Инструмент
    /// этого не угадывает — координаты и тексты карточек пишет человек, см. README.</summary>
    public sealed class PanelLayout
    {
        public string Title { get; set; } = "";
        /// <summary>Номер страницы PDF (с единицы), из скана которой вырезается дисплей.</summary>
        public int SourcePage { get; set; } = 1;
        /// <summary>Параметры выреза в процентах, как в CSS: ширина картинки, сдвиг влево и вверх.</summary>
        public double ImageWidthPercent { get; set; } = 100;
        public double ImageLeftPercent { get; set; }
        public double ImageTopPercent { get; set; }
        /// <summary>Отношение сторон окна дисплея (ширина/высота).</summary>
        public double AspectRatio { get; set; } = 279d / 168d;
        public string Brand { get; set; } = "";
        public List<PanelZone> Zones { get; set; } = new();
    }

    public sealed class PanelZone
    {
        /// <summary>Положение и размер зоны в процентах от окна дисплея.</summary>
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public string Label { get; set; } = "";
        /// <summary>Содержимое карточки справа.</summary>
        public string Kind { get; set; } = "";
        public string Title { get; set; } = "";
        public string Pins { get; set; } = "";
        public string Role { get; set; } = "";
        /// <summary>Страницы инструкции, на которые ведут кнопки карточки (с единицы).</summary>
        public List<int> Pages { get; set; } = new();
    }

    private static readonly JsonSerializerOptions PanelJson = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Разбор panel.json. Файла нет — это НОРМА, а не ошибка: страница тогда состоит из
    /// одной читалки и выглядит законченной. Возвращается null и пустая причина. Файл есть, но
    /// битый — null и причина: молча потерять описанный руками макет нельзя.</summary>
    public static PanelLayout? ReadPanel(string? path, out string problem)
    {
        problem = "";
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var layout = JsonSerializer.Deserialize<PanelLayout>(File.ReadAllText(path), PanelJson);
            if (layout is null) { problem = "panel.json пуст"; return null; }
            if (layout.Zones.Count == 0) { problem = "в panel.json нет ни одной зоны"; return null; }
            if (layout.SourcePage < 1) { problem = "в panel.json номер страницы-источника меньше единицы"; return null; }
            return layout;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        { problem = "panel.json не разбирается: " + ex.Message; return null; }
    }

    // ───────────────────────────────── имена и поиск ─────────────────────────────────

    /// <summary>Нормализация для поиска — ровно та же, что в скрипте страницы: нижний регистр,
    /// ё к е, пробелы схлопнуты. Дублируется здесь, чтобы её можно было проверить тестом, не
    /// запуская браузер.</summary>
    public static string Normalize(string? value)
    {
        var sb = new StringBuilder((value ?? "").Length);
        var space = false;
        foreach (var raw in (value ?? "").ToLowerInvariant())
        {
            var ch = raw == 'ё' ? 'е' : raw;
            if (char.IsWhiteSpace(ch)) { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>Имя страницы: сначала закладка PDF, которая начинается именно на этой странице,
    /// затем первая осмысленная строка текстового слоя, и только потом «Страница N». Последнее —
    /// не заглушка на безрыбье, а честный ответ для скана без текстового слоя вообще.</summary>
    public static string PickName(string? bookmark, string? pageText, int oneBasedNumber)
    {
        if (!string.IsNullOrWhiteSpace(bookmark)) return Shorten(bookmark);
        foreach (var line in (pageText ?? "").Split('\n'))
        {
            var candidate = line.Trim().Trim('.', '·', '—', '-', ' ');
            // Колонтитул «3», «стр. 4» и прочая нумерация именем раздела быть не может.
            if (candidate.Length < 3) continue;
            if (!candidate.Any(char.IsLetter)) continue;
            // «Сборка bdbc91c87143» — колонтитул с отпечатком, а не имя раздела. Именем раздела
            // длинная шестнадцатеричная каша не бывает никогда, а в колонтитулах встречается на
            // каждой первой странице сгенерированных документов.
            if (candidate.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Any(word => word.Length >= 8 && word.All(Uri.IsHexDigit))) continue;
            return Shorten(candidate);
        }
        return "Страница " + oneBasedNumber.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Применить готовый список имён страниц — по строке на страницу, пустая строка
    /// означает «оставь вычисленное». Нужен потому, что в наших инструкциях закладок нет вовсе, и
    /// имя берётся из первой строки страницы, то есть из шапки таблицы: список разделов из таких
    /// имён читать невозможно. Список составляет человек или агент, прочитавший текст страниц.
    ///
    /// Длиннее документа список быть не может: это всегда значит, что список и PDF разошлись, и
    /// молча разложить имена не по тем страницам хуже, чем отказаться.</summary>
    public static bool ApplyNames(IList<Page> pages, IReadOnlyList<string> names, out string problem)
    {
        problem = "";
        if (names.Count > pages.Count)
        {
            problem = $"В списке имён {names.Count} строк, а страниц {pages.Count}. "
                + "Похоже, список от другого документа: имена легли бы не на свои страницы.";
            return false;
        }
        for (var i = 0; i < names.Count; i++)
        {
            var name = (names[i] ?? "").Trim();
            if (name.Length > 0) pages[i].Name = Shorten(name);
        }
        return true;
    }

    /// <summary>Пометить страницы-продолжения. Таблица на двадцать листов даёт двадцать одинаковых
    /// имён подряд — список страниц из такого списка становится бесполезным, и единственное, что
    /// можно сделать честно (не придумывая смысл), — пронумеровать продолжение.</summary>
    public static void MarkContinuations(IList<Page> pages)
    {
        var run = 1;
        for (var i = 1; i < pages.Count; i++)
        {
            var previous = pages[i - 1].Name;
            var mark = run > 1 ? previous[..previous.LastIndexOf(" — продолжение", StringComparison.Ordinal)] : previous;
            if (!string.Equals(pages[i].Name, mark, StringComparison.Ordinal)) { run = 1; continue; }
            run++;
            pages[i].Name = mark + " — продолжение " + run.ToString(CultureInfo.InvariantCulture);
        }
    }

    private const int NameLimit = 64;

    private static string Shorten(string value)
    {
        var text = Normalize(value) is { Length: > 0 } ? value.Trim() : value.Trim();
        text = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= NameLimit ? text : text[..NameLimit].TrimEnd() + "…";
    }

    // ───────────────────────────────── сборка страницы ─────────────────────────────────

    public static string Build(Document doc)
    {
        if (doc.Pages.Count == 0) throw new ArgumentException("В документе нет ни одной страницы", nameof(doc));
        var sb = new StringBuilder(doc.Pages.Sum(p => p.Image.Length + p.Text.Length) + 60_000);
        sb.Append("<!doctype html>\n<html lang=\"ru\"><head>\n");
        sb.Append("<meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">\n");
        sb.Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; script-src 'unsafe-inline'; ");
        sb.Append("style-src 'unsafe-inline'; img-src data: blob:; base-uri 'none'; form-action 'none'\">\n");
        sb.Append("<title>").Append(Html(doc.Title)).Append("</title>\n<style>\n").Append(Css).Append("</style>\n</head>\n<body>\n");

        sb.Append("<header><div><b>Antarus<span>").Append(Html(doc.Version.Length > 0 ? doc.Version : "инструкция"))
          .Append("</span></b>");
        sb.Append("<button id=\"printing\" type=\"button\">Печать / сохранить PDF</button></div></header>\n");
        sb.Append("<main>\n<h1>").Append(Html(doc.Title)).Append("</h1>\n");
        var sub = string.Join(" \u00b7 ", new[] { doc.Subtitle, doc.SourceName, doc.Pages.Count + " стр." }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        sb.Append("<p class=\"sub\">").Append(Html(sub)).Append("</p>\n");

        if (doc.Panel is { } panel) AppendPanel(sb, panel);

        sb.Append("""
            <div class="reader">
            <aside>
            <label class="hidden" for="find">Поиск по инструкции</label>
            <input id="find" type="search" placeholder="Поиск по тексту инструкции" autocomplete="off">
            <small id="found">Страниц: 0</small>
            <div id="list"></div>
            </aside>
            <section id="page">
            <div class="bar"><button id="prev" type="button">Назад</button><button id="next" type="button">Вперёд</button>
            <button class="zoom" type="button" data-zoom="100" aria-current="true">100 %</button>
            <button class="zoom" type="button" data-zoom="150">150 %</button>
            <span id="counter"></span></div>
            <img id="sheet" alt="Страница инструкции">
            </section>
            </div>

            """);
        sb.Append("<div id=\"printout\" hidden></div>\n</main>\n");

        sb.Append("<footer>");
        if (doc.SourcePdf is { Length: > 0 } pdf)
        {
            // Имя файла при скачивании — исходное: человек узна́ет документ, который ему дали.
            var download = doc.SourceName.Length > 0 ? doc.SourceName : "инструкция.pdf";
            sb.Append("<p><a download=\"").Append(Html(download)).Append("\" href=\"data:application/pdf;base64,")
              .Append(Convert.ToBase64String(pdf)).Append("\">Скачать исходный PDF</a></p>");
        }
        var foot = new List<string>();
        if (doc.SourceName.Length > 0) foot.Add("Исходный документ: " + doc.SourceName);
        if (doc.SourceHash.Length > 0) foot.Add("SHA-256 " + doc.SourceHash);
        if (doc.Tool.Length > 0) foot.Add(doc.Tool);
        sb.Append(Html(string.Join(" \u00b7 ", foot))).Append("</footer>\n");

        sb.Append("<script>\n");
        AppendData(sb, doc);
        sb.Append(Script).Append("\n</script>\n</body></html>\n");
        return sb.ToString();
    }

    private static void AppendPanel(StringBuilder sb, PanelLayout panel)
    {
        sb.Append("<section class=\"show\">\n<div>\n<div class=\"device\">");
        if (panel.Brand.Length > 0) sb.Append("<div class=\"brand\">").Append(Html(panel.Brand)).Append("</div>");
        sb.Append("<div class=\"lcd\" style=\"aspect-ratio:").Append(Num(panel.AspectRatio)).Append("\">");
        sb.Append("<img id=\"panel\" alt=\"Макет панели\" style=\"width:").Append(Num(panel.ImageWidthPercent))
          .Append("%;left:").Append(Num(panel.ImageLeftPercent)).Append("%;top:").Append(Num(panel.ImageTopPercent)).Append("%\">");
        for (var i = 0; i < panel.Zones.Count; i++)
        {
            var z = panel.Zones[i];
            sb.Append("<button type=\"button\" class=\"zone\" data-zone=\"").Append(i).Append("\" title=\"")
              .Append(Html(z.Label.Length > 0 ? z.Label : z.Title)).Append("\" style=\"left:").Append(Num(z.X))
              .Append("%;top:").Append(Num(z.Y)).Append("%;width:").Append(Num(z.Width))
              .Append("%;height:").Append(Num(z.Height)).Append("%\"></button>");
        }
        sb.Append("</div><div class=\"led\"><span>")
          .Append(Html(panel.Title.Length > 0 ? panel.Title : "Панель оператора")).Append("</span></div></div>\n</div>\n");
        sb.Append("<div id=\"card\"><div id=\"kind\"></div><h2 id=\"title\">Выберите элемент на панели</h2>")
          .Append("<p id=\"pins\"></p><p id=\"role\">Нажмите на зону панели слева — здесь появится описание ")
          .Append("и переход на нужную страницу инструкции.</p><div id=\"links\"></div></div>\n</section>\n");
    }

    /// <summary>Единственный объект с данными: имена, тексты, картинки и, если он есть, макет.</summary>
    private static void AppendData(StringBuilder sb, Document doc)
    {
        sb.Append("const doc={\"names\":[");
        for (var i = 0; i < doc.Pages.Count; i++) { if (i > 0) sb.Append(','); JsString(sb, doc.Pages[i].Name); }
        sb.Append("],\"text\":[");
        for (var i = 0; i < doc.Pages.Count; i++) { if (i > 0) sb.Append(','); JsString(sb, doc.Pages[i].Text); }
        sb.Append("],\"images\":[");
        for (var i = 0; i < doc.Pages.Count; i++) { if (i > 0) sb.Append(','); JsString(sb, doc.Pages[i].Image); }
        sb.Append("],\"panel\":");
        if (doc.Panel is not { } panel) sb.Append("null");
        else
        {
            sb.Append("{\"page\":").Append(panel.SourcePage).Append(",\"zones\":[");
            for (var i = 0; i < panel.Zones.Count; i++)
            {
                var z = panel.Zones[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"kind\":"); JsString(sb, z.Kind);
                sb.Append(",\"title\":"); JsString(sb, z.Title.Length > 0 ? z.Title : z.Label);
                sb.Append(",\"pins\":"); JsString(sb, z.Pins);
                sb.Append(",\"role\":"); JsString(sb, z.Role);
                sb.Append(",\"pages\":[").Append(string.Join(",", z.Pages)).Append("]}");
            }
            sb.Append("]}");
        }
        sb.Append("};\n");
    }

    // ───────────────────────────────── экранирование ─────────────────────────────────

    private static string Num(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Html(string? value) => InstructionPage.Text(value);

    /// <summary>Строка для JavaScript. Кроме обычного экранирования разрываются нулевым пробелом
    /// схемы адресов, пары косых и «&lt;/»: проверка самодостаточности читает тело скрипта как
    /// обычный текст и любой из этих трёх кусков считает за внешний ресурс или за конец скрипта.
    /// Base64 картинок через это не проходит — у него своя ветка, иначе страница распухла бы
    /// невидимыми пробелами на каждом втором символе.</summary>
    internal static void JsString(StringBuilder sb, string? value)
    {
        var raw = value ?? "";
        sb.Append('"');
        if (raw.StartsWith("data:image/", StringComparison.Ordinal))
        {
            // Картинка собрана нами, посторонних символов в ней быть не может.
            sb.Append(raw).Append('"');
            return;
        }
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '<':
                    // «</» закрыло бы скрипт раньше времени и в браузере, и в проверке.
                    sb.Append("\\u003c");
                    if (i + 1 < raw.Length && raw[i + 1] == '/') sb.Append('\u200b');
                    break;
                case '>': sb.Append("\\u003e"); break;
                case '&': sb.Append("\\u0026"); break;
                case '/':
                    sb.Append('/');
                    if (i + 1 < raw.Length && raw[i + 1] == '/') sb.Append('\u200b');
                    break;
                case ':':
                    sb.Append(':');
                    if (EndsWithScheme(raw, i)) sb.Append('\u200b');
                    break;
                default:
                    if (ch < ' ') sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
    }

    private static readonly string[] Schemes = { "http", "https", "file", "ftp", "ws", "wss" };

    private static bool EndsWithScheme(string text, int colon)
    {
        foreach (var scheme in Schemes)
        {
            if (colon < scheme.Length) continue;
            if (string.Compare(text, colon - scheme.Length, scheme, 0, scheme.Length, StringComparison.OrdinalIgnoreCase) == 0)
                return true;
        }
        return false;
    }

    // В стилях нет ни одного url() и ни одной пары косых: проверка самодостаточности читает и то,
    // и другое как попытку подгрузить ресурс со стороны.
    private const string Css = """
        *{box-sizing:border-box}body{margin:0;color:#142d40;background:#edf1f4;font:16px/1.48 'Segoe UI',Arial,sans-serif}
        header{background:#102d40;color:white}header>div,main,footer{max-width:1280px;margin:auto;padding:16px 3%}
        header>div,.bar,.row{display:flex;align-items:center;gap:10px;flex-wrap:wrap}
        header b{margin-right:auto;letter-spacing:.7px}header b span{color:#8edccb;margin-left:10px;font-weight:400}
        button,input,a{font:inherit}button,a{cursor:pointer;border:none;background:#e6eef2;color:#12364c;border-radius:6px;padding:.5em .9em;font-weight:600;font-size:14px;text-decoration:none}
        button:hover,a:hover,button[aria-current=true]{color:white;background:#096a6e}
        button:focus-visible,a:focus-visible,input:focus-visible{outline:3px solid #e19c24}
        button:disabled{opacity:.45;cursor:default}
        h1{font-size:clamp(23px,2.4vw,32px);line-height:1.16;margin:9px 0 6px}h2{font-size:20px;margin:0 0 9px}
        p{margin:8px 0 14px}small,.sub{color:#506779;font-size:14px}.sub{margin-bottom:20px}
        .hidden{position:absolute;width:1px;height:1px;overflow:hidden;clip-path:inset(50%)}
        .show{display:grid;grid-template-columns:1.12fr 1fr;gap:26px;align-items:center;background:white;padding:24px;border-radius:12px}
        .device{background:linear-gradient(140deg,#484849,#131313 49%,#343536);border-radius:8%/11%;padding:0 7%;margin:7px auto;color:white;max-width:560px;box-shadow:0 1px 0 3px #646668,0 8px 14px #0003}
        .brand{text-align:center;font:bold 12px/35px Arial}
        .lcd{position:relative;overflow:hidden;box-shadow:0 0 0 2px #111;background:#202520}
        .lcd img{position:absolute;pointer-events:none}
        .lcd button{position:absolute;background:transparent;padding:0;border-radius:1px}
        .lcd button:hover,.lcd button:focus-visible,.lcd button[aria-current=true]{box-shadow:inset 0 0 0 2px #85e7f2;background:#65dce521}
        .led{font-size:11px;line-height:29px;color:#91fa67;display:flex;justify-content:space-between}
        #card{min-height:235px;border-left:3px solid #17928d;padding:4px 18px}
        #kind{font-weight:600;font-size:13px;text-transform:uppercase;letter-spacing:1.2px;color:#126761}
        #card h2{margin-top:5px;font-size:24px}#pins{color:#174c61;font-weight:600}
        #links{display:flex;flex-wrap:wrap;gap:6px}
        .reader{margin-top:22px;display:grid;grid-template-columns:305px minmax(0,1fr);gap:18px;align-items:start}
        aside,section{background:white;border-radius:10px;padding:17px}aside{position:sticky;top:10px}
        input{width:100%;margin-bottom:8px;padding:9px;border-radius:5px;border:1px solid #aebdc9;background:white}
        #list{max-height:58vh;overflow:auto;margin-top:8px}
        #list button{display:block;width:100%;text-align:left;background:white;font-weight:500;line-height:1.22;padding:9px;margin-bottom:2px}
        #list button em{display:block;font-weight:400;font-size:13px;color:#5b7183;font-style:normal;margin-top:3px}
        #list button[aria-current=true] em{color:#d7f2ee}
        #counter{margin-left:auto;color:#506779;font-size:14px}
        #sheet{width:100%;display:block;margin-top:12px;border:1px solid #d9e1e7;border-radius:4px}
        #page.zoom{overflow:auto}#page.zoom #sheet{width:150%;max-width:none}
        footer{color:#506779;font-size:13px;overflow-wrap:anywhere;padding-bottom:30px}
        @media(max-width:850px){.show,.reader{grid-template-columns:1fr}aside{position:static}#list{max-height:40vh}}
        @media print{@page{size:A4;margin:0}body{background:white}
        header,footer,main>h1,main>p,.show,.reader{display:none!important}
        #printout{display:block!important}#printout img{width:209.5mm;display:block;break-after:page}}
        """;

    // Ни fetch, ни location, ни eval — проверка самодостаточности запрещает их по именам, и это
    // правильно: странице у шкафа сеть не нужна.
    private const string Script = """
        const sheet=document.getElementById('sheet'),listBox=document.getElementById('list'),
         counter=document.getElementById('counter'),find=document.getElementById('find'),
         found=document.getElementById('found'),pageBox=document.getElementById('page');
        /* Нулевая ширина выбрасывается первой: ею разорваны адреса в тексте документа
           (см. JsString), и без этого поиск по слову, в которое попал разрыв, промахнулся бы.
           Комментарий здесь обязан быть блочным: двойная косая в файле запрещена допуском. */
        const norm=s=>s.toLowerCase().split('\u200b').join('').split('ё').join('е').split(/\s+/).join(' ').trim();
        const flat=doc.text.map(norm),titles=doc.names.map(norm);
        let current=-1;
        function show(n){
         if(n<0)n=0;if(n>=doc.images.length)n=doc.images.length-1;
         if(n===current)return;
         current=n;sheet.src=doc.images[n];
         counter.textContent=(n+1)+' / '+doc.images.length+' \u00b7 '+doc.names[n];
         for(const b of listBox.children)b.setAttribute('aria-current',Number(b.dataset.n)===n?'true':'false');
         const active=listBox.querySelector('[aria-current=true]');
         if(active&&active.scrollIntoView)active.scrollIntoView({block:'nearest'});
        }
        function draw(){
         const q=norm(find.value);
         listBox.textContent='';
         let shown=0;
         for(let i=0;i<doc.names.length;i++){
          let hit=-1;
          if(q){hit=flat[i].indexOf(q);if(hit<0&&titles[i].indexOf(q)<0)continue;}
          shown++;
          const b=document.createElement('button');
          b.type='button';b.dataset.n=i;b.textContent=(i+1)+'. '+doc.names[i];
          if(q&&hit>=0){
           const em=document.createElement('em');
           const from=hit-28<0?0:hit-28;
           em.textContent='\u2026'+flat[i].slice(from,hit+q.length+55)+'\u2026';
           b.appendChild(em);
          }
          b.addEventListener('click',()=>show(i));
          listBox.appendChild(b);
         }
         found.textContent='Страниц: '+shown;
         const keep=current;current=-1;show(keep<0?0:keep);
        }
        find.addEventListener('input',draw);
        document.getElementById('prev').addEventListener('click',()=>show(current-1));
        document.getElementById('next').addEventListener('click',()=>show(current+1));
        for(const b of document.querySelectorAll('.zoom'))b.addEventListener('click',()=>{
         const big=b.dataset.zoom==='150';
         pageBox.className=big?'zoom':'';
         for(const o of document.querySelectorAll('.zoom'))o.setAttribute('aria-current',o===b?'true':'false');
        });
        document.addEventListener('keydown',e=>{
         if(e.target===find)return;
         if(e.key==='ArrowRight'||e.key==='PageDown')show(current+1);
         if(e.key==='ArrowLeft'||e.key==='PageUp')show(current-1);
        });
        let printed=false;
        document.getElementById('printing').addEventListener('click',()=>{
         if(!printed){
          const box=document.getElementById('printout');
          for(let i=0;i<doc.images.length;i++){
           const im=document.createElement('img');im.src=doc.images[i];im.alt='';box.appendChild(im);
          }
          box.hidden=false;printed=true;
         }
         window.print();
        });
        if(doc.panel){
         const panelImg=document.getElementById('panel');
         panelImg.src=doc.images[doc.panel.page-1]||doc.images[0];
         const card={kind:document.getElementById('kind'),title:document.getElementById('title'),
          pins:document.getElementById('pins'),role:document.getElementById('role'),links:document.getElementById('links')};
         for(const b of document.querySelectorAll('.zone'))b.addEventListener('click',()=>{
          const z=doc.panel.zones[Number(b.dataset.zone)];
          for(const o of document.querySelectorAll('.zone'))o.setAttribute('aria-current',o===b?'true':'false');
          card.kind.textContent=z.kind;card.title.textContent=z.title;
          card.pins.textContent=z.pins;card.role.textContent=z.role;
          card.links.textContent='';
          for(const n of z.pages){
           const go=document.createElement('button');
           go.type='button';go.textContent=doc.names[n-1]||('Страница '+n);
           go.addEventListener('click',()=>{show(n-1);sheet.scrollIntoView({block:'start'})});
           card.links.appendChild(go);
          }
         });
        }
        draw();
        """;
}
