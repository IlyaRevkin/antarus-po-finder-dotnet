using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class ReleaseModerationChangesTests
{
    private sealed class Fixture : IDisposable
    {
        public readonly TempDb File = new();
        public readonly Database Db;
        public readonly EquipmentSubType Sub;
        public readonly int Ctrl;
        public Fixture()
        {
            Db = new Database(File.Path);
            var group = Db.GetAllEquipmentGroups().First(g => g.Name == "НГР");
            Sub = Db.GetSubtypesForGroup(group.Id!.Value).First(s => s.Name == "XL");
            Ctrl = Db.GetAllModifications().First(m => m.ControllerName == "SMH4").ControllerId;
        }
        public int Add(int sw, bool released = false, string tags = "", string execution = "",
            string path = "", string copyOf = "", string config = "", int? subtype = null, int hw = 1,
            bool opc = false)
        {
            var id = Db.AddFwVersion(new FwVersionRecord
            {
                SubtypeId = subtype ?? Sub.Id!.Value, ControllerId = Ctrl,
                EqPrefix = 2, SubPrefix = 1, HwVersion = hw, SwVersion = sw,
                VersionRaw = FwVersionNumber.Build(2, 1, hw, sw, includeDate: false).Raw,
                Filename = "fw.psl", Tags = tags, Execution = execution, DiskPath = path,
                CopyOf = copyOf, ConfigName = config, IsOpc = opc,
            });
            if (released) Db.MarkFwVersionReleased(id);
            return id;
        }
        public int Next() => Db.GetNextSwVersion(Sub.Id!.Value, Ctrl, 1);
        public FwVersionReservation Reserve(int? ttl = null) => Db.ReserveNextVersion(
            Sub.Id!.Value, Ctrl, 1, 2, 1, "tester", includeDate: false, ttlHours: ttl);
        public List<HierarchyResult> Search(string query = "XL", bool all = false) =>
            SearchService.Search(Db, query, showAllVersions: all);
        public void Dispose() { Db.Dispose(); File.Dispose(); }
    }

    [Fact]
    public void PendingWithoutRelease_IsStandaloneAndMarked()
    {
        using var f = new Fixture();
        var id = f.Add(1);
        var hit = Assert.Single(f.Search());
        Assert.Equal(id, hit.FwVersionId);
        Assert.True(hit.IsOnModeration);
        Assert.Empty(hit.ModerationVersions);
        Assert.Single(f.Db.GetModerationQueue());
    }

    [Fact]
    public void PendingWithRelease_IsInlineAndDoesNotReplaceReleasedFile()
    {
        using var f = new Fixture();
        var release = f.Add(1, released: true);
        var pending = f.Add(2);
        f.Db.SetLocalFwWeight("XL", pending, 1000);
        var hit = Assert.Single(f.Search());
        Assert.Equal(release, hit.FwVersionId);
        Assert.False(hit.IsOnModeration);
        Assert.Equal(new[] { "2.1.0001.0002" }, hit.ModerationVersions);
        Assert.Equal(pending, Assert.Single(f.Db.GetModerationQueue()).Primary.Id);
    }

    [Fact]
    public void PendingOnlyTag_StillUsesExistingReleaseCard()
    {
        using var f = new Fixture();
        var release = f.Add(1, released: true);
        f.Add(2, tags: "уникальныйтег");
        var hit = Assert.Single(f.Search("уникальныйтег"));
        Assert.Equal(release, hit.FwVersionId);
        Assert.Single(hit.ModerationVersions);
    }

    [Fact]
    public void ReleaseOnlyTag_AlsoShowsPendingSuccessor()
    {
        using var f = new Fixture();
        var release = f.Add(1, released: true, tags: "старыйтег");
        f.Add(2);
        var hit = Assert.Single(f.Search("старыйтег"));
        Assert.Equal(release, hit.FwVersionId);
        Assert.Single(hit.ModerationVersions);
    }

    [Fact]
    public void AllVersions_KeepsReleaseHistoryAndPendingInline()
    {
        using var f = new Fixture();
        f.Add(1, released: true);
        var release = f.Add(2, released: true);
        f.Add(3);
        var hits = f.Search(all: true);
        Assert.Equal(2, hits.Count);
        Assert.Single(hits.Single(h => h.FwVersionId == release).ModerationVersions);
        Assert.All(hits, h => Assert.False(h.IsOnModeration));
    }

    [Fact]
    public void MultiplePendingVersions_AreAllVisibleUnderRelease()
    {
        using var f = new Fixture();
        f.Add(1, released: true);
        f.Add(2);
        f.Add(3);
        Assert.Equal(2, Assert.Single(f.Search()).ModerationVersions.Count);
        // Снимок индекса не хранит приклеенные подписи между запросами.
        Assert.Equal(2, Assert.Single(f.Search()).ModerationVersions.Count);
    }

    [Fact]
    public void DifferentExecutionAndOpc_DoNotBecomeInlineVersionsOfAnotherFirmware()
    {
        using var f = new Fixture();
        f.Add(1, released: true, execution: "2 насоса");
        f.Add(2, execution: "3 насоса");
        f.Add(1, opc: true);
        var hits = f.Search();
        Assert.Equal(3, hits.Count);
        Assert.Equal(2, hits.Count(h => h.IsOnModeration));
        Assert.All(hits, h => Assert.Empty(h.ModerationVersions));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rejection_FreesNumberBelowMax_WithOrWithoutFulfilledReservation(bool reserved)
    {
        using var f = new Fixture();
        var reservation = reserved ? f.Reserve() : null;
        var rejected = f.Add(1);
        if (reservation is not null) f.Db.FulfillReservation(reservation.Id!.Value, rejected);
        f.Add(2, released: true);
        f.Db.RejectModerationGroup(new[] { rejected });
        Assert.Equal(1, f.Next());
        Assert.Empty(f.Db.GetModerationQueue());
        Assert.DoesNotContain(f.Search(), h => h.IsOnModeration || h.ModerationVersions.Count > 0);
        var next = f.Reserve();
        Assert.Equal(1, FwVersionNumber.Parse(next.VersionRaw)!.SwVersion);
        Assert.Equal(3, f.Next());
        f.Db.CancelReservation(next.Id!.Value);
        Assert.Equal(3, f.Next()); // Обычная отмена НОВОГО резерва не освобождает номер.
        Assert.All(f.Db.ExportFwVersions().Where(v => v.Status == Database.ReleaseRejectedStatus),
            v => { Assert.Equal(0, v.Released); Assert.NotEmpty(v.DeletedAt); });
    }

    [Fact]
    public void OpenOldReservation_IsRemovedFromPickersAfterRejection()
    {
        using var f = new Fixture();
        f.Reserve();
        var id = f.Add(1);
        f.Db.RejectModerationGroup(new[] { id });
        Assert.Empty(f.Db.GetActiveReservations(f.Sub.Id!.Value, f.Ctrl, 1));
        Assert.Empty(f.Db.GetAllOpenReservations());
        Assert.Equal(1, f.Next());
    }

    [Fact]
    public void UnrelatedReservationWithSameSwAndDifferentRaw_IsNotFreed()
    {
        using var f = new Fixture();
        f.Reserve();
        var id = f.Add(1);
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={f.File.Path}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE fw_version_reservations SET version_raw=version_raw || '.20260101_1200'";
            cmd.ExecuteNonQuery();
        }
        f.Db.RejectModerationGroup(new[] { id });
        Assert.Single(f.Db.GetAllOpenReservations());
        Assert.Equal(2, f.Next());
    }

    [Fact]
    public void OpcRejection_DoesNotFreeStandardFirmwareReservation()
    {
        using var f = new Fixture();
        f.Reserve();
        var id = f.Add(1, opc: true);
        f.Db.RejectModerationGroup(new[] { id });
        Assert.Single(f.Db.GetAllOpenReservations());
        Assert.Equal(2, f.Next());
    }

    [Fact]
    public void OtherVersionReferencingFolder_PreservesSharedFiles()
    {
        using var f = new Fixture();
        using var root = new TempRoot();
        var file = Path.Combine(root.Path, "fw.psl");
        File.WriteAllText(file, "fw");
        var id = f.Add(1, path: root.Path);
        f.Add(2, path: root.Path, released: true);
        ModerationRejection.Reject(f.Db, new[] { id });
        Assert.True(File.Exists(file));
        Assert.Single(f.Db.GetFwVersions());
    }

    [Fact]
    public void ReissuedReservation_TtlStillExpiresAndNumberStaysOccupied()
    {
        using var f = new Fixture();
        var id = f.Add(1);
        f.Db.RejectModerationGroup(new[] { id });
        var reserve = f.Reserve(ttl: 1);
        Assert.NotEmpty(reserve.ExpiresAt);
        Assert.Equal(1, f.Db.ExpireStaleReservations("2099-01-01 00:00:00"));
        Assert.Equal(2, f.Next());
    }

    [Fact]
    public void TransitiveFamilyAndConfigurations_AreRejectedTogether_UnrelatedNumberSurvives()
    {
        using var f = new Fixture();
        var a = f.Add(1, path: "shared");
        var b = f.Add(1, path: "shared", config: "вариант");
        var sub = f.Db.GetSubtypesForGroup(f.Sub.GroupId).First(s => s.Id != f.Sub.Id).Id!.Value;
        var c = f.Add(4, path: "copy", copyOf: f.Db.GetFwVersionSyncId(b), subtype: sub);
        var unrelated = f.Add(1, path: "another", execution: "другое");
        var ids = f.Db.RejectModerationGroup(new[] { a });
        Assert.Equal(new[] { a, b, c }, ids.OrderBy(i => i));
        Assert.Equal(unrelated, Assert.Single(f.Db.GetFwVersions()).Id);
        Assert.Equal(2, f.Next()); // Совпавший SW другой самостоятельной версии занят.
        Assert.Equal(4, f.Db.GetNextSwVersion(sub, f.Ctrl, 1));
    }

    [Fact]
    public void RelatedReleasedRecord_BlocksEntireRejection()
    {
        using var f = new Fixture();
        var a = f.Add(1, path: "shared");
        f.Add(1, path: "shared", config: "вариант", released: true);
        Assert.Throws<InvalidOperationException>(() => f.Db.RejectModerationGroup(new[] { a }));
        Assert.Equal(2, f.Db.GetFwVersions().Count);
        Assert.Equal(2, f.Next());
    }

    [Fact]
    public void DiskCleanup_RemovesRejectedFiles_PreservesInheritedHmi()
    {
        using var f = new Fixture();
        using var root = new TempRoot();
        var dir = Path.Combine(root.Path, "rejected");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "fw.psl"), "fw");
        var id = f.Add(1, path: dir);
        var hmi = Path.Combine(root.Path, "previous_hmi");
        File.WriteAllText(hmi, "panel");
        // Имитируем унаследованный HMI, как после обычной загрузки без обновления панели.
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={f.File.Path}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE fw_versions SET hmi_path=@h WHERE id=@id";
            cmd.Parameters.AddWithValue("@h", hmi); cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }
        ModerationRejection.Reject(f.Db, new[] { id });
        Assert.False(Directory.Exists(dir));
        Assert.True(File.Exists(hmi));
        Assert.Equal(1, f.Next());
    }

    [Fact]
    public void LockedFile_BlocksRejectionAndNumberRelease()
    {
        using var f = new Fixture();
        using var root = new TempRoot();
        var id = f.Add(1, path: root.Path);
        using var locked = new FileStream(Path.Combine(root.Path, "fw.psl"), FileMode.Create,
            FileAccess.ReadWrite, FileShare.None);
        Assert.ThrowsAny<IOException>(() => ModerationRejection.Reject(f.Db, new[] { id }));
        Assert.Single(f.Db.GetModerationQueue());
        Assert.Equal(2, f.Next());
    }

    [Fact]
    public void RejectionAndReissuedReservation_SurviveSyncAndStaleSnapshots()
    {
        using var f = new Fixture();
        using var fileB = new TempDb();
        using var b = new Database(fileB.Path);
        var reserve = f.Reserve();
        var old = f.Add(1);
        f.Db.FulfillReservation(reserve.Id!.Value, old);
        var before = f.Db.ExportHierarchyData();
        b.ImportHierarchyData(before);
        f.Db.RejectModerationGroup(new[] { old });
        f.Db.RecordModerationDecision(old, "tester");
        var rejected = f.Db.ExportHierarchyData();
        b.ImportHierarchyData(rejected);
        var subB = b.GetAllEquipmentSubtypes().Single(s => s.Name == f.Sub.Name && s.GroupId == f.Sub.GroupId);
        Assert.Equal(1, b.GetNextSwVersion(subB.Id!.Value, f.Ctrl, 1));
        Assert.Empty(b.GetModerationQueue());
        var next = f.Reserve();
        var replacement = f.Add(1);
        f.Db.FulfillReservation(next.Id!.Value, replacement);
        b.ImportHierarchyData(f.Db.ExportHierarchyData());
        b.ImportHierarchyData(rejected);
        b.ImportHierarchyData(before);
        var live = Assert.Single(b.GetFwVersions());
        Assert.Equal(f.Db.GetFwVersionSyncId(replacement), live.SyncId);
        Assert.Equal(2, b.GetNextSwVersion(subB.Id.Value, f.Ctrl, 1));
    }

    [Fact]
    public void RejectionArrivingBeforeUpload_PreservesFreeNumberOnFreshMachine()
    {
        using var f = new Fixture();
        var id = f.Add(1);
        f.Db.RejectModerationGroup(new[] { id });
        f.Add(3, released: true);
        using var fileB = new TempDb();
        using var b = new Database(fileB.Path);
        b.ImportHierarchyData(f.Db.ExportHierarchyData());
        Assert.Equal(1, b.GetNextSwVersion(f.Sub.Id!.Value, f.Ctrl, 1));
        Assert.Single(b.GetFwVersions());
    }

    [Fact]
    public void ExplicitRejection_OverridesEarlierOrdinaryDeletionOnReceiver()
    {
        using var f = new Fixture();
        using var fileB = new TempDb();
        using var b = new Database(fileB.Path);
        var id = f.Add(1);
        f.Add(3, released: true);
        b.ImportHierarchyData(f.Db.ExportHierarchyData());
        var local = b.GetFwVersions().Single(v => v.SwVersion == 1).Id!.Value;
        b.TombstoneFwVersion(local);
        Assert.Equal(4, b.GetNextSwVersion(f.Sub.Id!.Value, f.Ctrl, 1));
        f.Db.RejectModerationGroup(new[] { id });
        b.ImportHierarchyData(f.Db.ExportHierarchyData());
        Assert.Equal(1, b.GetNextSwVersion(f.Sub.Id.Value, f.Ctrl, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReissuedOpenReservation_SynchronizesAfterOldReservationWasClosed(bool freshReceiver)
    {
        using var f = new Fixture();
        using var fileB = new TempDb();
        using var b = new Database(fileB.Path);
        f.Reserve();
        var old = f.Add(1);
        if (!freshReceiver)
        {
            b.ImportHierarchyData(f.Db.ExportHierarchyData());
            var localReserve = Assert.Single(b.GetAllOpenReservations());
            b.FulfillReservation(localReserve.Id!.Value, Assert.Single(b.GetFwVersions()).Id!.Value);
        }
        f.Db.RejectModerationGroup(new[] { old });
        var snapshot = f.Db.ExportHierarchyData();
        var next = f.Reserve();
        b.ImportHierarchyData(f.Db.ExportHierarchyData());
        b.ImportHierarchyData(snapshot); // Старый отказ не снимает новый резерв.
        var open = Assert.Single(b.GetAllOpenReservations());
        Assert.Equal(next.ReservedAt, open.ReservedAt);
        Assert.Equal(2, b.GetNextSwVersion(open.SubtypeId, open.ControllerId, open.HwVersion));
    }
}
