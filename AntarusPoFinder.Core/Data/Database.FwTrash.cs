using System;
using System.Collections.Generic;
using System.Linq;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Data;

/// <summary>Корзина прошивок — удаление с отсрочкой (docs/firmware-trash.md).
///
/// Здесь только БД-часть: отметки на строке fw_versions. Файлы на диске переносит в корзину и
/// обратно Services/FirmwareTrash.cs, окончательную уборку по сроку ведёт
/// Services/FirmwareTrashCleanup.cs. Разделение то же самое, что у прежнего удаления
/// (TombstoneFwVersion трогает только базу, файлы убирает вызывающая сторона), и по той же причине:
/// в тестах база живёт без диска вовсе.
///
/// Почему корзина — это не новая таблица, а поля на самой строке: deleted_at уже убирает запись из
/// ВСЕХ выдач (см. NotDeleted) и уже едет между машинами как надгробие. Корзина добавляет к этому
/// срок и обратимость, а не второе хранилище, которое пришлось бы отдельно держать в согласии с
/// первым.</summary>
public partial class Database
{
    /// <summary>Сколько дней прошивка лежит в корзине, если в настройках не сказано иное.</summary>
    public const int DefaultTrashDays = 7;

    /// <summary>Положить версию в корзину: то же надгробие, что и раньше, плюс срок, автор и место,
    /// куда уехали файлы. Отметку «текущая» снимаем, но ЗАПОМИНАЕМ: группа не должна остаться без
    /// текущей на всю неделю, а при возврате факт отметки ещё понадобится (см.
    /// <see cref="RestoreFwVersionFromTrash"/>).</summary>
    public void TrashFwVersion(int id, DateTime now, int days, string deletedBy, string trashPath)
    {
        var record = GetFwVersionById(id);
        var wasCurrent = record?.ManualCurrent == true;

        ExecuteNonQuery("""
            UPDATE fw_versions
               SET deleted_at=@d, purge_after=@p, deleted_by=@by, trash_path=@tp,
                   manual_current_was=@was, manual_current=0,
                   restored_at='', purged_at=''
             WHERE id=@id
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@d", Iso(now));
            cmd.Parameters.AddWithValue("@p", Iso(now.AddDays(days)));
            cmd.Parameters.AddWithValue("@by", deletedBy ?? "");
            cmd.Parameters.AddWithValue("@tp", trashPath ?? "");
            cmd.Parameters.AddWithValue("@was", wasCurrent ? 1 : 0);
            cmd.Parameters.AddWithValue("@id", id);
        });
    }

    /// <summary>Вернуть версию из корзины. Чистим и покойницкие поля, и trash_path: файлы к этому
    /// моменту уже вернулись на место (их возвращает вызывающая сторона), и ссылка на папку в
    /// корзине, которой больше нет, только сбивала бы с толку при следующем удалении.
    ///
    /// Отметка «текущая» возвращается ТОЛЬКО если за время в корзине её не отдали другой версии той
    /// же группы. Перебить чужое, уже принятое решение молча — хуже, чем не вернуть отметку:
    /// версия всё равно вернулась в ряд и видна, а «текущая» в группе может быть одна.
    /// Возвращает true, если отметку удалось вернуть.</summary>
    public bool RestoreFwVersionFromTrash(int id, DateTime now) =>
        RestoreFwVersionFromTrash(id, Iso(now));

    /// <summary>То же самое, но временем возврата становится ПРИЕХАВШАЯ отметка, а не «сейчас».
    /// Так третья машина разрешит тот же спор тем же способом: событие одно, время у него одно, и
    /// его нельзя сделать «новее» просто тем, что оно до тебя дольше шло.</summary>
    public bool RestoreFwVersionFromTrash(int id, string restoredAt)
    {
        var wasCurrent = ExecuteScalar("SELECT manual_current_was FROM fw_versions WHERE id=@id",
            cmd => cmd.Parameters.AddWithValue("@id", id)) is long w && w != 0;

        ExecuteNonQuery("""
            UPDATE fw_versions
               SET deleted_at='', restored_at=@r, purge_after='', purged_at='',
                   trash_path='', manual_current_was=0
             WHERE id=@id
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@r", restoredAt);
            cmd.Parameters.AddWithValue("@id", id);
        });

