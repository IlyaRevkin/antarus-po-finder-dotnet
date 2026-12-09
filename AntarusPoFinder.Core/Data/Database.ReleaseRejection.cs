using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Core.Data;

public partial class Database
{
    // Надгробие остаётся для обмена. Только этот вид удаления разрешает повторную выдачу SW,
    // в том числе когда после него уже успели выдать номера больше этого.
    public const string ReleaseRejectedStatus = "release_rejected";

    public List<FwVersionRecord> GetModerationRejectionGroup(IEnumerable<int> versionIds)
    {
        var ids = versionIds.ToHashSet();
        if (ids.Count == 0) throw new InvalidOperationException("Не выбрана версия для отказа.");
        var rows = GetFwVersions(includeArchived: true, includeRolledBack: true);
        if (!ids.IsSubsetOf(rows.Select(r => r.Id!.Value)))
            throw new InvalidOperationException("Состав модерации изменился. Обновите список.");
        var group = ModerationQueue.Group(rows).Where(g => g.Ids.Any(ids.Contains))
            .SelectMany(g => g.Records).ToList();
        if (group.Any(r => r.Released))
            throw new InvalidOperationException("В группе есть выпущенная версия. Отказ в релизе невозможен.");
        return group;
    }

    /// <summary>Отказ всей связной группе, включая конфигурации и родичей вне видимой очереди.
    /// Состояние и надгробия записываются атомарно. Файлы убирает ModerationRejection до этой записи.</summary>
    public List<int> RejectModerationGroup(IEnumerable<int> versionIds)
    {
        Exec("SAVEPOINT reject_release");
        try
        {
            var group = GetModerationRejectionGroup(versionIds);
            var at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fffffff");
            foreach (var row in group)
                SetReleaseRejected(row.Id!.Value, at);
            Exec("RELEASE reject_release");
            return group.Select(r => r.Id!.Value).ToList();
        }
        catch
        {
            Exec("ROLLBACK TO reject_release");
            Exec("RELEASE reject_release");
            throw;
        }
    }

    private void SetReleaseRejected(int id, string at) => ExecuteNonQuery("""
        UPDATE fw_versions SET status=@st, deleted_at=@at, manual_current=0 WHERE id=@id
        """, cmd =>
    {
        cmd.Parameters.AddWithValue("@st", ReleaseRejectedStatus);
        cmd.Parameters.AddWithValue("@at", at);
        cmd.Parameters.AddWithValue("@id", id);
    });

