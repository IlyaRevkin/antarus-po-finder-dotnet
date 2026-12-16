using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

public class InstructionSnapshotCorrectionTests
{
    private sealed class Store : InstructionSnapshotCorrection.IStore
    {
        public readonly Dictionary<string, InstructionSnapshotCorrection.ObjectValue> Items = new();
        public bool BreakBackup; public bool Race; public int Replaces;
        public Task<InstructionSnapshotCorrection.ObjectValue?> ReadAsync(string key, CancellationToken ct)
        {
            if (!Items.TryGetValue(key, out var item)) return Task.FromResult<InstructionSnapshotCorrection.ObjectValue?>(null);
            return Task.FromResult<InstructionSnapshotCorrection.ObjectValue?>(BreakBackup && key.Contains(".history/") ? item with { Bytes = Array.Empty<byte>() } : item);
        }
        public Task<bool> CreateAsync(string key, byte[] bytes, CancellationToken ct) => Task.FromResult(Items.TryAdd(key, new(bytes, "backup")));
        public Task<bool> ReplaceAsync(string key, string revision, byte[] bytes, CancellationToken ct)
        {
            Replaces++;
            if (Race || !Items.TryGetValue(key, out var old) || old.Revision != revision) return Task.FromResult(false);
            Items[key] = new(bytes, "new"); return Task.FromResult(true);
        }
    }
    private static readonly Dictionary<string, byte[]> Pdfs = new();
    private static byte[] Pdf(string text)
    {
        if (Pdfs.TryGetValue(text, out var existing)) return existing;
        using var doc = new PdfSharp.Pdf.PdfDocument();
        doc.Info.Title = text; doc.AddPage();
        using var stream = new System.IO.MemoryStream(); doc.Save(stream, false);
        return Pdfs[text] = stream.ToArray();
    }

    [Fact]
    public async Task SavesAndVerifiesPriorVersionBeforeUpdatingStableAddress()
    {
        var s = new Store(); s.Items["instruction.pdf"] = new(Pdf("old"), "etag");
        var result = await InstructionSnapshotCorrection.CorrectAsync(s, "instruction.pdf", Pdf("new"));
        Assert.True(result.Ok); Assert.True(result.BackupVerified); Assert.NotNull(result.BackupKey);
        Assert.Equal(Pdf("old"), s.Items[result.BackupKey!].Bytes);
        Assert.Equal(Pdf("new"), s.Items["instruction.pdf"].Bytes);
    }

    [Fact]
    public async Task RefusesChangeWhenBackupDiffersOrConcurrentEditOccurs()
    {
        var broken = new Store { BreakBackup = true }; broken.Items["x.pdf"] = new(Pdf("old"), "etag");
        var b = await InstructionSnapshotCorrection.CorrectAsync(broken, "x.pdf", Pdf("new"));
        Assert.False(b.Ok); Assert.False(b.BackupVerified); Assert.Equal(0, broken.Replaces);
        var race = new Store { Race = true }; race.Items["x.pdf"] = new(Pdf("old"), "etag");
        var r = await InstructionSnapshotCorrection.CorrectAsync(race, "x.pdf", Pdf("new"));
        Assert.False(r.Ok); Assert.True(r.BackupVerified); Assert.Equal(Pdf("old"), race.Items["x.pdf"].Bytes);
    }

    [Fact]
    public void OnlyTestPrefixCanBeMappedFromPublicUrl()
    {
        var s = new S3Settings("https://example.test", "bucket", "r", "company/new", "a", "s", "https://cdn.test", true);
        var key = "company/new/ПО/инструкция.pdf";
        Assert.Equal(key, InstructionSnapshotCorrection.KeyForPublicUrl(s, S3Client.PublicUrl(s, key)));
        Assert.Null(InstructionSnapshotCorrection.KeyForPublicUrl(s, "https://cdn.test/company/other/doc.pdf"));
        Assert.Null(InstructionSnapshotCorrection.KeyForPublicUrl(s, "https://elsewhere.test/company/new/doc.pdf"));
    }
}
