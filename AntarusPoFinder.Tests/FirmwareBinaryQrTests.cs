using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Net;
using System.Net.Http;
using System.IO;
using System.Security.Cryptography;
using System.IO.Compression;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

public class FirmwareBinaryQrTests
{
    private static readonly S3Settings Settings = new("https://store.example", "bucket", "ru", "company/new",
        "access", "secret", "https://files.example", true);

    [Fact]
    public void SandboxIdentitySurvivesRelocationAndSeparatesOpcAndExecutions()
    {
        var root1 = Path.Combine(Path.GetTempPath(), "sandbox-one", "ПО");
        var root2 = Path.Combine(Path.GetTempPath(), "sandbox-two", "ПО");
        var first = FirmwareBinaryQr.SandboxId(root1, Path.Combine(root1, "КНС", "SMH4", "1.0"), false, "", "");
        var relocated = FirmwareBinaryQr.SandboxId(root2, Path.Combine(root2, "КНС", "SMH4", "1.0"), false, "", "");
        Assert.Equal(first, relocated);
        Assert.NotEqual(first, FirmwareBinaryQr.SandboxId(root1, Path.Combine(root1, "КНС", "SMH4", "1.0"), true, "", ""));
        Assert.NotEqual(first, FirmwareBinaryQr.SandboxId(root1, Path.Combine(root1, "КНС", "SMH4", "1.0"), false, "2 насоса", ""));
        Assert.Throws<ArgumentException>(() => FirmwareBinaryQr.SandboxId(root1, Path.Combine(root1, "..", "outside"), false, "", ""));
    }

