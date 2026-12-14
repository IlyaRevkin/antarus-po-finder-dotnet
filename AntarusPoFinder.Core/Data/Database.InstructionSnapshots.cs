using System;
using System.Collections.Generic;

namespace AntarusPoFinder.Core.Data;

public partial class Database
{
    /// <summary>Локальный журнал подтверждённых публикаций. Исторический адрес нельзя выводить
    /// из текущего пути документа: напечатанные ранее QR продолжают ссылаться на старый объект.
    /// Метка qr_candidate означает только ранее построенный QR: факт печати и наличие файла не доказаны.</summary>
    public sealed record InstructionSnapshot(string VersionSyncId, string Url, string SourcePath, string PublishedAt, string Evidence = "published");
    public sealed record InstructionBinding(string VersionSyncId, string Url, string CabinetId, string RecordedAt);

    private void EnsureInstructionSnapshots() => ExecuteNonQuery("""
        CREATE TABLE IF NOT EXISTS instruction_publication_snapshots (
            version_sync_id TEXT NOT NULL,
            url TEXT NOT NULL,
            source_path TEXT NOT NULL,
            published_at TEXT NOT NULL,
            evidence TEXT NOT NULL DEFAULT 'published',
            PRIMARY KEY (version_sync_id, url)
        )
        """);

    private void EnsureInstructionSnapshotColumns()
    {
        EnsureInstructionSnapshots();
        AddColumnsIfMissing("instruction_publication_snapshots", ("evidence", "TEXT NOT NULL DEFAULT 'published'"));
        ExecuteNonQuery("""
            CREATE TABLE IF NOT EXISTS instruction_cabinet_bindings (
                version_sync_id TEXT NOT NULL, url TEXT NOT NULL, cabinet_id TEXT NOT NULL, recorded_at TEXT NOT NULL,
                PRIMARY KEY(version_sync_id, url, cabinet_id)
            )
            """);
    }

    public void RecordInstructionSnapshot(string versionSyncId, string url, string sourcePath, DateTimeOffset publishedAt)
    {
        if (string.IsNullOrWhiteSpace(versionSyncId)) throw new ArgumentException("У версии нет переносимого идентификатора.", nameof(versionSyncId));
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Нужна публичная HTTPS-ссылка на инструкцию.", nameof(url));
        EnsureInstructionSnapshotColumns();
        InsertInstructionSnapshot(new InstructionSnapshot(versionSyncId, url, sourcePath ?? "", publishedAt.ToUniversalTime().ToString("O"), "published"));
    }

    private void InsertInstructionSnapshot(InstructionSnapshot snapshot)
    {
        ExecuteNonQuery("""
            INSERT INTO instruction_publication_snapshots(version_sync_id, url, source_path, published_at, evidence)
            VALUES (@v, @u, @p, @t, @e)
            ON CONFLICT(version_sync_id, url) DO UPDATE SET
                evidence = CASE WHEN evidence = 'published' OR excluded.evidence = 'published' THEN 'published' ELSE 'qr_candidate' END
            """, cmd => {
                cmd.Parameters.AddWithValue("@v", snapshot.VersionSyncId);
                cmd.Parameters.AddWithValue("@u", snapshot.Url);
                cmd.Parameters.AddWithValue("@p", snapshot.SourcePath);
                cmd.Parameters.AddWithValue("@t", snapshot.PublishedAt);
                cmd.Parameters.AddWithValue("@e", snapshot.Evidence);
            });
    }

    public List<InstructionSnapshot> GetInstructionSnapshots(string versionSyncId)
    {
        var result = new List<InstructionSnapshot>();
        if (string.IsNullOrWhiteSpace(versionSyncId)) return result;
        EnsureInstructionSnapshotColumns();
        using var r = ExecuteReader("""
            SELECT version_sync_id, url, source_path, published_at, evidence
            FROM instruction_publication_snapshots WHERE version_sync_id = @v
            ORDER BY published_at DESC, url
            """, cmd => cmd.Parameters.AddWithValue("@v", versionSyncId));
        while (r.Read()) result.Add(new InstructionSnapshot(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)));
        return result;
    }

    public List<InstructionSnapshot> GetAllInstructionSnapshots()
    {
        EnsureInstructionSnapshotColumns();
        var result = new List<InstructionSnapshot>();
        using var r = ExecuteReader("SELECT version_sync_id, url, source_path, published_at, evidence FROM instruction_publication_snapshots ORDER BY version_sync_id, url");
        while (r.Read()) result.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)));
        return result;
    }

    public void MergeInstructionSnapshot(InstructionSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.VersionSyncId) || !Uri.TryCreate(snapshot.Url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps ||
            !DateTimeOffset.TryParse(snapshot.PublishedAt, out _) || snapshot.Evidence is not ("published" or "qr_candidate")) return;
        EnsureInstructionSnapshotColumns();
        // Локальные пути другой машины не переносим.
        InsertInstructionSnapshot(snapshot with { SourcePath = "" });
    }

    public void RecordInstructionBinding(string syncId, string url, string cabinetId, DateTimeOffset recordedAt)
    {
        if (string.IsNullOrWhiteSpace(syncId) || string.IsNullOrWhiteSpace(cabinetId) || cabinetId.Trim().Length > 256 ||
            cabinetId.Any(char.IsControl) || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Укажите идентификатор шкафа и корректную ссылку инструкции.");
        EnsureInstructionSnapshotColumns();
        ExecuteNonQuery("""
            INSERT OR IGNORE INTO instruction_cabinet_bindings(version_sync_id, url, cabinet_id, recorded_at)
            VALUES(@v, @u, @c, @t)
            """, cmd => {
                cmd.Parameters.AddWithValue("@v", syncId); cmd.Parameters.AddWithValue("@u", url);
                cmd.Parameters.AddWithValue("@c", cabinetId.Trim()); cmd.Parameters.AddWithValue("@t", recordedAt.ToUniversalTime().ToString("O"));
            });
    }

    public List<InstructionBinding> GetInstructionBindings(string? versionSyncId = null)
    {
        EnsureInstructionSnapshotColumns();
        var result = new List<InstructionBinding>();
        using var r = ExecuteReader("""
            SELECT version_sync_id, url, cabinet_id, recorded_at FROM instruction_cabinet_bindings
            WHERE @v = '' OR version_sync_id = @v ORDER BY recorded_at, cabinet_id
            """, cmd => cmd.Parameters.AddWithValue("@v", versionSyncId ?? ""));
        while (r.Read()) result.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)));
        return result;
    }

    public int ImportKnownInstructionQrLinks()
    {
        var imported = 0;
        var records = GetFwQrCodes();
        foreach (var qr in records.Values) if (RememberInstructionQrCandidate(qr)) imported++;
        return imported;
    }

    private bool RememberInstructionQrCandidate(FwQrCode? qr)
    {
        if (qr is null) return false;
        var syncId = qr.SyncId;
        if (string.IsNullOrWhiteSpace(syncId)) syncId = GetFwVersionById(qr.FwVersionId)?.SyncId ?? "";
        if (qr.Kind != "url" || string.IsNullOrWhiteSpace(syncId) || !Uri.TryCreate(qr.Payload, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps ||
            !DateTimeOffset.TryParse(qr.BuiltAt, out var builtAt)) return false;
        EnsureInstructionSnapshotColumns();
        InsertInstructionSnapshot(new(syncId, qr.Payload, qr.SourcePath, builtAt.ToUniversalTime().ToString("O"), "qr_candidate"));
        return true;
    }
}