    private Dictionary<int, string> GetRejectedNumbers(int subtypeId, int controllerId, int hwVersion)
    {
        var result = new Dictionary<int, string>();
        using var r = ExecuteReader("""
            SELECT sw_version, MAX(deleted_at) AS rejected_at FROM fw_versions
            WHERE subtype_id=@s AND controller_id=@c AND hw_version=@h AND is_opc=0
              AND status=@st AND deleted_at<>'' GROUP BY sw_version
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@s", subtypeId);
            cmd.Parameters.AddWithValue("@c", controllerId);
            cmd.Parameters.AddWithValue("@h", hwVersion);
            cmd.Parameters.AddWithValue("@st", ReleaseRejectedStatus);
        });
        while (r.Read()) result[r.GetInt32(0)] = r.GetString(1);
        return result;
    }

    private bool ReservationNumberWasFreed(FwVersionReservation reservation)
    {
        var rejectedAt = ExecuteScalar("""
            SELECT MAX(deleted_at) FROM fw_versions
            WHERE subtype_id=@s AND controller_id=@c AND hw_version=@h AND is_opc=0 AND status=@st AND deleted_at<>''
              AND (version_raw=@v OR id=@fw)
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@s", reservation.SubtypeId);
            cmd.Parameters.AddWithValue("@c", reservation.ControllerId);
            cmd.Parameters.AddWithValue("@h", reservation.HwVersion);
            cmd.Parameters.AddWithValue("@st", ReleaseRejectedStatus);
            cmd.Parameters.AddWithValue("@v", reservation.VersionRaw);
            cmd.Parameters.AddWithValue("@fw", reservation.FulfilledFwVersionId ?? -1);
        }) as string;
        return rejectedAt is not null && string.CompareOrdinal(reservation.ReservedAt, rejectedAt) <= 0;
    }

    private HashSet<int> GetBlockingReservedNumbers(int subtypeId, int controllerId, int hwVersion)
    {
        var result = new HashSet<int>();
        using var r = ExecuteReader("""
            SELECT res.version_raw, res.reserved_at,
              (SELECT MAX(fv.deleted_at) FROM fw_versions fv
               WHERE fv.subtype_id=res.subtype_id AND fv.controller_id=res.controller_id
                 AND fv.hw_version=res.hw_version AND fv.is_opc=0 AND fv.status=@st AND fv.deleted_at<>''
                 AND (fv.version_raw=res.version_raw OR fv.id=res.fulfilled_fw_version_id)) AS rejected_at
            FROM fw_version_reservations res
            WHERE res.subtype_id=@s AND res.controller_id=@c AND res.hw_version=@h
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@s", subtypeId);
            cmd.Parameters.AddWithValue("@c", controllerId);
            cmd.Parameters.AddWithValue("@h", hwVersion);
            cmd.Parameters.AddWithValue("@st", ReleaseRejectedStatus);
        });
        while (r.Read())
        {
            var sw = FwVersionNumber.Parse(r.GetString(0))?.SwVersion;
            if (sw is int n && (r.IsDBNull(2)
                || string.CompareOrdinal(r.GetString(1), r.GetString(2)) > 0)) result.Add(n);
        }
        return result;
    }

    private bool CanImportReissuedReservation(int subtypeId, int controllerId, ExportedReservation reservation)
    {
        var sw = FwVersionNumber.Parse(reservation.VersionRaw)?.SwVersion;
        if (sw is not int n || !GetRejectedNumbers(subtypeId, controllerId, reservation.HwVersion)
                .TryGetValue(n, out var at) || string.CompareOrdinal(reservation.ReservedAt, at) <= 0)
            return false;
        var latest = ExecuteScalar("""
            SELECT MAX(reserved_at) FROM fw_version_reservations
            WHERE subtype_id=@s AND controller_id=@c AND hw_version=@h AND version_raw=@v
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@s", subtypeId);
            cmd.Parameters.AddWithValue("@c", controllerId);
            cmd.Parameters.AddWithValue("@h", reservation.HwVersion);
            cmd.Parameters.AddWithValue("@v", reservation.VersionRaw);
        }) as string;
        return latest is null || string.CompareOrdinal(reservation.ReservedAt, latest) > 0;
    }

    // Надгробие отказа несёт и освобождение номера, поэтому сохраняется даже на машине,
    // которая саму отклонённую загрузку не видела. Сопоставление строго по sync_id: новый файл
    // с повторно выданным номером — другая запись, старый отказ не должен удалять его.
    private void ImportReleaseRejections(IEnumerable<ExportedFwVersion> versions, ImportCounts counts,
        bool apply, Dictionary<string, int> subtypeSyncToId, Dictionary<string, int> controllerSyncToId)
    {
        foreach (var fv in versions.Where(v => v.Status == ReleaseRejectedStatus
                     && v.DeletedAt.Length > 0 && v.SyncId.Length > 0))
        {
            var sub = ResolveId("equipment_subtypes", fv.SubtypeSyncId, subtypeSyncToId, "name", fv.SubtypeName, fv.GroupName);
            var ctrl = ResolveId("controller_models", fv.ControllerSyncId, controllerSyncToId, "name", fv.CtrlName);
            if (sub is null || ctrl is null) continue;
            int? id = null;
            string deleted = "", disk = "", hmi = "", status = "";
            using (var r = ExecuteReader("SELECT id, deleted_at, disk_path, hmi_path, status FROM fw_versions WHERE sync_id=@sy",
                       cmd => cmd.Parameters.AddWithValue("@sy", fv.SyncId)))
                if (r.Read())
                {
                    id = r.GetInt32(0); deleted = r.GetString(1); disk = r.GetString(2); hmi = r.GetString(3);
                    status = GetString(r, "status");
                }
            if (deleted.Length > 0 && status == ReleaseRejectedStatus) continue;
            if (!apply)
            {
                // Существующую строку сосчитает обычный проход fw_versions ниже.
                if (id is null) counts.FwVersionsRemoved++;
                continue;
            }
            if (id is null)
                id = AddFwVersion(new FwVersionRecord
                {
                    SubtypeId = sub.Value, ControllerId = ctrl.Value, HwVersion = fv.HwVersion,
                    SwVersion = fv.SwVersion, EqPrefix = fv.EqPrefix, SubPrefix = fv.SubPrefix,
                    VersionRaw = fv.VersionRaw, DtStr = fv.DtStr, SyncId = fv.SyncId,
                    ConfigName = fv.ConfigName, CopyOf = fv.CopyOf, Execution = fv.Execution,
                    IsOpc = fv.IsOpc != 0, DiskPath = fv.DiskPath, HmiPath = fv.HmiPath,
                });
            else if (deleted.Length == 0)
                MirrorFwTombstone(id.Value, disk, hmi, fv.VersionRaw);
            SetReleaseRejected(id.Value, fv.DeletedAt);
            counts.FwVersionsRemoved++;
        }
    }
}