    [Fact]
    public async Task ProvisionalIdentityNeverPublishesOrCreatesAPlaceholder()
    {
        var root = Path.Combine(Path.GetTempPath(), "finder-qr-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "controller", "v1");
        var row = new FwVersionRecord { DiskPath = folder, IsOpc = true, Execution = "2 насоса", ConfigName = "",
            Status = FwStatus.Active, Released = true };
        row.SyncId = FirmwareBinaryQr.SandboxId(root, folder, row.IsOpc, row.Execution, row.ConfigName);
        var store = new Store();
        var result = await FirmwareBinaryQrAutoPublish.RunAsync(Settings, row, root, true, store);
        Assert.False(result.Published);
        Assert.Contains("не подтверждён", result.Message);
        Assert.Empty(store.Bytes);
    }

    [Fact]
    public void IdentityIsStableForOrdinaryAndOpcVersionsAndDoesNotOverlapInstructions()
    {
        var id = Guid.NewGuid();
        var ordinary = FirmwareBinaryQr.ForVersion(Settings, id.ToString());
        var again = FirmwareBinaryQr.ForVersion(Settings, id.ToString("N"));
        var opc = FirmwareBinaryQr.ForVersion(Settings, Guid.NewGuid().ToString());
        Assert.Equal(ordinary, again);
        Assert.NotEqual(ordinary.Key, opc.Key);
        Assert.Contains("/new/firmware-files/", ordinary.Url);
        Assert.Throws<ArgumentException>(() => FirmwareBinaryQr.ForVersion(Settings, ""));
    }

    [Fact]
    public async Task PlaceholderAndFirmwareUseSameAddressWithoutOverwritingRealFile()
    {
        var store = new Store();
        var address = FirmwareBinaryQr.ForVersion(Settings, Guid.NewGuid().ToString());
        Assert.Equal(FirmwareBinaryQr.Result.Created, await FirmwareBinaryQr.EnsurePlaceholderAsync(store, address));
        Assert.Equal(FirmwareBinaryQr.Result.ReplacedPlaceholder, await FirmwareBinaryQr.PublishAsync(store, address, new byte[] { 1, 2 }));
        Assert.Equal(FirmwareBinaryQr.Result.AlreadyExists, await FirmwareBinaryQr.EnsurePlaceholderAsync(store, address));
        Assert.Equal(FirmwareBinaryQr.Result.AlreadyExists, await FirmwareBinaryQr.PublishAsync(store, address, new byte[] { 3 }));
        Assert.Equal(new byte[] { 1, 2 }, store.Bytes[address.Key]);
    }

    [Fact]
    public async Task ConcurrentChangePreventsReplacement()
    {
        var store = new Store();
        var address = FirmwareBinaryQr.ForVersion(Settings, Guid.NewGuid().ToString());
        await FirmwareBinaryQr.EnsurePlaceholderAsync(store, address);
        store.ChangeBeforeReplace = true;
        Assert.Equal(FirmwareBinaryQr.Result.Conflict, await FirmwareBinaryQr.PublishAsync(store, address, new byte[] { 1 }));
        Assert.Equal("newer", Encoding.UTF8.GetString(store.Bytes[address.Key]));
    }

    [Fact]
    public async Task S3WritesUsePreconditionsAndRecogniseOnlyExactPlaceholder()
    {
        var id = Guid.NewGuid().ToString();
        var address = FirmwareBinaryQr.ForVersion(Settings, id);
        var handler = new Handler();
        using var http = new HttpClient(handler);
        var store = new FirmwareBinaryQrS3Store(Settings, http);
        Assert.Equal(FirmwareBinaryQr.Result.Created, await FirmwareBinaryQr.EnsurePlaceholderAsync(store, address));
        Assert.Equal("*", handler.CreateCondition);
        Assert.Equal(FirmwareBinaryQr.Result.ReplacedPlaceholder, await FirmwareBinaryQr.PublishAsync(store, address, new byte[] { 5, 6 }));
        Assert.Equal("\"old\"", handler.ReplaceCondition);
        Assert.Equal(FirmwareBinaryQr.Result.AlreadyExists, await FirmwareBinaryQr.EnsurePlaceholderAsync(store, address));
    }

    [Fact]
    public async Task TimewebIfMatchUsesUnquotedEtag()
    {
        var settings = Settings with { Endpoint = "https://s3.twcstorage.ru" };
        var address = FirmwareBinaryQr.ForVersion(settings, Guid.NewGuid().ToString());
        var handler = new Handler { AcceptUnquoted = true };
        using var http = new HttpClient(handler);
        var store = new FirmwareBinaryQrS3Store(settings, http);
        Assert.Equal(FirmwareBinaryQr.Result.Created, await FirmwareBinaryQr.EnsurePlaceholderAsync(store, address));
        Assert.Equal(FirmwareBinaryQr.Result.ReplacedPlaceholder, await FirmwareBinaryQr.PublishAsync(store, address, new byte[] { 5 }));
        Assert.Equal("old", handler.ReplaceCondition);
    }

    [Fact]
    public async Task AutomaticPublicationIsRestrictedToTestTreeAndTestPrefix()
    {
        var root = Path.Combine(Path.GetTempPath(), "finder-qr-" + Guid.NewGuid().ToString("N"), "ПО");
        var versionFolder = Path.Combine(root, "controller", "v1");
        Directory.CreateDirectory(versionFolder);
        try
        {
            var file = Path.Combine(versionFolder, "firmware.bin");
            await File.WriteAllBytesAsync(file, new byte[] { 1, 2, 3 });
            var row = new FwVersionRecord { SyncId = Guid.NewGuid().ToString(), DiskPath = versionFolder,
                Filename = "firmware.bin", Status = FwStatus.Active, Released = true, IsOpc = true };
            var store = new Store();
            var disabled = await FirmwareBinaryQrAutoPublish.RunAsync(Settings, row, root, false, store);
            Assert.False(disabled.Published);
            Assert.Empty(store.Bytes);
            var published = await FirmwareBinaryQrAutoPublish.RunAsync(Settings, row, root, true, store);
            Assert.True(published.Published);
            var address = FirmwareBinaryQr.ForVersion(Settings, row.SyncId);
            Assert.Equal(new byte[] { 1, 2, 3 }, store.Bytes[address.Key]);
            row.Status = FwStatus.Disabled;
            var disabledStore = new Store();
            var disabledResult = await FirmwareBinaryQrAutoPublish.RunAsync(Settings, row, root, true, disabledStore);
            Assert.False(disabledResult.Published);
            Assert.NotEqual(new byte[] { 1, 2, 3 }, disabledStore.Bytes[address.Key]);
        }
        finally { Directory.Delete(Path.GetDirectoryName(root)!, true); }
    }

    [Fact]
    public async Task ManagedFileUpdatesAndDisabledVersionRestoresPlaceholder()
    {
        var root = Path.Combine(Path.GetTempPath(), "finder-qr-" + Guid.NewGuid().ToString("N"), "ПО");
        var folder = Path.Combine(root, "controller", "v1");
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "fw.bin");
            await File.WriteAllBytesAsync(file, new byte[] { 1, 2 });
            var row = new FwVersionRecord { SyncId = Guid.NewGuid().ToString(), DiskPath = folder,
                Filename = "fw.bin", Status = FwStatus.Active, Released = true };
            var store = new Store();
            var ledger = new FirmwareBinaryQrLedger(Path.Combine(Path.GetDirectoryName(root)!, "ledger.json"));
            var key = FirmwareBinaryQr.ForVersion(Settings, row.SyncId).Key;
            Assert.True((await FirmwareBinaryQrAutoPublish.RunAsync(Settings, row, root, true, store, ledger)).Published);
            await File.WriteAllBytesAsync(file, new byte[] { 3, 4 });
            Assert.True((await FirmwareBinaryQrAutoPublish.RunAsync(Settings, row, root, true, store, ledger)).Published);
            Assert.Equal(new byte[] { 3, 4 }, store.Bytes[key]);
            row.Status = FwStatus.Disabled;
            Assert.False((await FirmwareBinaryQrAutoPublish.RunAsync(Settings, row, root, true, store, ledger)).Published);
            Assert.Contains("placeholder", Encoding.UTF8.GetString(store.Bytes[key]));
        }
        finally { Directory.Delete(Path.GetDirectoryName(root)!, true); }
    }

    [Fact]
    public async Task ForeignReplacementCannotBeRevoked()
    {
        var root = Path.Combine(Path.GetTempPath(), "finder-qr-" + Guid.NewGuid().ToString("N"), "ПО");
        var folder = Path.Combine(root, "controller", "v1");
        Directory.CreateDirectory(folder);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(folder, "fw.bin"), new byte[] { 1, 2 });
            var row = new FwVersionRecord { SyncId = Guid.NewGuid().ToString(), DiskPath = folder,
                Filename = "fw.bin", Status = FwStatus.Active, Released = true };
            var store = new Store();
            var ledger = new FirmwareBinaryQrLedger(Path.Combine(Path.GetDirectoryName(root)!, "ledger.json"));
            var key = FirmwareBinaryQr.ForVersion(Settings, row.SyncId).Key;
            await FirmwareBinaryQrAutoPublish.RunAsync(Settings, row, root, true, store, ledger);
            store.OverwriteExternally(key, new byte[] { 9 });
            row.Status = FwStatus.Disabled;
            await FirmwareBinaryQrAutoPublish.RunAsync(Settings, row, root, true, store, ledger);
            Assert.Equal(new byte[] { 9 }, store.Bytes[key]);
        }
        finally { Directory.Delete(Path.GetDirectoryName(root)!, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparationErrorRestoresOnlyOwnedObject(bool foreign)
    {
        var root = Path.Combine(Path.GetTempPath(), "finder-qr-" + Guid.NewGuid().ToString("N"), "ПО");
        var folder = Path.Combine(root, "controller", "v1");
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "fw.bin");
            await File.WriteAllBytesAsync(file, new byte[] { 1, 2 });
            var row = new FwVersionRecord { SyncId = Guid.NewGuid().ToString(), DiskPath = folder,
                Filename = "fw.bin", Status = FwStatus.Active, Released = true };
            var store = new Store();
            var ledger = new FirmwareBinaryQrLedger(Path.Combine(Path.GetDirectoryName(root)!, "ledger.json"));
            var key = FirmwareBinaryQr.ForVersion(Settings, row.SyncId).Key;
            Assert.True((await FirmwareBinaryQrAutoPublish.RunAsync(Settings, row, root, true, store, ledger)).Published);
            if (foreign) store.OverwriteExternally(key, new byte[] { 9 });
            await File.WriteAllBytesAsync(file, Array.Empty<byte>());
            var result = await FirmwareBinaryQrAutoPublish.RunAsync(Settings, row, root, true, store, ledger);
            Assert.False(result.Published);
            if (foreign) Assert.Equal(new byte[] { 9 }, store.Bytes[key]);
            else Assert.Contains("placeholder", Encoding.UTF8.GetString(store.Bytes[key]));
        }
        finally { Directory.Delete(Path.GetDirectoryName(root)!, true); }
    }

    private sealed class Handler : HttpMessageHandler
    {
        private byte[]? _bytes;
        private string _tag = "\"old\"";
        public bool AcceptUnquoted;
        public string? CreateCondition, ReplaceCondition;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                if (_bytes is null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_bytes) };
                response.Headers.TryAddWithoutValidation("ETag", _tag);
                return response;
            }
            if (request.Headers.TryGetValues("If-None-Match", out var create))
            {
                CreateCondition = string.Join(",", create);
                if (_bytes is not null) return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
                _bytes = await request.Content!.ReadAsByteArrayAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (request.Headers.TryGetValues("If-Match", out var replace))
            {
                ReplaceCondition = string.Join(",", replace);
                if (ReplaceCondition != (AcceptUnquoted ? _tag.Trim('"') : _tag)) return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
                _bytes = await request.Content!.ReadAsByteArrayAsync(ct);
                _tag = "\"new\"";
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    public async Task ProjectFolderCreatesDeterministicZipWithAllResources()
    {
        var root = Path.Combine(Path.GetTempPath(), "finder-qr-" + Guid.NewGuid().ToString("N"), "ПО");
        var folder = Path.Combine(root, "controller", "v1", "project");
        Directory.CreateDirectory(Path.Combine(folder, "resources"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "project.psl"), "project");
            await File.WriteAllTextAsync(Path.Combine(folder, "resources", "map.txt"), "resource");
            var row = new FwVersionRecord { DiskPath = Path.GetDirectoryName(folder)!, Filename = Path.Combine("project", "project.psl") };
            using var first = await FirmwareBinaryQrPayload.PrepareAsync(row, root);
            using var second = await FirmwareBinaryQrPayload.PrepareAsync(row, root);
            Assert.NotNull(first); Assert.NotNull(second);
            Assert.Equal("application/zip", first!.ContentType);
            Assert.Equal(first.Sha256, second!.Sha256);
            using var zip = ZipFile.OpenRead(first.PathName);
            Assert.Contains(zip.Entries, x => x.FullName == "project.psl");
            Assert.Contains(zip.Entries, x => x.FullName == "resources/map.txt");
        }
        finally { Directory.Delete(Path.GetDirectoryName(root)!, true); }
    }

    [Fact]
    public async Task LargeFileOverOldTwentyMegabyteLimitIsPrepared()
    {
        var root = Path.Combine(Path.GetTempPath(), "finder-qr-" + Guid.NewGuid().ToString("N"), "ПО");
        var folder = Path.Combine(root, "controller", "v1"); Directory.CreateDirectory(folder);
        try
        {
            await using (var file = File.Create(Path.Combine(folder, "large.bin"))) file.SetLength(21L * 1024 * 1024);
            using var payload = await FirmwareBinaryQrPayload.PrepareAsync(new FwVersionRecord { DiskPath = folder, Filename = "large.bin" }, root);
            Assert.NotNull(payload);
            Assert.Equal(21L * 1024 * 1024, new FileInfo(payload!.PathName).Length);
        }
        finally { Directory.Delete(Path.GetDirectoryName(root)!, true); }
    }

    private sealed class Store : FirmwareBinaryQr.IFileStore
    {
        public readonly Dictionary<string, byte[]> Bytes = new();
        private readonly Dictionary<string, (string revision, bool placeholder)> _meta = new();
        public bool ChangeBeforeReplace;
        public Task<FirmwareBinaryQr.StoredObject?> ReadAsync(string key, CancellationToken ct) =>
            Task.FromResult(_meta.TryGetValue(key, out var value)
                ? new FirmwareBinaryQr.StoredObject(value.revision, value.placeholder) : null);
        public Task<bool> CreateIfMissingAsync(string key, byte[] bytes, string contentType, CancellationToken ct)
        {
            if (Bytes.ContainsKey(key)) return Task.FromResult(false);
            Bytes[key] = bytes; _meta[key] = (Tag(bytes), true); return Task.FromResult(true);
        }
        public Task<bool> ReplaceIfRevisionAsync(string key, string revision, byte[] bytes, string contentType, CancellationToken ct)
        {
            if (ChangeBeforeReplace) { Bytes[key] = Encoding.UTF8.GetBytes("newer"); _meta[key] = ("2", false); }
            if (!_meta.TryGetValue(key, out var current) || current.revision != revision) return Task.FromResult(false);
            Bytes[key] = bytes; _meta[key] = (Tag(bytes), contentType == "text/plain"); return Task.FromResult(true);
        }
        private static string Tag(byte[] bytes) => "\"" + Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant() + "\"";
        public void OverwriteExternally(string key, byte[] bytes) { Bytes[key] = bytes; _meta[key] = (Tag(bytes), false); }
        public async Task<bool> ReplaceFileIfRevisionAsync(string key, string revision, string localPath,
            string sha256Hex, string downloadName, string contentType, CancellationToken ct) =>
            await ReplaceIfRevisionAsync(key, revision, await File.ReadAllBytesAsync(localPath, ct), contentType, ct);
    }
}
