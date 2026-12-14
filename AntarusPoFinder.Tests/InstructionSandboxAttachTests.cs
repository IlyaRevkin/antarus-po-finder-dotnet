using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

[Collection("Firmware sandbox environment")]
public class InstructionSandboxAttachTests
{
    private sealed class CaptureHandler : HttpMessageHandler
    {
        public string? IfNoneMatch;
        public string? RequestPath;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            IfNoneMatch = string.Join(",", request.Headers.IfNoneMatch.Select(x => x.ToString()));
            RequestPath = request.RequestUri!.AbsolutePath;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
        }
    }

    [Fact]
    public async Task PublishesOnlyInSandboxWithConditionalPutAndReportsConflict()
    {
        var temp = Path.Combine(Path.GetTempPath(), "antarus-publish-" + Guid.NewGuid().ToString("N"));
        var po = Path.Combine(temp, "ПО"); Directory.CreateDirectory(po);
        var docx = Path.Combine(po, "instruction.docx"); var pdf = Path.Combine(temp, "instruction.pdf");
        File.WriteAllText(docx, "docx"); using (var document = new PdfSharp.Pdf.PdfDocument()) { document.AddPage(); document.Save(pdf); }
        var oldSandbox = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX");
        var oldSource = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SOURCE");
        try
        {
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX", "1");
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SOURCE", po);
            var handler = new CaptureHandler();
            var settings = new S3Settings("https://example.test", "testbucket", "ru-1", "company/new", "access", "secret", "https://example.test", true);
            var result = await InstructionSandboxPublish.PublishPdfAsync(settings, docx, pdf, new S3Client(new HttpClient(handler)));
            Assert.False(result.Ok); Assert.Contains("уже существует", result.Error); Assert.Equal("*", handler.IfNoneMatch);
            Assert.Contains("/company/new/", handler.RequestPath);
            var outside = await InstructionSandboxPublish.PublishPdfAsync(settings, Path.Combine(temp, "other.docx"), pdf, new S3Client(new HttpClient(handler)));
            Assert.False(outside.Ok);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX", oldSandbox);
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SOURCE", oldSource);
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Fact]
    public void AddsUniqueFilesAndUpdatesOnlySandboxReference()
    {
        var temp = Path.Combine(Path.GetTempPath(), "antarus-attach-" + Guid.NewGuid().ToString("N"));
        var po = Path.Combine(temp, "root", "ПО"); var folder = Path.Combine(po, "версия"); var profile = Path.Combine(temp, "profile");
        Directory.CreateDirectory(folder); Directory.CreateDirectory(profile);
        var oldSandbox = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX");
        var oldSource = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SOURCE");
        var oldData = Environment.GetEnvironmentVariable("ANTARUS_TEST_APPDATA");
        try
        {
            using var db = new Database(Path.Combine(profile, "po_finder.db"));
            var group = db.GetAllEquipmentGroups().First(g => g.Name == "НГР");
            var sub = db.GetSubtypesForGroup(group.Id!.Value).First(s => s.Name == "КНС");
            var mod = db.GetAllModifications().First(m => m.ControllerName == "SMH4");
            var id = db.AddFwVersion(new FwVersionRecord { SubtypeId = sub.Id!.Value, ControllerId = mod.ControllerId,
                HwVersion = mod.HwVersion, SwVersion = 1, VersionRaw = "2.1.004.0001", DiskPath = folder });
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX", "1");
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SOURCE", po);
            Environment.SetEnvironmentVariable("ANTARUS_TEST_APPDATA", profile);
            var first = InstructionSandboxAttach.Attach(db, id, InstructionDraft.Create("КНС", "1"), folder);
            var second = InstructionSandboxAttach.Attach(db, id, InstructionDraft.Create("КНС", "2"), folder);
            Assert.NotEqual(first, second); Assert.True(File.Exists(first)); Assert.True(File.Exists(second));
            Assert.Equal(second, db.GetFwVersionById(id)!.InstructionsPath);
            Assert.Throws<InvalidOperationException>(() => InstructionSandboxAttach.Attach(db, id, InstructionDraft.Create("", ""), temp));
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX", "0");
            Assert.Throws<InvalidOperationException>(() => InstructionSandboxAttach.Attach(db, id, InstructionDraft.Create("", ""), folder));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX", oldSandbox);
            Environment.SetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SOURCE", oldSource);
            Environment.SetEnvironmentVariable("ANTARUS_TEST_APPDATA", oldData);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(temp, true); } catch { }
        }
    }
}
