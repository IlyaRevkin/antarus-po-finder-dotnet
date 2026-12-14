using System;
using System.IO;
using System.Linq;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using Xunit;

namespace AntarusPoFinder.Tests;

public class InstructionSnapshotsTests
{
    [Fact]
    public void RebuiltOrPrunedQrIsPreservedAsCandidateWithoutClaimingPrint()
    {
        var dir = Path.Combine(Path.GetTempPath(), "finder-old-qr-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            using var db = new Database(Path.Combine(dir, "history.db"));
            var group = db.GetAllEquipmentGroups().First(g => g.Name == "НГР");
            var sub = db.GetSubtypesForGroup(group.Id!.Value).First(s => s.Name == "КНС");
            var ctrl = db.GetAllModifications().First(m => m.ControllerName == "SMH4");
            var id = db.AddFwVersion(new FwVersionRecord { SubtypeId = sub.Id!.Value, ControllerId = ctrl.ControllerId,
                HwVersion = ctrl.HwVersion, SwVersion = 1, VersionRaw = "2.1.0004.0001" });
            db.SaveFwQrCode(id, "sync-one", "https://example.test/old.pdf", "url", "", "old.docx", "one");
            db.SaveFwQrCode(id, "sync-one", "https://example.test/new.pdf", "url", "", "new.docx", "two");
            var found = Assert.Single(db.GetInstructionSnapshots("sync-one"));
            Assert.Equal("https://example.test/old.pdf", found.Url); Assert.Equal("qr_candidate", found.Evidence);
            db.DeleteFwQrCode(id);
            Assert.Equal(2, db.GetInstructionSnapshots("sync-one").Count);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void PublicationHistoryKeepsOldUrlsAndSeparatesVersions()
    {
        var dir = Path.Combine(Path.GetTempPath(), "finder-instruction-history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var db = new Database(Path.Combine(dir, "history.db"));
            var date = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
            db.RecordInstructionSnapshot("fw-one", "https://example.test/2026-01.pdf", "old.docx", date);
            db.RecordInstructionSnapshot("fw-one", "https://example.test/2026-02.pdf", "new.docx", date.AddDays(1));
            db.RecordInstructionSnapshot("fw-one", "https://example.test/2026-01.pdf", "changed.docx", date.AddDays(2));
            db.RecordInstructionSnapshot("fw-two", "https://example.test/other.pdf", "other.docx", date);
            db.RecordInstructionBinding("fw-one", "https://example.test/2026-01.pdf", "Шкаф 123", date);
            var first = db.GetInstructionSnapshots("fw-one");
            Assert.Equal(2, first.Count);
            Assert.Equal("https://example.test/2026-02.pdf", first[0].Url);
            Assert.Equal("old.docx", first[1].SourcePath);
            Assert.Single(db.GetInstructionSnapshots("fw-two"));
            Assert.Equal("Шкаф 123", Assert.Single(db.GetInstructionBindings("fw-one")).CabinetId);
            Assert.Empty(db.GetInstructionBindings("fw-two"));
            Assert.Throws<ArgumentException>(() => db.RecordInstructionSnapshot("fw-one", "http://example.test/file", "a.docx", date));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
