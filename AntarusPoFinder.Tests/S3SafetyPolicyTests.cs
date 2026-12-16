using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AntarusPoFinder.Core.Services;
using Xunit;
using PdfSharp.Pdf;
using AntarusPoFinder.Core.Infrastructure;

namespace AntarusPoFinder.Tests;

public class S3SafetyPolicyTests
{
    private static S3Settings Settings() => new("https://example.invalid", "bucket", "region", "", "access", "secret", "https://example.invalid", true);

    private sealed class Counter : HttpMessageHandler
    {
        public int Requests;
        public string? Condition;
        public byte[]? Body;
        public HttpStatusCode Status = HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Condition = request.Headers.IfNoneMatch.ToString();
            Body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(ct);
            return new HttpResponseMessage(Status);
        }
    }

    [Fact]
    public async Task ArbitraryAndSandboxWritesDoNotReachNetwork()
    {
        var handler = new Counter();
        var client = new S3Client(new HttpClient(handler));
        // Тикеты и прочие произвольные данные в S3 не уходят вовсе: хранилище заведено ради
        // инструкций, у них свой путь выкладки.
        Assert.False((await client.PutBytesAsync(Settings(), "tickets/a.json", new byte[] { 1 }, "application/json")).Ok);
        // В тестовом режиме запись разрешена только внутрь собственного префикса «new»: у Settings()
        // префикс пустой, поэтому запись отклоняется и до сети не доходит.
        Assert.False(S3Client.SandboxWriteAllowed(Settings(), "new/a.pdf", true));
        Assert.False((await client.PutSandboxBytesIfAbsentAsync(Settings(), "new/a.pdf", new byte[] { 1 }, "application/pdf")).Ok);
        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task ConfirmedInstructionReachesHostingBecauseThatIsWhatStorageIsFor()
    {
        // Инструкция — публичный документ: её адрес напечатан на наклейке шкафа, и QR обязан
        // открываться с телефона вне офиса. Запрет «ничего открытого в S3» касается тикетов,
        // паролей удалённого доступа и снимков диска, но не этого.
        using var pdf = new PdfDocument();
        pdf.AddPage();
        using var stream = new MemoryStream();
        pdf.Save(stream, false);
        var handler = new Counter();
        var client = new S3Client(new HttpClient(handler));

        var result = await client.PutConfirmedInstructionIfAbsentAsync(Settings(), "instructions/a.pdf", stream.ToArray());

        Assert.True(result.Ok);
        Assert.Equal(1, handler.Requests);
        Assert.Contains("*", handler.Condition); // чужую редакцию на хостинге не затираем
    }

    [Fact]
    public async Task InstructionThatIsNotAPlainPdfNeverLeavesTheMachine()
    {
        var handler = new Counter();
        var client = new S3Client(new HttpClient(handler));

        var result = await client.PutConfirmedInstructionIfAbsentAsync(Settings(), "instructions/a.pdf", new byte[] { 1, 2, 3 });

        Assert.False(result.Ok);
        Assert.Equal(0, handler.Requests);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task HardSizeLimitBlocksTheUpload_SoftOneOnlyWarns(bool hard, bool expectedOk)
    {
        using var pdf = new PdfDocument();
        pdf.AddPage();
        using var stream = new MemoryStream();
        pdf.Save(stream, false);
        var settings = Settings() with { MaxFileBytes = 1, HardSizeLimit = hard };
        var handler = new Counter();

        var result = await new S3Client(new HttpClient(handler)).PutConfirmedInstructionIfAbsentAsync(settings, "instructions/a.pdf", stream.ToArray());

        Assert.Equal(expectedOk, result.Ok);
        Assert.Equal(expectedOk ? 1 : 0, handler.Requests);
    }

    [Fact]
    public async Task BackupIsEncryptedBeforeItReachesNetwork()
    {
        var handler = new Counter();
        var client = new S3Client(new HttpClient(handler));
        byte[] plain = { 1, 2, 3, 4 };
        var result = await client.PutEncryptedBackupAsync(Settings(), "backups/a", plain, "test password");
        Assert.True(result.Ok);
        Assert.NotEqual(plain, handler.Body);
        Assert.Equal(plain, ConfigFileCrypto.TryDecryptWithPassword(handler.Body!, "test password"));
    }

    [Fact]
    public void FolderOfPdfIsNeverPublished()
    {
        var root = Path.Combine(Path.GetTempPath(), "s3-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "instruction.pdf"), "%PDF-1.4");
            File.WriteAllText(Path.Combine(root, "specification.pdf"), "%PDF-1.4");
            var handler = new Counter();
            var publisher = new InstructionPublisher(Settings(), new S3Client(new HttpClient(handler)));
            var warnings = new List<string>();
            Assert.Null(publisher.Publish(root, root, Path.GetDirectoryName(root)!, warnings));
            Assert.NotEmpty(warnings);
            Assert.Equal(0, handler.Requests);
        }
        finally { Directory.Delete(root, true); }
    }
}