        if (!wasCurrent || GroupHasManualCurrent(id)) return false;
        return SetFwVersionManualCurrent(id);
    }

    /// <summary>Срок вышел — стираем окончательно. Строка остаётся надгробием, и теперь уже вечным:
    /// purged_at возвращает ей ровно то поведение, которое было у надгробий до корзины, иначе
    /// машина, не включавшаяся дольше срока хранения, воскресила бы стёртое своим устаревшим
    /// снимком. Статистику выбора уносим здесь — SQLite переиспользует rowid, и счётчик «эту
    /// ставили 10 раз» иначе достался бы следующей загруженной версии (см. Database.FwUsage.cs).
    /// Пока версия лежала в корзине, статистику не трогали: она должна была вернуться вместе с
    /// версией.</summary>
    public void PurgeTrashedFwVersion(int id, DateTime now)
    {
        ForgetFwUsage(id);
        ExecuteNonQuery("""
            UPDATE fw_versions
               SET purged_at=@p, purge_after='', trash_path='', manual_current_was=0
             WHERE id=@id
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@p", Iso(now));
            cmd.Parameters.AddWithValue("@id", id);
        });
    }

    /// <summary>Что сейчас лежит в корзине — для экрана «Корзина» и для уборки по сроку. Только
    /// записи с непустым purge_after: старые надгробия (до корзины) и уже стёртые в корзине не
    /// показываются, вернуть их нельзя, и делать вид, что можно, нечестно.</summary>
    public List<TrashedFwVersion> GetTrashedFwVersions()
    {
        var list = new List<TrashedFwVersion>();
        using var r = ExecuteReader("""
            SELECT fv.id, fv.version_raw, fv.is_opc, fv.request_num, fv.cabinet_sn,
                   fv.deleted_at, fv.purge_after, fv.deleted_by, fv.trash_path,
                   fv.disk_path, fv.hmi_path, fv.config_name, fv.sync_id,
                   IFNULL(es.name,'') AS subtype_name, IFNULL(eg.name,'') AS group_name,
                   IFNULL(cm.name,'') AS ctrl_name
              FROM fw_versions fv
              LEFT JOIN equipment_subtypes es ON es.id = fv.subtype_id
              LEFT JOIN equipment_groups eg ON eg.id = es.group_id
              LEFT JOIN controller_models cm ON cm.id = fv.controller_id
             WHERE IFNULL(fv.purge_after,'') <> '' AND IFNULL(fv.purged_at,'') = ''
               AND IFNULL(fv.deleted_at,'') <> ''
             ORDER BY fv.deleted_at DESC
            """);
        while (r.Read())
            list.Add(new TrashedFwVersion
            {
                Id = r.GetInt32(0),
                DisplayVersion = ReadDisplayVersion(r),
                DeletedAt = GetString(r, "deleted_at"),
                PurgeAfter = GetString(r, "purge_after"),
                DeletedBy = GetString(r, "deleted_by"),
                TrashPath = GetString(r, "trash_path"),
                DiskPath = GetString(r, "disk_path"),
                HmiPath = GetString(r, "hmi_path"),
                ConfigName = GetString(r, "config_name"),
                SyncId = GetString(r, "sync_id"),
                GroupName = GetString(r, "group_name"),
                SubtypeName = GetString(r, "subtype_name"),
                ControllerName = GetString(r, "ctrl_name"),
            });
        return list;
    }

    /// <summary>Живая запись, которая уже заняла путь возвращаемой версии, если такая есть. Нужна
    /// обоим проверкам возврата: «на этом пути лежит другая прошивка» (файлы возвращать некуда) и
    /// «такую версию успели завести заново» (записей станет две). Корзину и саму возвращаемую
    /// строку в расчёт не берём.</summary>
    public FwVersionRecord? FindLiveOccupantOfPath(string diskPath, int exceptId)
    {
        if (string.IsNullOrWhiteSpace(diskPath)) return null;
        var id = ExecuteScalar($"""
            SELECT id FROM fw_versions
             WHERE id <> @id AND {NotDeleted()} AND disk_path = @p COLLATE NOCASE
             LIMIT 1
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@id", exceptId);
            cmd.Parameters.AddWithValue("@p", diskPath);
        });
        return id is long found ? GetFwVersionById((int)found) : null;
    }

    /// <summary>Есть ли в группе версии (подтип+контроллер+hw+исполнение, для ОПЦ ещё заявка и
    /// шкаф — ровно та же граница, по которой считает SetFwVersionManualCurrent) живая версия с
    /// ручной отметкой «текущая», кроме самой этой строки.</summary>
    public bool GroupHasManualCurrent(int fwVersionId)
    {
        var v = GetFwVersionById(fwVersionId);
        if (v is null) return false;
        return ExecuteScalar($"""
            SELECT 1 FROM fw_versions
             WHERE id <> @id AND manual_current=1 AND {NotDeleted()}
               AND subtype_id=@s AND controller_id=@c AND hw_version=@h
               AND IFNULL(execution,'') = @e AND IFNULL(is_opc,0)=@opc
               AND (@opc=0 OR (TRIM(IFNULL(request_num,''))=@request AND TRIM(IFNULL(cabinet_sn,''))=@sn))
             LIMIT 1
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@id", fwVersionId);
            cmd.Parameters.AddWithValue("@s", v.SubtypeId);
            cmd.Parameters.AddWithValue("@c", v.ControllerId);
            cmd.Parameters.AddWithValue("@h", v.HwVersion);
            cmd.Parameters.AddWithValue("@e", FwExecution.Normalize(v.Execution));
            cmd.Parameters.AddWithValue("@opc", v.IsOpc ? 1 : 0);
            cmd.Parameters.AddWithValue("@request", v.RequestNum.Trim());
            cmd.Parameters.AddWithValue("@sn", v.CabinetSn.Trim());
        }) is not null;
    }

    /// <summary>Какое из двух событий позже. Обе отметки — ISO-время, оно сортируется
    /// лексикографически, поэтому сравнение строкой корректно и не зависит от того, как у машины
    /// настроены даты. Пустая строка меньше любого времени, то есть «события не было».</summary>
    internal static string Later(string a, string b) =>
        string.CompareOrdinal(a ?? "", b ?? "") >= 0 ? (a ?? "") : (b ?? "");

    /// <summary>Приехало восстановление: возвращаем версию в строй здесь же. Файлы пытаемся вернуть
    /// из СВОЕЙ корзины — на общем сетевом диске их, скорее всего, уже вернула машина-источник, и
    /// тогда возвращать нечего. Операция идемпотентная ровно для этого: обе машины могут честно
    /// попытаться, и вторая попытка ничего не испортит.</summary>
    private void ReviveFwVersionFromTrash(int id, LocalFwRow row, string restoredAt)
    {
        var trashPath = GetString1("SELECT trash_path FROM fw_versions WHERE id=@id", id);
        if (MirrorFirmwareFileDeletes && !string.IsNullOrEmpty(trashPath))
        {
            try { Services.FirmwareTrash.Restore(trashPath, row.DiskPath, row.HmiPath, row.VersionRaw); }
            catch { /* best-effort, как и вся файловая часть зеркалирования */ }
        }
        RestoreFwVersionFromTrash(id, restoredAt);
    }

    /// <summary>Приехало удаление с отсрочкой: повторяем его у себя — но в корзину, а не насовсем.
    /// Сроки берём ПРИЕХАВШИЕ: срок хранения задаётся там, где нажали «удалить», иначе у машины с
    /// другой настройкой версия стёрлась бы раньше, чем её успели вернуть на соседней.</summary>
    private void MirrorFwTrash(int id, string localDiskPath, string localHmi, ExportedFwVersion fv)
    {
        var trashPath = "";
        if (MirrorFirmwareFileDeletes && !IsDiskPathSharedByOtherVersions(localDiskPath, id))
        {
            try
            {
                trashPath = Services.FirmwareTrash.Move(fv.SyncId, fv.VersionRaw, localDiskPath, localHmi,
                    "", DateTime.Now, DateTime.Now).TrashPath;
            }
            catch { /* best-effort */ }
        }

        var wasCurrent = ExecuteScalar("SELECT manual_current FROM fw_versions WHERE id=@id",
            cmd => cmd.Parameters.AddWithValue("@id", id)) is long m && m != 0;

        ExecuteNonQuery("""
            UPDATE fw_versions
               SET deleted_at=@d, purge_after=@p, trash_path=@tp, manual_current_was=@was,
                   manual_current=0, restored_at='', purged_at=''
             WHERE id=@id
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@d", fv.DeletedAt);
            cmd.Parameters.AddWithValue("@p", fv.PurgeAfter);
            cmd.Parameters.AddWithValue("@tp", trashPath);
            cmd.Parameters.AddWithValue("@was", wasCurrent ? 1 : 0);
            cmd.Parameters.AddWithValue("@id", id);
        });
    }

    private string GetString1(string sql, int id) =>
        ExecuteScalar(sql, cmd => cmd.Parameters.AddWithValue("@id", id)) as string ?? "";

    private static string Iso(DateTime moment) => moment.ToString("yyyy-MM-dd HH:mm:ss");
}

