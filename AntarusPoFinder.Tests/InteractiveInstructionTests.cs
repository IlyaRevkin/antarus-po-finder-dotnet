using System.Net;
using System.Text;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class InteractiveInstructionTests
{
    private const string Html = "<!doctype html><html lang='ru'><head><meta charset='utf-8'>"
        + "<style>.hidden{display:none}</style></head><body><h1 id='intro'>Инструкция</h1>"
        + "<a href='#intro'>Начало</a><img src='data:image/png;base64,aGVsbG8='>"
        + "<button onclick=\"document.getElementById('intro').classList.toggle('hidden')\">Раздел</button>"
        + "</body></html>";
    private static S3Settings Settings() => new("https://example.invalid", "bucket", "region", "new",
        "test-access", "test-secret", "https://example.invalid", true);

    private static string PdfPath(TempRoot root)
    {
        var folder = VersionLayout.SlotFolder(Path.Combine(root.Path, "ПО", "ПЖ", "2.0", "SMH5", "2.1.0042.0001"), HierarchyFolders.Instructions);
        Directory.CreateDirectory(folder);
        var pdf = Path.Combine(folder, "инструкция_2.1.0042.0001.pdf");
        using var doc = new PdfSharp.Pdf.PdfDocument();
        doc.AddPage();
        doc.Save(pdf);
        return pdf;
    }

    private sealed class Storage : HttpMessageHandler
    {
        public readonly List<(string Type, byte[] Body)> Puts = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Puts.Add((request.Content!.Headers.ContentType!.ToString(), await request.Content.ReadAsByteArrayAsync(ct)));
            return new(HttpStatusCode.OK);
        }
    }

    private sealed class NoServicePage : IInstructionStubWriter
    {
        public void Write(string path, string text) => throw new InvalidOperationException("HTML must not invoke a PDF writer");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OldFormatKeepsTheExactPdfPayloadWhetherHtmlExists(bool htmlExists)
    {
        using var root = new TempRoot();
        var pdf = PdfPath(root);
        if (htmlExists) File.WriteAllText(Path.ChangeExtension(pdf, ".html"), Html);
        var old = FirmwareQrCodes.Build(new(pdf, pdf, Settings().WebUrl + "/new", root.Path, ""), Settings().Translit);
        var link = InstructionLabelLink.Select(InstructionLinkFormat.Pdf, old.Content, pdf, Settings(), root.Path);
        Assert.Equal(old.Content, link.Content);
        Assert.Equal(link.Content, link.CopyContent);
        Assert.EndsWith(".pdf", link.Content);
        Assert.Null(link.Warning);
    }

    [Theory]
    [InlineData(".html")]
    [InlineData(".HTM")]
    public void InteractiveQrAndCopyUseThePublishedHtmlUrl(string extension)
    {
        using var root = new TempRoot();
        var pdf = PdfPath(root);
        var html = Path.ChangeExtension(pdf, extension);
        File.WriteAllText(html, Html);
        var link = InstructionLabelLink.Select(InstructionLinkFormat.Interactive, "original PDF URL", pdf, Settings(), root.Path);
        Assert.Equal(InstructionPublisher.PlannedUrl(Settings(), html, root.Path), link.Content);
        Assert.Equal(link.Content, link.CopyContent);
        Assert.Equal(html, link.DocumentPath);
        Assert.Null(link.Warning);
    }

    [Fact]
    public void MissingHtmlKeepsPdfAndExplicitlyWarnsBeforePrinting()
    {
        using var root = new TempRoot();
        var pdf = PdfPath(root);
        var link = InstructionLabelLink.Select(InstructionLinkFormat.Interactive, "original PDF URL", pdf, Settings(), root.Path);
        Assert.Equal("original PDF URL", link.Content);
        Assert.Equal(link.Content, link.CopyContent);
        Assert.Contains("не найдена", link.Warning);
        Assert.Contains("старая ссылка на PDF", link.Warning);
    }

    [Fact]
    public void AmbiguousHtmlKeepsPdfInsteadOfGuessing()
    {
        using var root = new TempRoot();
        var pdf = PdfPath(root);
        File.WriteAllText(Path.ChangeExtension(pdf, ".html"), Html);
        File.WriteAllText(Path.ChangeExtension(pdf, ".htm"), Html);
        var link = InstructionLabelLink.Select(InstructionLinkFormat.Interactive, "PDF", pdf, Settings(), root.Path);
        Assert.Equal("PDF", link.Content);
        Assert.Contains("несколько HTML", link.Warning);
    }

    [Fact]
    public void HtmlIsPublishedAsUtf8WithServiceNoteWithoutInvokingPdfWriter()
    {
        using var root = new TempRoot();
        var html = Path.ChangeExtension(PdfPath(root), ".html");
        var bytes = Encoding.UTF8.GetBytes(Html);
        File.WriteAllBytes(html, bytes);
        using var storage = new Storage();
        using var http = new HttpClient(storage);
        var warnings = new List<string>();
        var publisher = new InstructionPublisher(Settings(), new S3Client(http), stubs: new NoServicePage());
        Assert.Equal(InstructionPublisher.PlannedUrl(Settings(), html, root.Path), publisher.Publish(html, html, root.Path, warnings));
        var put = Assert.Single(storage.Puts);
        Assert.Equal("text/html; charset=utf-8", put.Type);
        var uploaded = Encoding.UTF8.GetString(put.Body);
        Assert.Contains(ServiceContacts.Phone, uploaded);
        Assert.Contains("Content-Security-Policy", uploaded);
        Assert.Contains("connect-src 'none'", uploaded);
        Assert.Equal(bytes, File.ReadAllBytes(html));
        Assert.Empty(warnings);
        Assert.False(InstructionPdfPolicy.IsAllowedFile(html));
    }

    [Theory]
    [InlineData("<img src='http://example.invalid/a.png'>")]
    [InlineData("<link HREF=HTTPS://example.invalid/a.css>")]
    [InlineData("<script src='//cdn.example.invalid/a.js'></script>")]
    [InlineData("<a href='file:///c:/secret'>file</a>")]
    [InlineData("<img src='h&#116;tps&#58;//example.invalid/a'>")]
    [InlineData("<img src='picture.png'>")]
    [InlineData("<img srcset='picture.png 2x'>")]
    [InlineData("<style>@import 'style.css';</style>")]
    [InlineData("<style>body{background:url(//cdn.example.invalid/a)}</style>")]
    [InlineData("<style>body{background:url(image.png)}</style>")]
    [InlineData("<script>fetch('/api')</script>")]
    [InlineData("<script>new XMLHttpRequest()</script>")]
    [InlineData("<script>new WebSocket('/ws')</script>")]
    [InlineData("<script>navigator.sendBeacon('/api','data')</script>")]
    [InlineData("<script>import('./module.js')</script>")]
    [InlineData("<iframe srcdoc='<p>another document</p>'></iframe>")]
    [InlineData("<meta http-equiv='refresh' content='0;url=next.html'>")]
    [InlineData("<script src='data:text/javascript;base64,ZmV0Y2goJy9hcGknKQ=='></script>")]
    [InlineData("<img src='data:image/svg+xml;base64,PHN2Zy8+'>")]
    [InlineData("<script>eval('code')</script>")]
    [InlineData("<img src='hTTps://example.invalid/a'>")]
    [InlineData("<button onclick=\"fetch('/api')\">load</button>")]
    [InlineData("<script>f\\u0065tch('/api')</script>")]
    [InlineData("<style>body{background:url(\\68 ttps://example.invalid/a)}</style>")]
    public void ExternalResourcesAndNetworkApisNeverReachHosting(string unsafeContent)
    {
        using var root = new TempRoot();
        var pdf = PdfPath(root);
        var html = Path.ChangeExtension(pdf, ".html");
        File.WriteAllText(html, Html.Replace("</body>", unsafeContent + "</body>"));
        using var storage = new Storage();
        using var http = new HttpClient(storage);
        var warnings = new List<string>();
        Assert.Null(new InstructionPublisher(Settings(), new S3Client(http)).Publish(html, html, root.Path, warnings));
        Assert.Empty(storage.Puts);
        Assert.Contains(warnings, s => s.Contains("HTML не отправлен"));
        var link = InstructionLabelLink.Select(InstructionLinkFormat.Interactive, "PDF", pdf, Settings(), root.Path);
        Assert.Equal("PDF", link.Content);
        Assert.NotNull(link.Warning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SizeLimitUsesExactlyThePdfHardAndSoftPolicy(bool hard)
    {
        using var root = new TempRoot();
        var html = Path.ChangeExtension(PdfPath(root), ".html");
        File.WriteAllText(html, Html);
        using var storage = new Storage();
        using var http = new HttpClient(storage);
        var warnings = new List<string>();
        var settings = Settings() with { MaxFileBytes = 10, HardSizeLimit = hard };
        var result = new InstructionPublisher(settings, new S3Client(http)).Publish(html, html, root.Path, warnings);
        Assert.Equal(!hard, result is not null);
        Assert.Equal(hard ? 0 : 1, storage.Puts.Count);
        Assert.Contains(warnings, w => w.Contains("при пределе"));
    }

    [Theory]
    [InlineData("tickets/ticket.html")]
    [InlineData("Конфиг/config.html")]
    // «ПО/ПЖ/SMH5/Инструкция/shared.html» здесь больше НЕ значится: общая папка линейки стала
    // законным местом интерактивной инструкции — у линейки она одна, версии без собственной
    // читают именно её, а PDF оттуда выкладывался и раньше. См.
    // InteractiveInstructionSharedFolderTests ниже.
    [InlineData("ПО/ПЖ/SMH5/2.1.0042.0001/HMI/screen.html")]
    [InlineData("ПО/ПЖ/SMH5/2.1.0042.0001/Инструкция/Прежние редакции/old.html")]
    [InlineData("ПО/ПЖ/SMH5/2.1.0042.0001/Инструкция/config.json")]
    public void HtmlOutsideTheVersionInstructionSlotAndOtherFormatsAreRefused(string relative)
    {
        using var root = new TempRoot();
        var path = Path.Combine(root.Path, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Html);
        using var storage = new Storage();
        using var http = new HttpClient(storage);
        var warnings = new List<string>();
        Assert.Null(new InstructionPublisher(Settings(), new S3Client(http)).Publish(path, path, root.Path, warnings));
        Assert.Empty(storage.Puts);
        Assert.NotEmpty(warnings);
    }

    [Fact]
    public void PlainTextRenamedToHtmlAndNonUtf8AreRefused()
    {
        Assert.False(InstructionHtmlPolicy.IsAllowed("ticket payload"u8.ToArray(), out var reason));
        Assert.NotEmpty(reason);
        Assert.False(InstructionHtmlPolicy.IsAllowed(new byte[] { 0xff, 0xff }, out reason));
        Assert.Contains("UTF-8", reason);
    }

    private static string EmbeddedPdf()
    {
        using var doc = new PdfSharp.Pdf.PdfDocument();
        doc.AddPage();
        using var memory = new MemoryStream();
        doc.Save(memory, false);
        return Convert.ToBase64String(memory.ToArray());
    }

    // Живая интерактивная инструкция рисует страницы скриптом и подкладывает исходный PDF
    // ссылкой «скачать». На настоящем документе обе эти вещи политику и роняли.
    [Fact]
    public void ScriptAssignmentsAndTheKeywordFunctionAreNotMistakenForResourcesOrCodeLoading()
    {
        var html = Html.Replace("</body>",
            "<script>function page(n){const im=new Image();im.src=doc.images[n];"
            + "if(n>1){im.alt='лист'}}</script></body>");
        Assert.True(InstructionHtmlPolicy.IsAllowed(Encoding.UTF8.GetBytes(html), out var reason), reason);
    }

    [Fact]
    public void ScriptTagWithSourceAndTheFunctionConstructorAreStillRefused()
    {
        var external = Html.Replace("</body>", "<script src='app.js'></script></body>");
        Assert.False(InstructionHtmlPolicy.IsAllowed(Encoding.UTF8.GetBytes(external), out var reason));
        Assert.NotEmpty(reason);

        var built = Html.Replace("</body>", "<script>const f=new Function('return 1');f()</script></body>");
        Assert.False(InstructionHtmlPolicy.IsAllowed(Encoding.UTF8.GetBytes(built), out reason));
        Assert.NotEmpty(reason);

        var hidden = Html.Replace("</body>", "<script>const u='http://example.invalid/x.png'</script></body>");
        Assert.False(InstructionHtmlPolicy.IsAllowed(Encoding.UTF8.GetBytes(hidden), out reason));
        Assert.NotEmpty(reason);
    }

    [Fact]
    public void SourcePdfAttachedForDownloadIsAllowedOnlyAsAVerifiedAttachment()
    {
        var ok = Html.Replace("</body>",
            $"<a href='data:application/pdf;base64,{EmbeddedPdf()}' download='и.pdf'>Исходный PDF</a></body>");
        Assert.True(InstructionHtmlPolicy.IsAllowed(Encoding.UTF8.GetBytes(ok), out var reason), reason);

        // Без download это уже не вложение, а попытка увести на другой документ.
        var navigate = Html.Replace("</body>",
            $"<a href='data:application/pdf;base64,{EmbeddedPdf()}'>Исходный PDF</a></body>");
        Assert.False(InstructionHtmlPolicy.IsAllowed(Encoding.UTF8.GetBytes(navigate), out reason));
        Assert.NotEmpty(reason);

        // Содержимое проверяется так же, как отдельно выкладываемый PDF.
        var broken = Html.Replace("</body>",
            "<a href='data:application/pdf;base64,bm90IGEgcGRm' download='и.pdf'>Исходный PDF</a></body>");
        Assert.False(InstructionHtmlPolicy.IsAllowed(Encoding.UTF8.GetBytes(broken), out reason));
        Assert.Contains("PDF", reason);

        // Другие документы вложением не становятся.
        var other = Html.Replace("</body>",
            "<a href='data:text/html;base64,PGI+eDwvYj4=' download='x.html'>Другое</a></body>");
        Assert.False(InstructionHtmlPolicy.IsAllowed(Encoding.UTF8.GetBytes(other), out reason));
        Assert.NotEmpty(reason);
    }

    [Fact]
    public void ThirteenMegabyteInlineImageFitsTheDefaultLimitAndIsNotTreatedAsCode()
    {
        using var root = new TempRoot();
        var html = Path.ChangeExtension(PdfPath(root), ".html");
        var content = Html.Replace("aGVsbG8=", new string('A', 13 * 1024 * 1024) + "\n//fetch//\nAAAA");
        File.WriteAllText(html, content);
        Assert.True(new FileInfo(html).Length < S3Settings.DefaultMaxFileBytes);
        using var storage = new Storage();
        using var http = new HttpClient(storage);
        var warnings = new List<string>();
        Assert.NotNull(new InstructionPublisher(Settings(), new S3Client(http)).Publish(html, html, root.Path, warnings));
        Assert.Single(storage.Puts);
        Assert.Empty(warnings);
    }

    [Fact]
    public void HostingPlanIncludesIndependentPdfAndHtmlObjects()
    {
        using var root = new TempRoot();
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        var pdf = PdfPath(root);
        var html = Path.ChangeExtension(pdf, ".html");
        File.WriteAllText(html, Html);
        var group = db.GetAllEquipmentGroups().First(g => g.Name == "ПЖ");
        var subtype = db.GetSubtypesForGroup(group.Id!.Value).First();
        var modification = db.GetAllModifications().First();
        db.AddFwVersion(new FwVersionRecord
        {
            SubtypeId = subtype.Id!.Value, ControllerId = modification.ControllerId,
            EqPrefix = group.Prefix, SubPrefix = subtype.Prefix, HwVersion = modification.HwVersion, SwVersion = 1,
            VersionRaw = "2.1.0042.0001", Filename = "test.psl", DiskPath = Path.GetDirectoryName(Path.GetDirectoryName(pdf))!,
            InstructionsPath = pdf, Status = "active",
        });
        using var storage = new Storage();
        using var http = new HttpClient(storage);
        var plan = new HostingSyncService(db, new S3Client(http)).Plan(Settings(), root.Path);
        Assert.Equal(2, plan.Count);
        Assert.Contains(plan, item => item.SourcePath == pdf);
        Assert.Contains(plan, item => item.SourcePath == html && item.Url == InstructionPublisher.PlannedUrl(Settings(), html, root.Path));
        Assert.Empty(storage.Puts);
    }

    [Fact]
    public void PublishingInstructionFolderAlsoValidatesAndPublishesItsHtml()
    {
        using var root = new TempRoot();
        var pdf = PdfPath(root);
        var html = Path.ChangeExtension(pdf, ".html");
        File.WriteAllText(html, Html);
        using var storage = new Storage();
        using var http = new HttpClient(storage);
        var warnings = new List<string>();
        var folder = Path.GetDirectoryName(pdf)!;
        Assert.NotNull(new InstructionPublisher(Settings(), new S3Client(http)).Publish(folder, folder, root.Path, warnings));
        Assert.Equal(2, storage.Puts.Count);
        Assert.Contains(storage.Puts, p => p.Type == "application/pdf");
        Assert.Contains(storage.Puts, p => p.Type == "text/html; charset=utf-8");
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task ValidHtmlCannotBeSentThroughTheGeneralOrPdfOnlyApi()
    {
        using var root = new TempRoot();
        var html = Path.ChangeExtension(PdfPath(root), ".html");
        File.WriteAllText(html, Html);
        using var storage = new Storage();
        using var http = new HttpClient(storage);
        var client = new S3Client(http);
        Assert.False((await client.PutFileAsync(Settings(), "tickets/ticket.html", html)).Ok);
        Assert.False((await client.PutBytesAsync(Settings(), "config.html", Encoding.UTF8.GetBytes(Html), "text/html")).Ok);
        Assert.False((await client.PutConfirmedInstructionIfAbsentAsync(Settings(), "instruction.html", Encoding.UTF8.GetBytes(Html))).Ok);
        Assert.Empty(storage.Puts);
    }

    [Fact]
    public void FormatDefaultsToPdfAndSurvivesSaving()
    {
        using var temp = new TempDb();
        using var db = new Database(temp.Path);
        var config = new ConfigService(db);
        Assert.Equal(InstructionLinkFormat.Pdf, config.InstructionLabelFormat());
        config.SetInstructionLabelFormat(InstructionLinkFormat.Interactive);
        Assert.Equal(InstructionLinkFormat.Interactive, new ConfigService(db).InstructionLabelFormat());
        config.SetInstructionLabelFormat(InstructionLinkFormat.Pdf);
        Assert.Equal(InstructionLinkFormat.Pdf, config.InstructionLabelFormat());
        Assert.Contains("instruction_label_format", ConfigSyncSkipKeys.Read());
    }

    [Fact]
    public void ReparseCheckCanStopAtTheDriveRoot()
    {
        using var root = new TempRoot();
        var path = Path.ChangeExtension(PdfPath(root), ".html");
        File.WriteAllText(path, Html);
        Assert.False(InstructionHtmlPolicy.HasReparsePoint(path, Path.GetPathRoot(path)!));
    }

    private sealed class CustomService : IInstructionStubWriter
    {
        public bool Fail { get; init; }
        public StubLayoutSet Layouts => Fail ? throw new IOException("test failure") : StubLayoutSet.Default with
        {
            ServiceContacts = "TEST SERVICE\n+0 (000) 000-00-00\nhttps://example.invalid/contacts",
            ServiceNote = StubLayout.DefaultFor(StubKind.ServiceNote) with
            { Title = "Test <service>", Hint = "Help & support", Footer = "Version {версия}" },
        };
        public void Write(string path, string text) => throw new InvalidOperationException("PDF writer not expected");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void ServiceNoteIsInsertedOnceOnRepeatedPublishingAndOriginalIsUnchanged(bool bodyClosingTag, bool alreadyHasNote)
    {
        using var root = new TempRoot();
        var path = Path.ChangeExtension(PdfPath(root), ".html");
        var source = bodyClosingTag ? Html : Html.Replace("</body>", "");
        var service = new CustomService();
        if (alreadyHasNote) source = InstructionHtmlServiceNote.Append(source, service.Layouts, "2.1.0042.0001");
        var bytes = Encoding.UTF8.GetBytes(source);
        File.WriteAllBytes(path, bytes);
        using var storage = new Storage();
        using var http = new HttpClient(storage);
        var publisher = new InstructionPublisher(Settings(), new S3Client(http), stubs: service);
        var warnings = new List<string>();
        Assert.NotNull(publisher.Publish(path, path, root.Path, warnings));
        Assert.NotNull(publisher.Publish(path, path, root.Path, warnings));
        Assert.Equal(2, storage.Puts.Count);
        foreach (var put in storage.Puts)
        {
            var html = Encoding.UTF8.GetString(put.Body);
            Assert.Equal(1, html.Split(InstructionHtmlServiceNote.Marker).Length - 1);
            Assert.Contains("Test &lt;service&gt;", html);
            Assert.Contains("Help &amp; support", html);
            Assert.Contains(WebUtility.HtmlEncode(service.Layouts.Contacts), html);
            if (bodyClosingTag) Assert.True(html.IndexOf(InstructionHtmlServiceNote.Marker) < html.IndexOf("</body>"));
            else Assert.EndsWith("</section>", html);
            Assert.Equal(html, InstructionHtmlServiceNote.Append(html, service.Layouts, "2.1.0042.0001"));
        }
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Empty(warnings);
    }

    [Fact]
    public void FailedServiceNoteDoesNotPreventPublishingAndWarns()
    {
        using var root = new TempRoot();
        var path = Path.ChangeExtension(PdfPath(root), ".html");
        File.WriteAllText(path, Html);
        using var storage = new Storage();
        using var http = new HttpClient(storage);
        var warnings = new List<string>();
        Assert.NotNull(new InstructionPublisher(Settings(), new S3Client(http), stubs: new CustomService { Fail = true })
            .Publish(path, path, root.Path, warnings));
        Assert.DoesNotContain(InstructionHtmlServiceNote.Marker, Encoding.UTF8.GetString(Assert.Single(storage.Puts).Body));
        Assert.Contains(warnings, s => s.Contains("без него"));
    }

    [Fact]
    public void ServiceNoteAndBrowserPolicyAlsoCountTowardsTheHardLimit()
    {
        using var root = new TempRoot();
        var pdf = PdfPath(root);
        var path = Path.ChangeExtension(pdf, ".html");
        File.WriteAllText(path, Html);
        var settings = Settings() with { MaxFileBytes = Encoding.UTF8.GetByteCount(Html) + 10 };
        var link = InstructionLabelLink.Select(InstructionLinkFormat.Interactive, "PDF", pdf, settings, root.Path);
        Assert.Equal("PDF", link.Content);
        Assert.NotNull(link.Warning);
        using var storage = new Storage();
        using var http = new HttpClient(storage);
        var warnings = new List<string>();
        Assert.Null(new InstructionPublisher(settings, new S3Client(http)).Publish(path, path, root.Path, warnings));
        Assert.Empty(storage.Puts);
        Assert.Contains(warnings, s => s.Contains("при пределе"));
    }

    [Fact]
    public void AllowedLogicalAddressCannotBeUsedToPublishAnHtmlTicketFromElsewhere()
    {
        using var root = new TempRoot();
        var logical = Path.ChangeExtension(PdfPath(root), ".html");
        var ticket = Path.Combine(root.Path, "ticket.html");
        File.WriteAllText(ticket, Html);
        using var storage = new Storage();
        using var http = new HttpClient(storage);
        var warnings = new List<string>();
        Assert.Null(new InstructionPublisher(Settings(), new S3Client(http)).Publish(ticket, logical, root.Path, warnings));
        Assert.Empty(storage.Puts);
        Assert.Contains(warnings, s => s.Contains("папке Инструкция версии"));
    }
}

public class InteractiveInstructionSharedFolderTests
{
    /// <summary>Интерактивная инструкция ЛИНЕЙКИ лежит в общей папке рядом с папкой контроллера —
    /// версии без собственной читают именно её. Пока допуск требовал непременно папку версии,
    /// выложить её на хостинг было нельзя, и QR у всех версий линейки, кроме одной, вёл на PDF.</summary>
    [Fact]
    public void SharedLineFolder_IsAllowedForPublishing()
    {
        var root = Path.Combine(Path.GetTempPath(), "antarus-html-" + Guid.NewGuid().ToString("N"));
        var shared = Path.Combine(root, "ПО", "ПЖ", "2.0", "SMH5", "Инструкция");
        Directory.CreateDirectory(shared);
        var file = Path.Combine(shared, "инструкция_1.0.0005.0005.html");
        File.WriteAllText(file, "<html></html>");
        try
        {
            Assert.True(InstructionHtmlPolicy.IsInstructionPath(file, root));

            // Своя папка версии — как и прежде.
            var own = Path.Combine(root, "ПО", "ПЖ", "2.0", "SMH5", "1.0.0005.0005", "Инструкция");
            Directory.CreateDirectory(own);
            var ownFile = Path.Combine(own, "инструкция_1.0.0005.0005.html");
            File.WriteAllText(ownFile, "<html></html>");
            Assert.True(InstructionHtmlPolicy.IsInstructionPath(ownFile, root));

            var controller = Path.GetDirectoryName(shared)!;
            var cabinet = OpcLayout.FolderName("70102", "Ш261235936", "");
            var opc = VersionLayout.SlotFolder(Path.Combine(controller, "ОПЦ", cabinet), HierarchyFolders.Instructions);
            Directory.CreateDirectory(opc);
            var interactive = Path.Combine(opc, "index.htm");
            File.WriteAllText(interactive, "<html></html>");
            Assert.Equal(new[] { interactive }, InstructionHtmlPolicy.Companions(opc, root));
            Assert.False(InstructionHtmlPolicy.IsInstructionPath(Path.Combine(opc, "Архив", "index.htm"), root));
            Assert.False(InstructionHtmlPolicy.IsInstructionPath(Path.Combine(controller, "Архив", cabinet, "Инструкция", "index.htm"), root));
            Assert.False(InstructionHtmlPolicy.IsInstructionPath(Path.Combine(controller, "Архив", "ОПЦ", cabinet, "Инструкция", "index.htm"), root));

            // Вложенная папка внутри слота документом линейки не становится: туда уезжают
            // прежние редакции, и выкладывать их как действующую инструкцию нельзя.
            var old = Path.Combine(shared, "Прежние редакции");
            Directory.CreateDirectory(old);
            var oldFile = Path.Combine(old, "инструкция_1.0.0005.0001.html");
            File.WriteAllText(oldFile, "<html></html>");
            Assert.False(InstructionHtmlPolicy.IsInstructionPath(oldFile, root));

            // Папка с таким именем вне дерева «ПО» допуском не становится.
            var alien = Path.Combine(root, "Конфиг", "Инструкция");
            Directory.CreateDirectory(alien);
            var alienFile = Path.Combine(alien, "что-то.html");
            File.WriteAllText(alienFile, "<html></html>");
            Assert.False(InstructionHtmlPolicy.IsInstructionPath(alienFile, root));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
