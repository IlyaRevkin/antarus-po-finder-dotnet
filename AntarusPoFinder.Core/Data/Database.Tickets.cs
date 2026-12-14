using System;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services.RemoteAssist;

namespace AntarusPoFinder.Core.Data;

public partial class Database
{
    private void RememberGrantRevocation(string id)
    {
        var password = ExecuteScalar("SELECT remote_access_password FROM tickets WHERE id=@id", cmd => cmd.Parameters.AddWithValue("@id", id)) as string;
        if (string.IsNullOrWhiteSpace(password)) return;
        var key = Services.TicketStorageSync.GrantRevocationKeyFor(id, password);
        ExecuteNonQuery("INSERT OR IGNORE INTO ticket_remote_revocations(object_key) VALUES(@key)", cmd => cmd.Parameters.AddWithValue("@key", key));
    }

    private void RememberManualRevocation(string id)
    {
        var old = GetTickets().FirstOrDefault(t => t.Id == id);
        if (old is null || !TicketRemoteAccess.HasManualRequest(old)) return;
        var key = Services.TicketStorageSync.RevocationKeyFor(old);
        ExecuteNonQuery("INSERT OR IGNORE INTO ticket_remote_revocations(object_key) VALUES(@key)", cmd => cmd.Parameters.AddWithValue("@key", key));
    }

    public List<string> GetRemoteRevocationKeys()
    {
        var result = new List<string>();
        using var r = ExecuteReader("SELECT object_key FROM ticket_remote_revocations ORDER BY object_key");
        while (r.Read()) result.Add(r.GetString(0));
        return result;
    }

    public void MarkRemoteRevocationPublished(string key) =>
        ExecuteNonQuery("DELETE FROM ticket_remote_revocations WHERE object_key=@key", cmd => cmd.Parameters.AddWithValue("@key", key));
    public bool TicketExists(string id) =>
        ExecuteScalar("SELECT 1 FROM tickets WHERE id=@id", cmd => cmd.Parameters.AddWithValue("@id", id)) is not null;