/// <summary>Строка списка «Корзина».</summary>
public sealed class TrashedFwVersion
{
    public int Id { get; init; }
    public string DisplayVersion { get; init; } = "";
    public string DeletedAt { get; init; } = "";
    public string PurgeAfter { get; init; } = "";
    public string DeletedBy { get; init; } = "";
    public string TrashPath { get; init; } = "";
    public string DiskPath { get; init; } = "";
    public string HmiPath { get; init; } = "";
    public string ConfigName { get; init; } = "";
    public string SyncId { get; init; } = "";
    public string GroupName { get; init; } = "";
    public string SubtypeName { get; init; } = "";
    public string ControllerName { get; init; } = "";

    /// <summary>Где версия стояла в каталоге — одной строкой для списка.</summary>
    public string Where =>
        string.Join(" / ", new[] { GroupName, SubtypeName, ControllerName }
            .Where(s => !string.IsNullOrWhiteSpace(s)));

    /// <summary>Сколько полных дней осталось до окончательного стирания. Отрицательных не бывает:
    /// просроченное показываем как «сегодня», а не «минус два дня».</summary>
    public int DaysLeft(DateTime now) =>
        DateTime.TryParse(PurgeAfter, out var until)
            ? Math.Max(0, (int)Math.Ceiling((until - now).TotalDays))
            : 0;
}