    /// <summary>Applies a "create" ticket event — a no-op if the ticket already exists locally
    /// (whether created here originally, or a "create" event for it was already applied from an
    /// earlier pull). Tickets never change type/text/author after creation, only status.</summary>
    public void InsertTicketIfMissing(Ticket t)
    {
        if (TicketExists(t.Id))
        {
            if (!string.IsNullOrEmpty(t.RustDeskId))
                ExecuteNonQuery("UPDATE tickets SET rustdesk_id=@rustdesk WHERE id=@id AND rustdesk_id=''", cmd =>
                {
                    cmd.Parameters.AddWithValue("@rustdesk", t.RustDeskId);
                    cmd.Parameters.AddWithValue("@id", t.Id);
                });
            if (!string.IsNullOrEmpty(t.MachineName))
                ExecuteNonQuery("UPDATE tickets SET machine_name=@machine WHERE id=@id AND machine_name=''", cmd =>
                {
                    cmd.Parameters.AddWithValue("@machine", t.MachineName);
                    cmd.Parameters.AddWithValue("@id", t.Id);
                });
            return;
        }
        ExecuteNonQuery("""
            INSERT INTO tickets(id, ticket_type, text, status, created_by, created_by_role, created_at, updated_at,
                                severity, fw_sync_id, fw_label, rustdesk_id, machine_name, remote_access_password, remote_access_expires_at, remote_access_updated_at, manual_request_id)
            VALUES(@id, @type, @text, @status, @by, @role, @created, @updated, @sev, @fwsync, @fwlabel, @rustdesk, @machine, @rp, @re, @ra, @mr)
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@rp", t.Status == TicketStatus.Closed ? "" : TicketRemoteAccess.ValidCiphertext(t.RemoteAccessPassword));
            cmd.Parameters.AddWithValue("@re", t.Status == TicketStatus.Closed ? "" : t.RemoteAccessExpiresAt);
            cmd.Parameters.AddWithValue("@ra", t.RemoteAccessUpdatedAt);
            cmd.Parameters.AddWithValue("@mr", t.Status == TicketStatus.Closed ? "" : t.ManualRequestId ?? "");
            cmd.Parameters.AddWithValue("@sev", FwBugSeverity.Normalize(t.Severity));
            cmd.Parameters.AddWithValue("@fwsync", t.FwSyncId ?? "");
            cmd.Parameters.AddWithValue("@fwlabel", t.FwLabel ?? "");
            cmd.Parameters.AddWithValue("@rustdesk", t.RustDeskId ?? "");
            cmd.Parameters.AddWithValue("@machine", t.MachineName ?? "");
            cmd.Parameters.AddWithValue("@id", t.Id);
            cmd.Parameters.AddWithValue("@type", t.Type);
            cmd.Parameters.AddWithValue("@text", t.Text);
            cmd.Parameters.AddWithValue("@status", t.Status);
            cmd.Parameters.AddWithValue("@by", t.CreatedBy);
            cmd.Parameters.AddWithValue("@role", t.CreatedByRole);
            cmd.Parameters.AddWithValue("@created", t.CreatedAt);
            cmd.Parameters.AddWithValue("@updated", t.UpdatedAt);
        });
    }

    /// <summary>Applies a "status changed" ticket event — last-writer-wins by the event's own
    /// timestamp (<paramref name="updatedAt"/>), so pulling events out of order (or from several
    /// machines) still converges to the same final status everywhere. Silently does nothing if the
    /// ticket's "create" event hasn't been applied locally yet — see TicketSyncService.PullNewEvents,
    /// which only marks a status file as processed once that's true, so it's retried on a later pull
    /// rather than being lost.</summary>
    public bool ApplyTicketStatusIfNewer(string ticketId, string status, string updatedAt)
    {
        var current = ExecuteScalar("SELECT updated_at FROM tickets WHERE id=@id", cmd => cmd.Parameters.AddWithValue("@id", ticketId)) as string;
        if (current is null) return false;
        if (string.CompareOrdinal(updatedAt, current) <= 0) return true; // known but stale — already applied, don't retry forever

        if (status == TicketStatus.Closed) { RememberGrantRevocation(ticketId); RememberManualRevocation(ticketId); }

        ExecuteNonQuery("""
            UPDATE tickets SET status=@s, updated_at=@u,
                remote_access_password=CASE WHEN @s='closed' THEN '' ELSE remote_access_password END,
                remote_access_expires_at=CASE WHEN @s='closed' THEN '' ELSE remote_access_expires_at END,
                manual_request_id=CASE WHEN @s='closed' THEN '' ELSE manual_request_id END,
                remote_access_updated_at=CASE WHEN @s='closed' THEN MAX(remote_access_updated_at,@u) ELSE remote_access_updated_at END WHERE id=@id
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@s", status);
            cmd.Parameters.AddWithValue("@u", updatedAt);
            cmd.Parameters.AddWithValue("@id", ticketId);
        });
        return true;
    }

    public List<Ticket> GetTickets()
    {
        var result = new List<Ticket>();
        using var r = ExecuteReader("SELECT id, ticket_type, text, status, created_by, created_by_role, created_at, updated_at, severity, fw_sync_id, fw_label, rustdesk_id, machine_name, remote_access_password, remote_access_expires_at, remote_access_updated_at, manual_request_id FROM tickets ORDER BY created_at DESC");
        while (r.Read())
            result.Add(new Ticket
            {
                Id = r.GetString(0),
                Type = GetString(r, "ticket_type", TicketType.Other),
                Text = GetString(r, "text"),
                Status = GetString(r, "status", TicketStatus.Open),
                CreatedBy = GetString(r, "created_by"),
                CreatedByRole = GetString(r, "created_by_role"),
                CreatedAt = GetString(r, "created_at"),
                UpdatedAt = GetString(r, "updated_at"),
                Severity = GetString(r, "severity"),
                FwSyncId = GetString(r, "fw_sync_id"),
                FwLabel = GetString(r, "fw_label"),
                RustDeskId = GetString(r, "rustdesk_id"),
                MachineName = GetString(r, "machine_name"),
                RemoteAccessPassword = GetString(r, "remote_access_password"),
                RemoteAccessExpiresAt = GetString(r, "remote_access_expires_at"),
                RemoteAccessUpdatedAt = GetString(r, "remote_access_updated_at"),
                ManualRequestId = GetString(r, "manual_request_id"),
            });
        return result;
    }

    /// <summary>Применяет тикет, приехавший из хранилища на хостинге (TicketStorageSync).
    ///
    /// Тикета нет — заводим целиком. Есть — меняем ТОЛЬКО статус, и только если чужая отметка
    /// времени позже нашей. Текст, тип и автор не переписываются никогда, потому что и не меняются:
    /// тикет после создания правят одним-единственным способом — сменой статуса (то же правило, что
    /// у журнала на сетевом диске, см. InsertTicketIfMissing). Приедь сюда чужой текст — на двух
    /// машинах разошлись бы две редакции одной жалобы, и «кто прав» решал бы порядок обмена.
    /// Имя машины и RustDesk ID дополняются независимо от статуса: пустое значение не затирает
    /// известное, а непустое заполняет пропуск даже из более старой записи.
    ///
    /// Возвращает true, если у нас что-то поменялось, — по этому счёту показывается «получено».</summary>
    public bool ApplyRemoteTicket(Ticket t)
    {
        if (string.IsNullOrWhiteSpace(t.Id)) return false;

        var current = ExecuteScalar("SELECT updated_at FROM tickets WHERE id=@id",
            cmd => cmd.Parameters.AddWithValue("@id", t.Id)) as string;
        if (current is null)
        {
            InsertTicketIfMissing(t);
            return true;
        }

        var remoteChanged = ApplyTicketRemoteAccess(t.Id, t.RustDeskId, t.RemoteAccessPassword,
            t.RemoteAccessExpiresAt, t.RemoteAccessUpdatedAt, t.ManualRequestId);
        var newer = string.CompareOrdinal(t.UpdatedAt, current) > 0;
        var rustDeskIdChanged = false;
        if (!string.IsNullOrEmpty(t.RustDeskId))
        {
            var storedId = ExecuteScalar("SELECT rustdesk_id FROM tickets WHERE id=@id",
                cmd => cmd.Parameters.AddWithValue("@id", t.Id)) as string ?? "";
            if ((newer || storedId.Length == 0) && !string.Equals(storedId, t.RustDeskId, StringComparison.Ordinal))
            {
                ExecuteNonQuery("UPDATE tickets SET rustdesk_id=@rustdesk WHERE id=@id", cmd =>
                {
                    cmd.Parameters.AddWithValue("@rustdesk", t.RustDeskId);
                    cmd.Parameters.AddWithValue("@id", t.Id);
                });
                rustDeskIdChanged = true;
            }
        }

        var machineNameChanged = false;
        if (!string.IsNullOrEmpty(t.MachineName))
        {
            var storedName = ExecuteScalar("SELECT machine_name FROM tickets WHERE id=@id",
                cmd => cmd.Parameters.AddWithValue("@id", t.Id)) as string ?? "";
            if ((newer || storedName.Length == 0) && !string.Equals(storedName, t.MachineName, StringComparison.Ordinal))
            {
                ExecuteNonQuery("UPDATE tickets SET machine_name=@machine WHERE id=@id", cmd =>
                {
                    cmd.Parameters.AddWithValue("@machine", t.MachineName);
                    cmd.Parameters.AddWithValue("@id", t.Id);
                });
                machineNameChanged = true;
            }
        }

        if (!newer) return remoteChanged || rustDeskIdChanged || machineNameChanged;

        if (t.Status == TicketStatus.Closed) { RememberGrantRevocation(t.Id); RememberManualRevocation(t.Id); }

        var status = ExecuteScalar("SELECT status FROM tickets WHERE id=@id",
            cmd => cmd.Parameters.AddWithValue("@id", t.Id)) as string ?? "";
        ExecuteNonQuery("""
            UPDATE tickets SET status=@s, updated_at=@u,
                remote_access_password=CASE WHEN @s='closed' THEN '' ELSE remote_access_password END,
                remote_access_expires_at=CASE WHEN @s='closed' THEN '' ELSE remote_access_expires_at END,
                manual_request_id=CASE WHEN @s='closed' THEN '' ELSE manual_request_id END,
                remote_access_updated_at=CASE WHEN @s='closed' THEN MAX(remote_access_updated_at,@u) ELSE remote_access_updated_at END WHERE id=@id
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@s", t.Status);
            cmd.Parameters.AddWithValue("@u", t.UpdatedAt);
            cmd.Parameters.AddWithValue("@id", t.Id);
        });
        // Отметка времени подвинулась, а статус тот же (обмен по кругу, повторная выкладка) — для
        // человека не поменялось ничего, и в счётчик «получено» это попадать не должно.
        return remoteChanged || rustDeskIdChanged || machineNameChanged || !string.Equals(status, t.Status, StringComparison.Ordinal);
    }

    /// <summary>Independent LWW revision. Empty password is a revocation tombstone.</summary>
    public bool ApplyTicketRemoteAccess(string id, string rustDeskId, string password, string expiresAt, string at, string manualRequestId = "")
    {
        if (string.IsNullOrEmpty(at)) return false;
        var current = ExecuteScalar("SELECT remote_access_updated_at FROM tickets WHERE id=@id",
            cmd => cmd.Parameters.AddWithValue("@id", id)) as string;
        if (current is null || string.CompareOrdinal(at, current) <= 0) return false;
        var previousPassword = ExecuteScalar("SELECT remote_access_password FROM tickets WHERE id=@id", cmd => cmd.Parameters.AddWithValue("@id", id)) as string;
        if (!string.IsNullOrWhiteSpace(previousPassword) && previousPassword != TicketRemoteAccess.ValidCiphertext(password))
            RememberGrantRevocation(id);
        var previousManual = ExecuteScalar("SELECT manual_request_id FROM tickets WHERE id=@id", cmd => cmd.Parameters.AddWithValue("@id", id)) as string;
        if (previousManual != manualRequestId) RememberManualRevocation(id);
        ExecuteNonQuery("""
            UPDATE tickets SET
                rustdesk_id=CASE WHEN @rd='' THEN rustdesk_id ELSE @rd END,
                remote_access_password=CASE WHEN status='closed' THEN '' ELSE @p END,
                remote_access_expires_at=CASE WHEN status='closed' THEN '' ELSE @e END,
                manual_request_id=CASE WHEN status='closed' THEN '' ELSE @mr END,
                remote_access_updated_at=@a,
                updated_at=MAX(updated_at,@a) WHERE id=@id
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@rd", rustDeskId ?? "");
            cmd.Parameters.AddWithValue("@p", TicketRemoteAccess.ValidCiphertext(password));
            cmd.Parameters.AddWithValue("@e", expiresAt ?? "");
            cmd.Parameters.AddWithValue("@mr", manualRequestId ?? "");
            cmd.Parameters.AddWithValue("@a", at);
        });
        return true;
    }

    /// <summary>Применить подтверждённое неизменяемым событием поколение при той же ревизии.
    /// Не менять более новый локальный доступ и не оживлять закрытый тикет.</summary>
    public bool ApplyManualIssueReconciliation(string id, string revision, string requestId, string expiresAt)
    {
        if (string.IsNullOrEmpty(revision)) return false;
        return ExecuteNonQuery("""
            UPDATE tickets SET manual_request_id=@mr, remote_access_expires_at=@e
            WHERE id=@id AND status<>'closed' AND remote_access_password='' AND remote_access_updated_at=@at
              AND (manual_request_id<>@mr OR remote_access_expires_at<>@e)
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@at", revision);
            cmd.Parameters.AddWithValue("@mr", requestId ?? "");
            cmd.Parameters.AddWithValue("@e", expiresAt ?? "");
        }) > 0;
    }

    // ── Sync bookkeeping ─────────────────────────────────────────────────────

    // ── Переписка по тикету ──────────────────────────────────────────────────

    /// <summary>Реплики тикета по времени. Порядок — по created_at, а при одинаковом времени по id:
    /// две реплики, написанные в одну секунду на разных машинах, должны лечь в один и тот же порядок
    /// у всех, иначе переписка выглядит по-разному в разных копиях.</summary>
    public List<TicketComment> GetTicketComments(string ticketId)
    {
        var list = new List<TicketComment>();
        using var r = ExecuteReader(
            "SELECT id, ticket_id, author, author_role, text, created_at FROM ticket_comments WHERE ticket_id=@t ORDER BY created_at, id",
            cmd => cmd.Parameters.AddWithValue("@t", ticketId));
        while (r.Read())
            list.Add(new TicketComment
            {
                Id = r.GetString(0), TicketId = r.GetString(1), Author = r.GetString(2),
                AuthorRole = r.GetString(3), Text = r.GetString(4), CreatedAt = r.GetString(5),
            });
        return list;
    }

    /// <summary>Положить реплику, если такой ещё нет. Возвращает true, если появилась новая.
    ///
    /// INSERT OR IGNORE, а не «проверить и вставить»: та же реплика приезжает по двум каналам —
    /// с сетевого диска и из хранилища, — и гонка между ними не должна ни падать, ни задваивать.</summary>
    public bool AddTicketCommentIfMissing(TicketComment c)
    {
        if (string.IsNullOrWhiteSpace(c.Id) || string.IsNullOrWhiteSpace(c.TicketId)) return false;
        var before = ExecuteScalar("SELECT COUNT(*) FROM ticket_comments WHERE id=@id",
            cmd => cmd.Parameters.AddWithValue("@id", c.Id)) is long n && n > 0;
        if (before) return false;

        ExecuteNonQuery("""
            INSERT OR IGNORE INTO ticket_comments(id, ticket_id, author, author_role, text, created_at)
            VALUES(@id, @t, @a, @r, @x, @c)
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@id", c.Id);
            cmd.Parameters.AddWithValue("@t", c.TicketId);
            cmd.Parameters.AddWithValue("@a", c.Author ?? "");
            cmd.Parameters.AddWithValue("@r", c.AuthorRole ?? "");
            cmd.Parameters.AddWithValue("@x", c.Text ?? "");
            cmd.Parameters.AddWithValue("@c", c.CreatedAt ?? "");
        });
        return true;
    }

    /// <summary>Написать реплику здесь, у себя. В отличие от приёма чужой, ДВИГАЕТ updated_at самого
    /// тикета — и это не косметика, а то, на чём держится перенос переписки: обмен решает, отдавать
    /// ли объект, сравнивая updated_at с тем, что видел в хранилище. Не двинь мы его, реплика
    /// осталась бы лежать только на этой машине.</summary>
    public TicketComment AddTicketComment(string ticketId, string author, string authorRole, string text)
    {
        var comment = new TicketComment
        {
            Id = Guid.NewGuid().ToString(),
            TicketId = ticketId,
            Author = author ?? "",
            AuthorRole = authorRole ?? "",
            Text = (text ?? "").Trim(),
            CreatedAt = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff"),
        };
        AddTicketCommentIfMissing(comment);
        ExecuteNonQuery("UPDATE tickets SET updated_at=@u WHERE id=@id", cmd =>
        {
            cmd.Parameters.AddWithValue("@u", comment.CreatedAt);
            cmd.Parameters.AddWithValue("@id", ticketId);
        });
        return comment;
    }

    public bool IsTicketSyncFileApplied(string filename) =>
        ExecuteScalar("SELECT 1 FROM ticket_sync_applied WHERE filename=@f", cmd => cmd.Parameters.AddWithValue("@f", filename)) is not null;

    public void MarkTicketSyncFileApplied(string filename) =>
        ExecuteNonQuery("INSERT OR IGNORE INTO ticket_sync_applied(filename) VALUES(@f)", cmd => cmd.Parameters.AddWithValue("@f", filename));

    /// <summary>Events this machine created but hasn't yet managed to write to the shared drive
    /// (share was unreachable at the time — see TicketSyncService.FlushOutbox). Flushed opportunistically
    /// every time the Тикеты page is opened, not just at the moment of creation, so a temporarily
    /// offline naladchik PC still eventually gets its tickets/status changes onto the share.</summary>
    public void EnqueueTicketOutbox(string filename, string payload) =>
        ExecuteNonQuery("INSERT OR REPLACE INTO ticket_outbox(filename, payload) VALUES(@f, @p)", cmd =>
        {
            cmd.Parameters.AddWithValue("@f", filename);
            cmd.Parameters.AddWithValue("@p", payload);
        });

    public List<(string Filename, string Payload)> GetTicketOutbox()
    {
        var result = new List<(string, string)>();
        using var r = ExecuteReader("SELECT filename, payload FROM ticket_outbox ORDER BY filename");
        while (r.Read())
            result.Add((r.GetString(0), r.GetString(1)));
        return result;
    }

    public void RemoveTicketOutbox(string filename) =>
        ExecuteNonQuery("DELETE FROM ticket_outbox WHERE filename=@f", cmd => cmd.Parameters.AddWithValue("@f", filename));

    // ── Хранилище на хостинге: что мы там в последний раз видели ─────────────
    // Таблица ticket_storage_seen, см. её описание в Database.cs и TicketStorageSync.

    public TicketStorageSeen? GetTicketStorageSeen(string objectKey)
    {
        using var r = ExecuteReader(
            "SELECT obj_key, ticket_id, remote_updated_at, remote_tag FROM ticket_storage_seen WHERE obj_key=@k",
            cmd => cmd.Parameters.AddWithValue("@k", objectKey));
        if (!r.Read()) return null;
        return new TicketStorageSeen(r.GetString(0), GetString(r, "ticket_id"),
            GetString(r, "remote_updated_at"), GetString(r, "remote_tag"));
    }

    public void SaveTicketStorageSeen(string objectKey, string ticketId, string remoteUpdatedAt, string remoteTag) =>
        ExecuteNonQuery("""
            INSERT INTO ticket_storage_seen(obj_key, ticket_id, remote_updated_at, remote_tag)
            VALUES(@k, @id, @u, @tag)
            ON CONFLICT(obj_key) DO UPDATE SET ticket_id=@id, remote_updated_at=@u, remote_tag=@tag
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@k", objectKey);
            cmd.Parameters.AddWithValue("@id", ticketId);
            cmd.Parameters.AddWithValue("@u", remoteUpdatedAt);
            cmd.Parameters.AddWithValue("@tag", remoteTag);
        });
}

/// <summary>Состояние объекта тикета в хранилище на момент последнего удачного обмена.</summary>
public sealed record TicketStorageSeen(string ObjectKey, string TicketId, string RemoteUpdatedAt, string RemoteTag);
