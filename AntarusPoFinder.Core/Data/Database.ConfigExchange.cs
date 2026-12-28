using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Data;

/// <summary>Одна категория предпросмотра разницы эталонной синхронизации — см.
/// <see cref="Database.PreviewAuthoritativeDiff"/>. Added/Removed — уже отсортированные списки имён
/// (не отдельные записи целиком: для предпросмотра ПЕРЕД отправкой важно только «что появится/
/// исчезнет по имени», а не полное содержимое строки).</summary>
public record AuthoritativeDiffCategory(string Label, List<string> Added, List<string> Removed)
{
    public bool HasChanges => Added.Count > 0 || Removed.Count > 0;
}

/// <summary>Результат Database.PreviewAuthoritativeDiff — показывается в AuthoritativeDiffDialog
/// администратору ПЕРЕД «Сделать это состояние эталонным для всех» (см. NetworkSyncView.
/// PushAuthoritative_Click), чтобы решение принималось не вслепую.</summary>
public record AuthoritativeSyncDiff(List<AuthoritativeDiffCategory> Categories)
{
    public int TotalAdded => Categories.Sum(c => c.Added.Count);
    public int TotalRemoved => Categories.Sum(c => c.Removed.Count);
    public bool HasChanges => Categories.Any(c => c.HasChanges);
}

public partial class Database
{
    // Сервер ведёт только копию каталога. Удалять файлы на общем диске вправе сам Finder.
    public bool MirrorFirmwareFileDeletes { get; init; } = true;

    /// <summary>Задел (Задача 7) — «сохранить у себя, не выгружать»: помечает строку fw_versions
    /// так, что ExportHierarchyData её больше не включает в общий конфиг (см. WHERE fv.is_local_only
    /// в запросе ниже). Нет своего UI-переключателя ещё (минимум по задаче — только схема и фильтр
    /// экспорта), но метод уже готов для будущей галочки в UploadView.</summary>
    public void SetFwVersionLocalOnly(int fwVersionId, bool localOnly) =>
        ExecuteNonQuery("UPDATE fw_versions SET is_local_only=@v WHERE id=@id", cmd =>
        {
            cmd.Parameters.AddWithValue("@v", localOnly ? 1 : 0);
            cmd.Parameters.AddWithValue("@id", fwVersionId);
        });

    public HierarchyExportData ExportHierarchyData()
    {
        var data = new HierarchyExportData();
        data.HierarchySeedState = GetSeedState();

        using (var r = ExecuteReader("SELECT name, prefix, sort_order, sync_id, updated_at FROM equipment_groups ORDER BY sort_order"))
            while (r.Read())
                data.EquipmentGroups.Add(new ExportedGroup { Name = r.GetString(0), Prefix = r.GetInt32(1), SortOrder = r.GetInt32(2), SyncId = GetString(r, "sync_id"), UpdatedAt = GetString(r, "updated_at") });

        using (var r = ExecuteReader("""
            SELECT es.name, es.prefix, es.folder_name, es.sort_order, es.sync_id, es.updated_at, es.no_instruction, es.hidden, es.prev_name, eg.name AS group_name, eg.sync_id AS group_sync_id
            FROM equipment_subtypes es JOIN equipment_groups eg ON es.group_id = eg.id
            ORDER BY es.sort_order
            """))
            while (r.Read())
                data.EquipmentSubtypes.Add(new ExportedSubType
                {
                    Name = r.GetString(0), Prefix = r.GetInt32(1), FolderName = r.GetString(2),
                    SortOrder = r.GetInt32(3), SyncId = GetString(r, "sync_id"), UpdatedAt = GetString(r, "updated_at"),
                    NoInstruction = GetInt(r, "no_instruction") == 1,
                    Hidden = GetInt(r, "hidden") == 1,
                    PrevName = GetString(r, "prev_name"),
                    GroupName = GetString(r, "group_name"), GroupSyncId = GetString(r, "group_sync_id"),
                });

        // Надгробия иерархии: без них удаление подтипа у коллеги, где под ним лежат версии, не
        // доезжало никогда, а его снимок возвращал подтип обратно (Database.HierarchyTombstones).
        data.HierarchyTombstones = GetHierarchyTombstones()
            .Select(t => new ExportedTombstone
            {
                Kind = t.Kind, SyncId = t.SyncId, Label = t.Label, DeletedAt = t.DeletedAt,
            })
            .ToList();

        using (var r = ExecuteReader("SELECT name, prefix, sort_order, sync_id, updated_at FROM controller_models ORDER BY sort_order"))
            while (r.Read())
                data.ControllerModels.Add(new ExportedController { Name = r.GetString(0), Prefix = r.GetInt32(1), SortOrder = r.GetInt32(2), SyncId = GetString(r, "sync_id"), UpdatedAt = GetString(r, "updated_at") });

        using (var r = ExecuteReader("""
            SELECT cm.display_name, cm.hw_version, cm.sort_order, cm.description, cm.sync_id, cm.updated_at,
                   c.name AS controller_name, c.sync_id AS controller_sync_id
            FROM controller_modifications cm JOIN controller_models c ON cm.controller_id = c.id
            ORDER BY c.sort_order, cm.sort_order
            """))
            while (r.Read())
                data.ControllerModifications.Add(new ExportedModification
                {
                    DisplayName = GetString(r, "display_name"), HwVersion = GetInt(r, "hw_version"),
                    SortOrder = GetInt(r, "sort_order"), Description = GetString(r, "description"),
                    SyncId = GetString(r, "sync_id"), UpdatedAt = GetString(r, "updated_at"), ControllerName = GetString(r, "controller_name"),
                    ControllerSyncId = GetString(r, "controller_sync_id"),
                });

        data.ParamManufacturers = new();
        using (var r = ExecuteReader("SELECT name, sort_order FROM param_manufacturers ORDER BY sort_order, name"))
            while (r.Read())
                data.ParamManufacturers.Add(new ExportedManufacturer { Name = r.GetString(0), SortOrder = r.GetInt32(1) });

        // Справочник групп параметров ПЧ/УПП — с ПОРЯДКОМ: он и есть главное его содержимое
        // («сперва основные значения, сброс до заводских в конце», см. ParamGroupCatalog), и уехать
        // одними именами значило бы отправить коллеге тот же список в алфавитном беспорядке.
        data.ParamGroups = new();
        using (var r = ExecuteReader("SELECT name, sort_order FROM param_groups ORDER BY sort_order, name"))
            while (r.Read())
                data.ParamGroups.Add(new ExportedManufacturer { Name = r.GetString(0), SortOrder = r.GetInt32(1) });

        data.Tags = GetAllTags();
        data.FwAttachmentKinds = GetFwAttachmentKinds();
        data.SearchOnDemandWords = GetOnDemandWords();
        data.EmailRules = GetEmailRulesRaw();
        data.FwExecutions = GetExecutionCatalog();
        data.FwSubtypeExecutions = GetSubtypeExecutionKeys();
        data.AllowedExtensions = GetAllowedExtensions();
        data.AllowedExtensionsHmi = GetAllowedExtensionsHmi();
        data.AllowedExtensionsSchematic = GetAllowedExtensionsSchematic();
        data.FlatListState = GetFlatListState()
            .Select(s => new ExportedFlatListState { Kind = s.Kind, Name = s.Name, DeletedAt = s.DeletedAt, RevivedAt = s.RevivedAt })
            .ToList();

        using (var r = ExecuteReader("""
            SELECT res.hw_version, res.version_raw, res.status, res.reserved_by, res.reserved_at,
                   es.name AS subtype_name, es.sync_id AS subtype_sync_id,
                   cm.name AS ctrl_name, cm.sync_id AS controller_sync_id
            FROM fw_version_reservations res
            JOIN equipment_subtypes es ON res.subtype_id   = es.id
            JOIN controller_models  cm ON res.controller_id = cm.id
            WHERE res.status = 'reserved'
            ORDER BY res.reserved_at
            """))
            while (r.Read())
                data.Reservations.Add(new ExportedReservation
                {
                    HwVersion = GetInt(r, "hw_version"), VersionRaw = GetString(r, "version_raw"),
                    Status = GetString(r, "status"), ReservedBy = GetString(r, "reserved_by"), ReservedAt = GetString(r, "reserved_at"),
                    SubtypeName = GetString(r, "subtype_name"), SubtypeSyncId = GetString(r, "subtype_sync_id"),
                    ControllerName = GetString(r, "ctrl_name"), ControllerSyncId = GetString(r, "controller_sync_id"),
                });

        data.FwVersions = ExportFwVersions();

        // Файлы параметров выгружаются ЦЕЛИКОМ, вместе с архивными (archived=1) — они и есть
        // тумбстоуны удаления. Раньше здесь стоял «WHERE pf.archived = 0», и снятая запись просто
        // исчезала из снимка; для аддитивного импорта «исчезла» неотличимо от «эта машина о ней ещё
        // не знает», поэтому удаление никогда не доезжало до коллег (жалоба «у меня 2 записи, у
        // коллеги 4, и все не те»). Ровно та же логика, что у fw_versions.deleted_at выше.
        data.ParamFilesHaveSync = true;
        using (var r = ExecuteReader("""
            SELECT pf.filename, pf.disk_path, pf.description, pf.upload_date, pf.archived, pf.manufacturer,
                   pf.sync_id, pf.tags,
                   es.name AS subtype_name, es.sync_id AS subtype_sync_id, eg.name AS group_name
            FROM param_files pf
            JOIN equipment_subtypes es ON pf.subtype_id = es.id
            JOIN equipment_groups   eg ON es.group_id   = eg.id
            ORDER BY pf.id
            """))
            while (r.Read())
                data.ParamFiles.Add(new ExportedParamFile
                {
                    Filename = r.GetString(0), DiskPath = r.GetString(1), Description = r.GetString(2),
                    UploadDate = r.GetString(3), Archived = r.GetInt32(4), Manufacturer = r.GetString(5),
                    SyncId = GetString(r, "sync_id"), Tags = GetString(r, "tags"),
                    SubtypeName = GetString(r, "subtype_name"), SubtypeSyncId = GetString(r, "subtype_sync_id"),
                    GroupName = GetString(r, "group_name"),
                });

        data.FwAttachments = ExportFwAttachments();

        // Таблицы параметров ПЧ/УПП (см. ExportedParamTable) — ЦЕЛИКОМ, вместе со снятыми: снятые и
        // есть тумбстоуны, без них удаление не доехало бы до коллег (тот же довод, что у param_files
        // и fw_attachments выше). Ревизии и их строки вложены в документ, а не выгружаются своей
        // секцией: ревизия без документа не значит ничего и приехать отдельно не должна.
        data.ParamTables = new();
        foreach (var table in AllParamTablesIncludingDeleted())
        {
            var exported = new ExportedParamTable
            {
                SyncId = table.SyncId, DiskPath = table.DiskPath, Filename = table.Filename,
                Name = table.Name, Manufacturer = table.Manufacturer, Tags = table.Tags,
                CreatedAt = table.CreatedAt, UpdatedAt = table.UpdatedAt, DeletedAt = table.DeletedAt,
                // Два поля об одном и том же намеренно: «columns» читают установленные 1.74.2,
                // «param_columns» — всё, что новее. Убрать первое можно будет, когда 1.74.2 не
                // останется ни на одной машине, и не раньше.
                Columns = GetParamTableColumns(table.Id!.Value).Select(c => c.Title).ToList(),
                // Подтипы свободной таблицы — переносимо: sync_id подтипа и имена запасным ключом.
                // Местные id наружу не едут (у каждой машины свои), разбор на той стороне —
                // ImportParamTableSubtypes.
                Subtypes = ExportParamTableSubtypes(table),
                ParamColumns = AllParamTableColumnsIncludingDeleted(table.Id.Value)
                    .Select(c => new ExportedParamTableColumn
                    {
                        Key = c.Key, Title = c.Title, SortOrder = c.SortOrder,
                        UpdatedAt = c.UpdatedAt, DeletedAt = c.DeletedAt,
                    }).ToList(),
            };

            foreach (var revision in AllParamTableRevisionsIncludingDeleted(table.Id.Value))
                exported.Revisions.Add(new ExportedParamTableRevision
                {
                    SyncId = revision.SyncId, Number = revision.Number, Reason = revision.Reason,
                    Summary = revision.Summary, Author = revision.Author, CreatedAt = revision.CreatedAt,
                    DeletedAt = revision.DeletedAt, UpdatedAt = revision.UpdatedAt,
                    // Строки снятой ревизии не выгружаются: тумбстоуну они не нужны (получателю
                    // достаточно знать, что ревизия снята), а весят они столько же, сколько живые.
                    Rows = revision.DeletedAt.Length > 0
                        ? new()
                        : GetParamTableRows(revision.Id!.Value).Select(row => new ExportedParamTableRow
                        {
                            Kind = row.Kind, GroupName = row.GroupName, Code = row.Code, Title = row.Title,
                            Value = row.Value, ValueState = row.ValueState, Factory = row.Factory,
                            Unit = row.Unit, Description = row.Description,
                            Applicability = row.Applicability, AppliesWhen = row.AppliesWhen,
                            Purpose = row.Purpose, Extra = row.Extra,
                        }).ToList(),
                });

            data.ParamTables.Add(exported);
        }

        // Паспорта шкафов из синхронизации УБРАНЫ: паспорт больше не хранимая запись, а эфемерный
        // документ, формируемый из шаблона-файла (см. PassportService / Views.PassportPrintWindow).
        // data.Passports остаётся null — снимок этой версии секции «passports» не содержит, и
        // приёмник (в т.ч. старый клиент — см. ImportHierarchyDataCore) читает это как «отправитель
        // о паспортах не знает», а не «удалить все». Старые записи у коллег лежат мёртвым грузом.

        using (var r = ExecuteReader($"SELECT {AppUserSelectCols} FROM app_users ORDER BY ad_login"))
            while (r.Read())
                data.AppUsers.Add(new ExportedAppUser
                {
                    SyncId = GetString(r, "sync_id"), AdLogin = r.GetString(1), Role = GetString(r, "role", "naladchik"),
                    FirstLoginAt = GetString(r, "first_login_at"), LastLoginAt = GetString(r, "last_login_at"),
                    RoleUpdatedAt = GetString(r, "role_updated_at"),
                    // Откуда роль и результат последней сверки с доменом — без них на чужой машине
                    // таблица «Пользователи» снова показывала бы роль без объяснения, откуда она.
                    RoleSource = GetString(r, "role_source"), DomainCheckedAt = GetString(r, "domain_checked_at"),
                    DomainFound = GetInt(r, "domain_found") != 0,
                    LogonDomain = GetString(r, "logon_domain"), LogonDomainAt = GetString(r, "logon_domain_at"),
                    AdGroups = ReadAppUser(r).AdGroups,
                    AdGroupsCapturedAt = GetString(r, "ad_groups_captured_at"),
                    AdGroupsDomain = GetString(r, "ad_groups_domain"),
                    AdGroupsAttemptedAt = GetString(r, "ad_groups_attempted_at"),
                    AdGroupsStatus = GetString(r, "ad_groups_status"),
                });

        // Статистика выборов прошивки — вклад этой машины и всё, что она знает о чужих (см.
        // Database.FwUsage.cs). Общий конфиг переписывается целиком, поэтому чужие вклады
        // пересылаются дальше: выгрузив только своё, машина стёрла бы в снимке остальные.
        // Свой ручной вес уезжает только если машина включила «делиться весом» (fw_weight_shared) —
        // читаем настройку прямо из БД (сырой ключ с дефолтом false), т.к. сюда ConfigService не
        // передаётся. Чужой вес ExportFwUsage пересылает независимо от флага.
        var shareOwnWeight = GetSetting("fw_weight_shared", "false") == "true";
        data.FwUsage = ExportFwUsage(UsageOriginId(), shareOwnWeight)
            .Select(u => new ExportedFwUsage
            {
                Origin = u.Origin, QueryKey = u.QueryKey, SubtypeSyncId = u.SubtypeSyncId,
                ControllerSyncId = u.ControllerSyncId, VersionRaw = u.VersionRaw,
                Uses = u.Uses, LastUsedAt = u.LastUsedAt, Weight = u.Weight,
            })
            .ToList();

        // Подпись ЭТОГО снимка: кто собрал и на какой версии. По ней принимающая сторона решает,
        // доверять ли правкам (см. VersionGate) — именно отправителю, а не списку участников:
        // участников в снимке много, а собрал его один.
        data.SenderOriginId = UsageOriginId();
        data.SenderVersion = GetSetting(OwnAppVersionKey);

        // Подписи машин — рядом со статистикой и по тем же правилам: пересылаем и чужие, иначе
        // выгрузивший только себя стёр бы в снимке остальных. Нужно затем, что беду, которую
        // приносит старая версия, нельзя починить, пока не видно, у кого она осталась.
        data.Participants =
            GetParticipants()
                .Select(p => new ExportedParticipant
                {
                    OriginId = p.OriginId, MachineName = p.MachineName, UserName = p.UserName,
                    AppVersion = p.AppVersion, Channel = p.Channel, LastSeenAt = p.LastSeenAt,
                })
                .ToList();

        // Сеансы работы — тем же порядком и по той же причине, что подписи машин выше: пересылаем
        // и чужие. Здесь это важнее вдвойне: именно так просьба администратора завершить чужой
        // сеанс (ended_at) доезжает до машины, которая с ним самим никогда напрямую не обменивалась.
        data.Sessions =
            GetSessions()
                .Select(s => new ExportedSession
                {
                    SessionId = s.SessionId, OriginId = s.OriginId, MachineName = s.MachineName,
                    UserLogin = s.UserLogin, AppVersion = s.AppVersion, Channel = s.Channel,
                    StartedAt = s.StartedAt, HeartbeatAt = s.HeartbeatAt,
                    EndedAt = s.EndedAt, EndedBy = s.EndedBy, ClosedAt = s.ClosedAt,
                    EndImmediately = s.EndImmediately,
                })
                .ToList();

        // Явные переписывания hw модификаций (см. ExportedHwRewrite / Database.HwRewriteLog.cs) —
        // журнал последних операций, чтобы приёмник проиграл ещё не применённое как переименование,
        // а не завёл дубликаты из-за смены version_raw.
        data.HwRewrites = GetRecentHwRewrites();

        // Решения модерации (см. ExportedModerationDecision / Database.ModerationLog.cs). В журнале
        // лежат и СВОИ решения, и принятые с чужих машин (AbsorbModerationDecisions на приёме) —
        // поэтому полный экспорт пересылает их дальше, а не стирает чужие, как было бы, выгружай он
        // только своё. Та же логика, что у fw_usage выше.
        data.ModerationDecisions = GetRecentModerationDecisions();

        // Переносы версий на другую модель контроллера — см. ExportedCtrlReassign.
        data.CtrlReassignments = GetRecentCtrlReassigns();

        return data;
    }

    /// <summary>Строки прошивок для общего конфига. <paramref name="onlyIds"/> = null — весь список,
    /// как его всегда собирал ExportHierarchyData. Непустой список — ТОЛЬКО названные строки: это
    /// узкий канал доставки (см. ConfigSyncService.PushFirmwareAndModerationOnly), который дописывает
    /// в чужой снимок несколько своих записей, не трогая всё остальное.
    ///
    /// Записи, помеченные «сохранить у себя, не выгружать» (is_local_only), не уходят ни в том, ни в
    /// другом случае — фильтр здесь один на оба пути намеренно: разойдись он, узкий канал стал бы
    /// дырой в этой пометке.
    ///
    /// Снятые строки (deleted_at) выгружаются наравне с живыми: они и есть тумбстоуны, без них
    /// удаление не доехало бы до коллег.</summary>
    public List<ExportedFwVersion> ExportFwVersions(IReadOnlyCollection<int>? onlyIds = null)
    {
        var result = new List<ExportedFwVersion>();
        if (onlyIds is not null && onlyIds.Count == 0) return result;
        // Идентификаторы — целые числа из нашей же БД, подставляются в текст запроса напрямую:
        // параметров переменного числа в SQLite нет, а инъекции из int быть не может.
        var filter = onlyIds is null ? "" : $" AND fv.id IN ({string.Join(",", onlyIds)})";

        using var r = ExecuteReader($"""
            SELECT fv.version_raw, fv.hw_version, fv.sw_version, fv.eq_prefix, fv.sub_prefix,
                   fv.dt_str, fv.filename, fv.filename_changed_at, fv.disk_path, fv.local_path, fv.description,
                   fv.changelog, fv.launch_types, fv.io_map_path, fv.instructions_path,
                   fv.is_opc, fv.request_num, fv.cabinet_sn, fv.upload_date, fv.archived, fv.tags,
                   fv.status, fv.released, fv.hmi_path, fv.executable_hint, fv.hmi_executable_hint,
                   fv.modbus_map_path, fv.deleted_at, fv.restored_at, fv.purge_after, fv.purged_at,
                   fv.sync_id, fv.config_name, fv.copy_of, fv.execution,
                   fv.manual_current, fv.status_changed_at, fv.hints_changed_at, fv.source_name, fv.source_path, fv.author_name,
                   fv.origin_changed_at,
                   eg.name AS group_name, es.name AS subtype_name, es.sync_id AS subtype_sync_id,
                   cm.name AS ctrl_name, cm.sync_id AS controller_sync_id
            FROM fw_versions fv
            JOIN equipment_subtypes es ON fv.subtype_id  = es.id
            JOIN equipment_groups   eg ON es.group_id    = eg.id
            JOIN controller_models  cm ON fv.controller_id = cm.id
            WHERE fv.is_local_only = 0{filter}
            ORDER BY fv.id
            """);
        while (r.Read())
            result.Add(new ExportedFwVersion
            {
                VersionRaw = r.GetString(0), HwVersion = r.GetInt32(1), SwVersion = r.GetInt32(2),
                EqPrefix = r.GetInt32(3), SubPrefix = r.GetInt32(4), DtStr = r.GetString(5),
                Filename = GetString(r, "filename"), FilenameChangedAt = GetString(r, "filename_changed_at"),
                DiskPath = GetString(r, "disk_path"), LocalPath = GetString(r, "local_path"),
                Description = GetString(r, "description"), Changelog = GetString(r, "changelog"),
                LaunchTypes = GetString(r, "launch_types", "[]"),
                IoMapPath = GetString(r, "io_map_path"), InstructionsPath = GetString(r, "instructions_path"),
                IsOpc = GetInt(r, "is_opc"),
                RequestNum = GetString(r, "request_num"), CabinetSn = GetString(r, "cabinet_sn"),
                UploadDate = GetString(r, "upload_date"), Archived = GetInt(r, "archived"),
                Tags = GetString(r, "tags"), Status = GetString(r, "status"), Released = GetInt(r, "released"),
                HmiPath = GetString(r, "hmi_path"), ExecutableHint = GetString(r, "executable_hint"),
                HmiExecutableHint = GetString(r, "hmi_executable_hint"), ModbusMapPath = GetString(r, "modbus_map_path"),
                DeletedAt = GetString(r, "deleted_at"), SyncId = GetString(r, "sync_id"),
                RestoredAt = GetString(r, "restored_at"), PurgeAfter = GetString(r, "purge_after"),
                PurgedAt = GetString(r, "purged_at"),
                ConfigName = GetString(r, "config_name"), CopyOf = GetString(r, "copy_of"),
                Execution = GetString(r, "execution"),
                SourceName = GetString(r, "source_name"),
                SourcePath = GetString(r, "source_path"),
                OriginChangedAt = GetString(r, "origin_changed_at"),
                AuthorName = GetString(r, "author_name"),
                ManualCurrent = GetInt(r, "manual_current") != 0,
                StatusChangedAt = GetString(r, "status_changed_at"),
                HintsChangedAt = GetString(r, "hints_changed_at"),
                GroupName = GetString(r, "group_name"),
                SubtypeName = GetString(r, "subtype_name"), SubtypeSyncId = GetString(r, "subtype_sync_id"),
                CtrlName = GetString(r, "ctrl_name"), ControllerSyncId = GetString(r, "controller_sync_id"),
            });
        return result;
    }

    /// <summary>Доп. материалы прошивок (см. ExportedFwAttachment) — ЦЕЛИКОМ, вместе со снятыми:
    /// снятые и есть тумбстоуны, без них удаление не доехало бы до коллег (тот же довод, что у
    /// param_files). Строки прошивок, помеченных «не выгружать» (is_local_only), выпадают вместе со
    /// своей прошивкой — иначе вложение уехало бы, а версии, к которой его цеплять, у получателя нет.
    ///
    /// <paramref name="onlyFwVersionIds"/> — та же пара режимов, что у ExportFwVersions выше: null
    /// значит «все», список значит «материалы только этих прошивок» (узкий канал доставки). Правка
    /// прошивки почти всегда задевает и её документы, поэтому канал несёт обе секции сразу — иначе
    /// он обещал бы доставку, а половину правки оставлял дома.</summary>
    public List<ExportedFwAttachment> ExportFwAttachments(IReadOnlyCollection<int>? onlyFwVersionIds = null)
    {
        var result = new List<ExportedFwAttachment>();
        if (onlyFwVersionIds is not null && onlyFwVersionIds.Count == 0) return result;
        var filter = onlyFwVersionIds is null ? "" : $" AND fv.id IN ({string.Join(",", onlyFwVersionIds)})";

        using var r = ExecuteReader($"""
            SELECT a.sync_id, a.filename, a.disk_path, a.kind, a.comment, a.added_by, a.added_at,
                   a.deleted_at, a.updated_at,
                   fv.sync_id AS fw_sync_id, fv.version_raw, fv.config_name,
                   es.name AS subtype_name, es.sync_id AS subtype_sync_id, eg.name AS group_name,
                   cm.name AS ctrl_name, cm.sync_id AS controller_sync_id
            FROM fw_attachments a
            JOIN fw_versions       fv ON a.fw_version_id = fv.id
            JOIN equipment_subtypes es ON fv.subtype_id   = es.id
            JOIN equipment_groups   eg ON es.group_id     = eg.id
            JOIN controller_models  cm ON fv.controller_id = cm.id
            WHERE fv.is_local_only = 0{filter}
            ORDER BY a.id
            """);
        while (r.Read())
            result.Add(new ExportedFwAttachment
            {
                SyncId = GetString(r, "sync_id"), FwSyncId = GetString(r, "fw_sync_id"),
                Filename = GetString(r, "filename"), DiskPath = GetString(r, "disk_path"),
                Kind = GetString(r, "kind"), Comment = GetString(r, "comment"),
                AddedBy = GetString(r, "added_by"), AddedAt = GetString(r, "added_at"),
                DeletedAt = GetString(r, "deleted_at"), UpdatedAt = GetString(r, "updated_at"),
                VersionRaw = GetString(r, "version_raw"), ConfigName = GetString(r, "config_name"),
                SubtypeName = GetString(r, "subtype_name"), SubtypeSyncId = GetString(r, "subtype_sync_id"),
                GroupName = GetString(r, "group_name"),
                ControllerName = GetString(r, "ctrl_name"), ControllerSyncId = GetString(r, "controller_sync_id"),
            });
        return result;
    }

    /// <summary>Computes what an import WOULD do without writing anything — powers the config-update
    /// banner's "Подробно" view so the operator can see who changed what before committing.</summary>
    public ImportCounts PreviewImportHierarchyData(HierarchyExportData data, bool authoritative = false) => ImportHierarchyDataCore(data, apply: false, authoritative);

    /// <summary>Applies the import for real. Catalog tables (groups/subtypes/controllers/
    /// modifications) are matched by SyncId first (falls back to name for older exports/first
    /// contact) and updated IN PLACE — deleting and re-inserting a "renamed" row would silently
    /// orphan or (with foreign_keys=ON) outright fail against any locally-uploaded firmware under
    /// it. Groups/subtypes/controllers ALSO get their deletion mirrored UNCONDITIONALLY (see the
    /// three dedicated blocks below, each guarded by "nothing local still references this row") —
    /// without that, a row deleted on one machine would resurrect the moment any sync partner (or a
    /// stale JSON on a shared drive) still listed it; this is exactly what kept bringing the FORTUS
    /// controller back. This already means an absent row is removed even if the receiving machine
    /// had it and the exporting one never did — i.e. these three are effectively always "authoritative"
    /// for their own table, regardless of the <paramref name="authoritative"/> flag below.
    ///
    /// Everything else historically stayed additive-only against plain absence (see
    /// <paramref name="authoritative"/> below for what changes that): modifications had no deletion
    /// mirror at all (nothing literally FK-references a modification row — fw_versions/reservations
    /// match a modification by VALUE, controller_id+hw_version, not by id — so a stray one just sat
    /// there forever), and tags/allowed_extensions/manufacturers use the LWW timestamp scheme in
    /// ImportFlatList (a name absent from an incoming snapshot means "the other side doesn't know
    /// about it yet", not "delete it" — see that method's own doc for why blind mirroring there used
    /// to eat freshly-added entries). fw_versions/param_files themselves stay additive-only always —
    /// each install may have uploads the exporting machine never saw. fw_versions is the one
    /// exception within that: an explicit deletion (Database.TombstoneFwVersion) DOES mirror, via a
    /// deleted_at tombstone kept on the row instead of a bare DELETE — see the dedicated block below.
    ///
    /// <paramref name="authoritative"/> (Эталонная синхронизация) — true when the incoming snapshot
    /// was pushed via NetworkSyncView's "Сделать это состояние эталонным для всех" (see
    /// ConfigSyncService.PrepareExport/SharedConfigSnapshot.Authoritative). Extends the SAME
    /// full-mirror-with-FK-guard treatment groups/subtypes/controllers already always get to the
    /// remaining catalog entities — controller_modifications, param_manufacturers, tags,
    /// allowed_extensions, allowed_extensions_hmi, allowed_extensions_schematic — for exactly this
    /// one import. This is what closes the gap those tables didn't have: a junk catalog row that originated on some OTHER
    /// machine, which the "authoritative" machine never had in the first place, has nothing to
    /// tombstone against — plain absence from the admin's snapshot is the only signal there ever is.
    /// When false (the default — every existing caller), behavior is byte-for-byte what it was
    /// before this parameter existed.</summary>
    public ImportCounts ImportHierarchyData(HierarchyExportData data, bool authoritative = false) => ImportHierarchyDataCore(data, apply: true, authoritative);

    /// <summary>Задача 1 (эталонная синхронизация) — предпросмотр разницы ПЕРЕД отправкой: что
    /// добавится/удалится по каждой из восьми справочных категорий, если <paramref name="local"/>
    /// (свежий ExportHierarchyData этой машины — то, что уйдёт в эталон) станет полной заменой того,
    /// что прямо сейчас лежит в общем конфиге на диске (<paramref name="onDisk"/> — снимок,
    /// прочитанный и разобранный ConfigSyncService.ReadCurrentDiskHierarchyAsync). Администратор не
    /// видит чужие базы данных, поэтому и это сравнение — не то же самое, что реально произойдёт на
    /// каждой конкретной принимающей машине (там ещё сработает мягкий FK-предохранитель из
    /// ImportHierarchyDataCore/MirrorFlatListDeletions, которого здесь намеренно нет — эта машина не
    /// знает, что ещё используется на чужих машинах); это лучшее доступное приближение — диск как
    /// прокси для «того, что сейчас применяют получатели».
    ///
    /// Чисто по именам (без sync_id) — предпросмотр должен быть понятен человеку, читающему список
    /// перед необратимой отправкой, а не только машине; сравнение регистронезависимое, как и
    /// остальные плоские списки-справочники ниже (ImportFlatList/MirrorFlatListDeletions).</summary>
    public static AuthoritativeSyncDiff PreviewAuthoritativeDiff(HierarchyExportData local, HierarchyExportData onDisk)
    {
        var categories = new List<AuthoritativeDiffCategory>
        {
            DiffCategory("Типы шкафов",
                local.EquipmentGroups.Select(g => g.Name),
                onDisk.EquipmentGroups.Select(g => g.Name)),
            DiffCategory("Подтипы",
                local.EquipmentSubtypes.Select(s => $"{s.GroupName} / {s.Name}"),
                onDisk.EquipmentSubtypes.Select(s => $"{s.GroupName} / {s.Name}")),
            DiffCategory("Контроллеры",
                local.ControllerModels.Select(c => c.Name),
                onDisk.ControllerModels.Select(c => c.Name)),
            DiffCategory("Модификации контроллеров",
                local.ControllerModifications.Select(m => $"{m.ControllerName} / {m.DisplayName}"),
                onDisk.ControllerModifications.Select(m => $"{m.ControllerName} / {m.DisplayName}")),
            DiffCategory("Производители ПЧ/УПП",
                (local.ParamManufacturers ?? new()).Select(m => m.Name),
                (onDisk.ParamManufacturers ?? new()).Select(m => m.Name)),
            DiffCategory("Теги",
                local.Tags ?? new(),
                onDisk.Tags ?? new()),
            DiffCategory("Виды доп. материалов",
                local.FwAttachmentKinds ?? new(),
                onDisk.FwAttachmentKinds ?? new()),
            DiffCategory("Разрешённые расширения",
                local.AllowedExtensions ?? new(),
                onDisk.AllowedExtensions ?? new()),
            DiffCategory("Разрешённые расширения HMI",
                local.AllowedExtensionsHmi ?? new(),
                onDisk.AllowedExtensionsHmi ?? new()),
            DiffCategory("Разрешённые расширения поиска схем",
                local.AllowedExtensionsSchematic ?? new(),
                onDisk.AllowedExtensionsSchematic ?? new()),
            // Файлы параметров — единственная категория здесь, которая относится не к справочнику, а
            // к данным: эталонный снимок теперь снимает у получателей записи параметров, которых в
            // нём нет (см. ImportParamFiles). Операция обратимая (запись архивируется, файл на диске
            // остаётся), но человек обязан видеть список ДО отправки, а не узнавать постфактум.
            // Только живые записи: архивные — это уже принятые всеми тумбстоуны, показывать их как
            // «исчезнет» нечестно.
            DiffCategory("Файлы параметров",
                local.ParamFiles.Where(p => p.Archived == 0).Select(ParamFileDiffLabel),
                onDisk.ParamFiles.Where(p => p.Archived == 0).Select(ParamFileDiffLabel)),
            // Паспорта из синхронизации убраны (см. ExportHierarchyData) — своей категории здесь
            // больше нет.
        };
        return new AuthoritativeSyncDiff(categories);
    }

    /// <summary>Человекочитаемый адрес файла параметров для предпросмотра эталонной синхронизации:
    /// одного имени файла мало (одноимённые файлы под разными подтипами/производителями — норма).</summary>
    private static string ParamFileDiffLabel(ExportedParamFile p) =>
        $"{p.GroupName} / {p.SubtypeName} / {p.Manufacturer} / {p.Filename}";

    /// <summary>Одна категория PreviewAuthoritativeDiff — множественная разница по строковым именам,
    /// регистронезависимо и с обрезкой пробелов, как и везде в плоских списках-справочниках этого
    /// файла. Added/Removed отсортированы для стабильного, предсказуемого порядка в UI.</summary>
    private static AuthoritativeDiffCategory DiffCategory(string label, IEnumerable<string> localNames, IEnumerable<string> diskNames)
    {
        var local = new HashSet<string>(localNames.Select(n => n.Trim()).Where(n => n.Length > 0), StringComparer.OrdinalIgnoreCase);
        var disk = new HashSet<string>(diskNames.Select(n => n.Trim()).Where(n => n.Length > 0), StringComparer.OrdinalIgnoreCase);

        var added = local.Where(n => !disk.Contains(n)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        var removed = disk.Where(n => !local.Contains(n)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        return new AuthoritativeDiffCategory(label, added, removed);
    }

    /// <summary>Согласует один плоский список-справочник (производители/теги/расширения) по
    /// отметкам времени из flat_list_state вместо прежнего слепого зеркала (см. Database.FlatLists.cs
    /// о том, почему зеркало теряло только что добавленные записи).
    ///
    /// Правила ровно два:
    ///   • по каждому имени, о котором у входящей стороны есть отметка СВЕЖЕЕ нашей, применяем её
    ///     состояние — добавляем или удаляем имя и запоминаем чужие отметки как свои;
    ///   • имя, встреченное в списке, но без отметок ни у кого, просто добавляем, если его нет —
    ///     кроме случая, когда локально оно осознанно удалено (локальная отметка это помнит).
    /// Обратного правила «чего нет в чужом списке — удалить» больше нет: отсутствие имени у
    /// собеседника означает лишь то, что он о нём не знает, а не то, что его удалили.
    ///
    /// addLocal/removeLocal — сырые операции над самой таблицей списка. Публичные Add*/Delete*
    /// сами проставляют отметку «сейчас», поэтому чужие отметки записываются ПОСЛЕ вызова, затирая
    /// её; иначе применённое чужое удаление выглядело бы как наше собственное, только что
    /// сделанное, и поехало бы обратно уже как более свежее событие.</summary>
    private void ImportFlatList(string kind, IEnumerable<string> incomingNames, List<ExportedFlatListState>? incomingState,
        bool apply, Func<List<string>> getLocalNames, Action<string> addLocal, Action<string> removeLocal,
        Action countAdded, Action countRemoved)
    {
        var localNames = new HashSet<string>(getLocalNames(), StringComparer.OrdinalIgnoreCase);
        var localState = FlatStateByName(kind);

        var states = (incomingState ?? new()).Where(s => s.Kind == kind).ToList();
        foreach (var s in states)
        {
            var name = s.Name.Trim();
            if (name.Length == 0) continue;

            var incomingLast = string.CompareOrdinal(s.RevivedAt, s.DeletedAt) >= 0 ? s.RevivedAt : s.DeletedAt;
            var localLast = localState.TryGetValue(name, out var local) ? local.LastEventAt : "";
            if (string.CompareOrdinal(incomingLast, localLast) <= 0) continue;

            var incomingAlive = string.CompareOrdinal(s.RevivedAt, s.DeletedAt) >= 0;
            if (incomingAlive && !localNames.Contains(name))
            {
                countAdded();
                if (apply) { addLocal(name); localNames.Add(name); }
            }
            else if (!incomingAlive && localNames.Contains(name))
            {
                countRemoved();
                if (apply) { removeLocal(name); localNames.Remove(name); }
            }
            if (apply) SetFlatListState(kind, name, s.DeletedAt, s.RevivedAt);
        }

        var withState = new HashSet<string>(states.Select(s => s.Name.Trim()), StringComparer.OrdinalIgnoreCase);
        foreach (var raw in incomingNames)
        {
            var name = raw.Trim();
            if (name.Length == 0 || withState.Contains(name) || localNames.Contains(name)) continue;
            if (localState.TryGetValue(name, out var known) && !known.IsAlive) continue;

            countAdded();
            if (apply) { addLocal(name); localNames.Add(name); }
        }
    }

    /// <summary>Отметки одного плоского списка, разобранные по имени так, как их сравнивает
    /// ОСТАЛЬНОЙ код — <see cref="StringComparer.OrdinalIgnoreCase"/>.
    ///
    /// <b>Почему это не <c>ToDictionary</c>.</b> Первичный ключ flat_list_state — (kind, name) с
    /// <c>COLLATE NOCASE</c>, и раньше отсюда напрашивался прямой <c>ToDictionary(s =&gt; s.Name, …,
    /// OrdinalIgnoreCase)</c>: раз база не даёт двух имён, различающихся только регистром, то и
    /// ключи уникальны. Не даёт она их только в ASCII — <c>NOCASE</c> в SQLite сворачивает регистр
    /// ровно у латиницы, кириллицу не трогает вовсе. Поэтому «ПИ» и «пи» — две совершенно законные
    /// строки таблицы, а для .NET это ОДИН ключ, и построение словаря падало с
    /// «An item with the same key has already been added. Key: ПИ». Падало на КАЖДОМ тике приёма
    /// конфига, то есть весь рабочий день, и каждый раз давало уведомление об ошибке синхронизации.
    ///
    /// Разошедшиеся написания сводим тем же правилом, что и весь остальной обмен — побеждает более
    /// свежая отметка (LWW). Терять здесь нечего: обе строки описывают одно и то же имя списка,
    /// просто набранное когда-то по-разному.</summary>
    private Dictionary<string, FlatListState> FlatStateByName(string kind)
    {
        var result = new Dictionary<string, FlatListState>(StringComparer.OrdinalIgnoreCase);
        foreach (var state in GetFlatListState())
        {
            if (state.Kind != kind) continue;
            var name = state.Name.Trim();
            if (name.Length == 0) continue;
            if (result.TryGetValue(name, out var kept) &&
                string.CompareOrdinal(kept.LastEventAt, state.LastEventAt) >= 0) continue;
            result[name] = state;
        }
        return result;
    }

    /// <summary>Эталонная синхронизация (authoritative=true) — дополнительный проход поверх
    /// ImportFlatList: удаляет локальную запись плоского списка, которой нет во входящем ПОЛНОМ
    /// снимке вообще (ни живой, ни с отметкой удаления) — см. вызов в ImportHierarchyDataCore для
    /// того, почему обычный ImportFlatList намеренно этого не делает. isUsedLocally — необязательный
    /// «мягкий» предохранитель (null — не нужен, как у allowed_extensions).
    ///
    /// <paramref name="incomingStateNames"/> — имена из data.FlatListState для ЭТОГО kind (живые И
    /// удалённые, см. вызовы ниже) — БАГ-ФИКС: раньше сюда передавали только incomingNames (живой
    /// список), из-за чего имя с явной отметкой УДАЛЕНИЯ (значит уже полностью решённое чуть выше, в
    /// ImportFlatList, по LWW-таймстемпам) выглядело как «входящей стороне вообще неизвестно» и
    /// попадало под этот, более грубый, проход ВТОРОЙ раз. В preview (apply=false) это удваивало
    /// TagsRemoved/ManufacturersRemoved и т.п. для одного и того же имени (ImportFlatList уже
    /// посчитал его как удаление, потом этот проход считал снова). В реальном apply опаснее: если
    /// ImportFlatList сознательно ОСТАВИЛ имя как есть, потому что ЛОКАЛЬНАЯ отметка (например,
    /// более свежее возвращение) новее входящей отметки удаления — этот проход, не зная о состоянии
    /// вообще, всё равно удалял бы его, стирая то самое более свежее локальное решение, которое LWW-
    /// merge выше специально сохранил. Имя с любой отметкой уже полностью в ведении ImportFlatList —
    /// трогать его здесь второй раз нельзя; сюда должны попадать только имена, у которых нет вообще
    /// никакого следа во входящем снимке (ни в живом списке, ни в flat_list_state).</summary>
    private void MirrorFlatListDeletions(Func<List<string>> getLocalNames, Action<string> removeLocal,
        IEnumerable<string> incomingNames, IEnumerable<string> incomingStateNames, Func<string, bool>? isUsedLocally, bool apply,
        Action countRemoved, Action countSkipped)
    {
        var incoming = new HashSet<string>(
            incomingNames.Concat(incomingStateNames).Select(n => n.Trim()).Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        foreach (var name in getLocalNames())
        {
            if (incoming.Contains(name)) continue;
            if (isUsedLocally is not null && isUsedLocally(name))
            {
                countSkipped();
                continue;
            }

            countRemoved();
            if (apply) removeLocal(name);
        }
    }

    /// <summary>Слова-теги, ещё встречающиеся в fw_versions.tags/param_files.tags этой машины —
    /// «мягкий» FK-предохранитель для MirrorFlatListDeletions(тегов): удалить справочную запись тега,
    /// пока прошивка/файл параметров с этим тегом ещё локально существует, значит молча потерять то,
    /// чем он был помечен — DeleteTag сам по себе БЫ вычистил тег из этих строк (см. ReplaceTagInColumn
    /// в Database.Tags.cs), а цель эталонной синхронизации — не трогать данные вовсе, только справочник.</summary>
    private HashSet<string> CollectUsedTagWords()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Collect(string table)
        {
            using var r = ExecuteReader($"SELECT tags FROM {table} WHERE tags IS NOT NULL AND tags != ''");
            while (r.Read())
                foreach (var w in Services.TagString.Parse(r.GetString(0)))
                    used.Add(w);
        }
        Collect("fw_versions");
        Collect("param_files");
        return used;
    }

    /// <summary>Тот же предохранитель, что CollectUsedTagWords, только для видов доп. материалов:
    /// fw_attachments.kind хранит вид точным именем, строкой, без разбора на слова.</summary>
    private HashSet<string> CollectUsedAttachmentKinds()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var r = ExecuteReader("SELECT DISTINCT kind FROM fw_attachments WHERE deleted_at='' AND kind != ''");
        while (r.Read())
            used.Add(r.GetString(0));
        return used;
    }

    /// <summary>Тот же предохранитель, что CollectUsedTagWords, только для производителей ПЧ/УПП —
    /// param_files.manufacturer хранит точное имя строкой, без разбора на слова.</summary>
    private HashSet<string> CollectUsedManufacturers()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var r = ExecuteReader("SELECT DISTINCT manufacturer FROM param_files WHERE manufacturer IS NOT NULL AND manufacturer != ''");
        while (r.Read())
            used.Add(r.GetString(0));
        return used;
    }

    private ImportCounts ImportHierarchyDataCore(HierarchyExportData data, bool apply, bool authoritative = false)
    {
        var counts = new ImportCounts();

        // ⚠️ КАРАНТИН СНИМКА ОТ УСТАРЕВШЕЙ МАШИНЫ.
        //
        // Почти каждая живучая беда этого года приезжала со старой версии: удалённый подтип
        // воскресал, прошивки висели в модерации вечно, снятый тег возвращался. Чинилось это в
        // новой версии — и разъезжалось обратно с той машины, где осталась старая, и так по кругу,
        // пока обе в обмене.
        //
        // Поэтому снимок, собранный версией ниже минимальной (ConfigService.MinAppVersion), не
        // применяется ВООБЩЕ: не по строкам, не частично — целиком. Частичный приём здесь был бы
        // худшим из вариантов: половина правок доезжает, половина нет, и расхождение становится
        // необъяснимым. Сам отправитель при этом ничего не теряет — у него его правки остаются.
        //
        // Подписи у снимка нет вовсе (старая версия её не умеет) — это и есть тот самый случай,
        // ради которого правило вводилось, см. VersionGate.IsTrusted.
        //
        // ⚠️ ТОЛЬКО В БЕТЕ — И ПОСЛЕ ВЫПУСКА 2.2 ТОЖЕ. Остальная переделка 2.x выпущена, карантин
        // осознанно оставлен в бете: ошибка в min_app_version выкидывает из обмена всю контору
        // разом, и проверять это надо на живых машинах, а не на всех сразу. Вторая половина
        // правила — окно «вы устарели» (MainWindow.WarnIfOutdated), и выпускать их можно только
        // вместе.
        //
        // Рабочие машины снимок принимают как раньше; подпись они при этом ставят (см. экспорт
        // выше), и благодаря ей бета видит, у кого какая версия, не меняя ничего у них.
        var minimum = Domain.AppIdentity.IsBeta ? GetSetting("min_app_version") : "";
        if (!Services.VersionGate.IsTrusted(data.SenderVersion, minimum))
        {
            counts.QuarantinedSender = string.IsNullOrWhiteSpace(data.SenderVersion) ? "неизвестной версии" : data.SenderVersion;
            if (apply && !string.IsNullOrWhiteSpace(data.SenderOriginId))
            {
                // Отметить машину в списке подключений, чтобы было видно, кого пинать: отказ без
                // имени — это загадка, а не сообщение.
                MergeParticipants(new[]
                {
                    new SyncParticipant
                    {
                        OriginId = data.SenderOriginId!,
                        AppVersion = data.SenderVersion ?? "",
                        LastSeenAt = NowIsoPrecise(),
                    },
                });
                SetParticipantBlocked(data.SenderOriginId!, true);
            }
            return counts;
        }
        // Captured ONCE per import pass, not per-row — every row that successfully reconciles in
        // THIS pass (inserted, updated, or confirmed-already-matching) shares the same watermark,
        // representing "as of this sync, both sides are known to agree on this row". See
        // ClassifyHierarchyChange for how it's used to tell a genuine two-sided edit apart from a
        // normal one-sided update. Never touched when apply is false (preview must be side-effect-free).
        var syncNow = NowIso();

        // Как у flat_list_state: побеждает последнее явное удаление/восстановление.
        // Состояние нужно и предпросмотру, а изменения одних надгробий тоже должны вызвать Apply.
        var seedState = GetSeedState().ToDictionary(s => (s.Kind, s.ParentName, s.Name));
        foreach (var state in data.HierarchySeedState ?? new())
        {
            if (state.Kind is not (SeedGroup or SeedSubtype or SeedController or SeedModification)) continue;
            var key = (state.Kind, state.ParentName, state.Name);
            if (seedState.TryGetValue(key, out var local) &&
                (string.CompareOrdinal(state.LastEventAt, local.LastEventAt) < 0 ||
                 (state.LastEventAt == local.LastEventAt && (!state.IsDeleted || local.IsDeleted)))) continue;
            seedState[key] = state;
            counts.SeedHierarchyStatesChanged++;
            if (apply) SaveSeedState(state);
        }
        bool SeedDeleted(string kind, string parent, string name) =>
            seedState.TryGetValue((kind, parent, name), out var state) && state.IsDeleted;
        bool SeedRevived(string kind, string parent, string name) =>
            seedState.TryGetValue((kind, parent, name), out var state) && !state.IsDeleted && state.RevivedAt.Length > 0;
        bool GroupDeleted(string name) => SeedDeleted(SeedGroup, "", name);
        bool SubtypeSeedDeleted(string group, string name) => GroupDeleted(group) || SeedDeleted(SeedSubtype, group, name);
        bool ControllerDeleted(string name) => SeedDeleted(SeedController, "", name);
        bool ModificationDeleted(string controller, string name) => ControllerDeleted(controller) || SeedDeleted(SeedModification, controller, name);

        // ── Groups (upsert by sync_id, fallback to name) ────────────────────────
        var groupSyncToId = new Dictionary<string, int>();
        var matchedGroupIds = new HashSet<int>();
        foreach (var g in data.EquipmentGroups)
        {
            if (GroupDeleted(g.Name)) continue;
            var existing = FindBySyncOrName("equipment_groups", g.SyncId, "name", g.Name);
            if (existing is null)
            {
                counts.GroupsAdded++;
                if (apply)
                {
                    var sync = string.IsNullOrEmpty(g.SyncId) ? Guid.NewGuid().ToString() : g.SyncId;
                    var updatedAt = string.IsNullOrEmpty(g.UpdatedAt) ? syncNow : g.UpdatedAt;
                    ExecuteNonQuery("INSERT INTO equipment_groups(name,prefix,sort_order,sync_id,updated_at) VALUES(@n,@p,@s,@sy,@u)", cmd =>
                    {
                        cmd.Parameters.AddWithValue("@n", g.Name); cmd.Parameters.AddWithValue("@p", g.Prefix);
                        cmd.Parameters.AddWithValue("@s", g.SortOrder); cmd.Parameters.AddWithValue("@sy", sync);
                        cmd.Parameters.AddWithValue("@u", updatedAt);
                    });
                    if (!string.IsNullOrEmpty(g.SyncId)) groupSyncToId[g.SyncId] = Convert.ToInt32(ExecuteScalar("SELECT last_insert_rowid()"));
                    SetHierarchyWatermark(sync, syncNow);
                }
                continue;
            }
            var (id, name, prefix, sort, localSyncId, localUpdatedAt) = existing.Value;
            matchedGroupIds.Add(id);
            if (!string.IsNullOrEmpty(g.SyncId)) groupSyncToId[g.SyncId] = id;
            // First contact between two independently-seeded databases: this row matched by NAME,
            // not sync_id (their sync_ids started out different, generated independently). Adopt
            // the incoming sync_id now so a FUTURE rename can correlate via sync_id instead of name.
            var adoptSyncId = !string.IsNullOrEmpty(g.SyncId) && g.SyncId != localSyncId;
            var effectiveSyncId = adoptSyncId ? g.SyncId : localSyncId;
            if (name != g.Name || prefix != g.Prefix || sort != g.SortOrder)
            {
                var (conflict, applyIncoming) = ClassifyHierarchyChange(effectiveSyncId, localUpdatedAt, g.UpdatedAt);
                if (conflict)
                {
                    counts.ConflictsFound++;
                    if (apply)
                        RecordPendingConflict("group", effectiveSyncId, id, $"Группа «{name}»",
                            JsonSerializer.Serialize(new ExportedGroup { SyncId = effectiveSyncId, Name = name, Prefix = prefix, SortOrder = sort, UpdatedAt = localUpdatedAt }),
                            JsonSerializer.Serialize(g));
                }
                else if (applyIncoming)
                {
                    counts.GroupsUpdated++;
                    if (apply)
                    {
                        ExecuteNonQuery("UPDATE equipment_groups SET name=@n, prefix=@p, sort_order=@s, sync_id=@sy, updated_at=@u WHERE id=@id", cmd =>
                        {
                            cmd.Parameters.AddWithValue("@n", g.Name); cmd.Parameters.AddWithValue("@p", g.Prefix);
                            cmd.Parameters.AddWithValue("@s", g.SortOrder); cmd.Parameters.AddWithValue("@id", id);
                            cmd.Parameters.AddWithValue("@sy", effectiveSyncId);
                            cmd.Parameters.AddWithValue("@u", string.IsNullOrEmpty(g.UpdatedAt) ? syncNow : g.UpdatedAt);
                        });
                        SetHierarchyWatermark(effectiveSyncId, syncNow);
                    }
                }
                else if (apply)
                {
                    // Local wins (unchanged, or newer than the incoming snapshot) — nothing to write
                    // to the row itself, but the sync_id may still need adopting, and the watermark
                    // still advances (both sides were compared just now, even though local kept its
                    // own value).
                    if (adoptSyncId)
                        ExecuteNonQuery("UPDATE equipment_groups SET sync_id=@sy WHERE id=@id", cmd =>
                        { cmd.Parameters.AddWithValue("@sy", g.SyncId); cmd.Parameters.AddWithValue("@id", id); });
                    SetHierarchyWatermark(effectiveSyncId, syncNow);
                }
            }
            else
            {
                if (adoptSyncId && apply)
                    ExecuteNonQuery("UPDATE equipment_groups SET sync_id=@sy WHERE id=@id", cmd =>
                    { cmd.Parameters.AddWithValue("@sy", g.SyncId); cmd.Parameters.AddWithValue("@id", id); });
                if (apply) SetHierarchyWatermark(effectiveSyncId, syncNow);
            }
        }

        // ── НАДГРОБИЯ ИЕРАРХИИ ─────────────────────────────────────────────────
        //
        // Принимаются ПЕРВЫМИ, до разбора самих подтипов: дальше по ним решается, какие входящие
        // записи не заводить обратно. Знание о том, что подтип удалён, распространяется так же, как
        // сам справочник, — иначе каждая машина узнавала бы об удалении только от того, кто удалял,
        // а между собой они по-прежнему воскрешали бы его друг у друга.
        // ⚠️ Входящие надгробия держим ещё и СПИСКОМ в памяти, а не только пишем в базу: при
        // предпросмотре (apply: false) в базу ничего не пишется, и проверка «удалён ли подтип»,
        // заглядывающая только в базу, показала бы одно, а настоящий приём сделал бы другое. Отчёт
        // перед необратимой отправкой обязан совпадать с тем, что произойдёт.
        var incomingTombstones = new Dictionary<string, string>(StringComparer.Ordinal);
        var revivedSeedLabels = seedState.Values.Where(s => !s.IsDeleted && s.RevivedAt.Length > 0)
            .Select(s => (s.Kind, Label: s.ParentName.Length == 0 ? s.Name : $"{s.ParentName} / {s.Name}"))
            .ToHashSet();
        if (apply)
            foreach (var state in seedState.Values.Where(s => !s.IsDeleted && s.RevivedAt.Length > 0))
                ForgetSeedHierarchyDeletion(state.Kind, state.ParentName, state.Name);
        foreach (var t in data.HierarchyTombstones ?? new List<ExportedTombstone>())
        {
            if (revivedSeedLabels.Contains((t.Kind, t.Label))) continue;
            if (string.IsNullOrWhiteSpace(t.SyncId)) continue;
            if (string.Equals(t.Kind, TombstoneSubtype, StringComparison.OrdinalIgnoreCase))
                incomingTombstones[t.SyncId.Trim()] = t.DeletedAt ?? "";
            if (apply) MarkHierarchyDeleted(t.Kind, t.SyncId, t.Label, t.DeletedAt);
        }

        // Надгробие ПО ИМЕНИ — вторая попытка узнать удалённое, когда идентификаторы не сошлись
        // (см. Database.TombstoneNameKey). Именно из-за этого подтип возвращался «пять раз подряд»:
        // у строки, заведённой до появления обмена, sync_id пуст, а у коллеги на тот же подтип свой.
        string NameKeyOf(string? groupName, string? name) =>
            TombstoneNameKey($"{(groupName ?? "").Trim()} / {(name ?? "").Trim()}");

        // Удалён ли подтип — по входящему снимку ИЛИ по тому, что эта машина уже знает.
        bool SubtypeDeleted(string? syncId, string? incomingUpdatedAt)
        {
            if (string.IsNullOrWhiteSpace(syncId)) return false;

            if (incomingTombstones.TryGetValue(syncId!.Trim(), out var deletedAt))
            {
                if (string.IsNullOrWhiteSpace(incomingUpdatedAt)) return true;
                if (string.IsNullOrWhiteSpace(deletedAt)) return false;
                if (string.CompareOrdinal(deletedAt, incomingUpdatedAt) >= 0) return true;
            }

            return DeletedLaterThan(TombstoneSubtype, syncId, incomingUpdatedAt);
        }

        // Тот же вопрос, но по имени: «тип / подтип». Правило сравнения ровно то же — входящая
        // запись возвращается, только если её правка СВЕЖЕЕ удаления. Поэтому заново заведённый
        // под тем же именем подтип приедет нормально, а давно удалённый — нет.
        bool SubtypeDeletedByName(string? groupName, string? name, string? incomingUpdatedAt)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            var key = NameKeyOf(groupName, name);

            if (incomingTombstones.TryGetValue(key, out var deletedAt))
            {
                if (string.IsNullOrWhiteSpace(incomingUpdatedAt)) return true;
                if (string.IsNullOrWhiteSpace(deletedAt)) return false;
                if (string.CompareOrdinal(deletedAt, incomingUpdatedAt) >= 0) return true;
            }

            return DeletedLaterThan(TombstoneSubtype, key, incomingUpdatedAt);
        }

        // ── Subtypes (upsert by sync_id, fallback to (group,name)) ──────────────
        var subtypeSyncToId = new Dictionary<string, int>();
        // Строки, которые входящий снимок ОПОЗНАЛ. Нужен зеркалированию удалений ниже: оно
        // считает пропавшим всё, чьего sync_id нет во входящем наборе, а у машины, с которой мы
        // по sync_id ещё не сошлись, на тот же подтип свой идентификатор. Без этого набора
        // каждая такая пара машин удаляла друг у друга подтипы и тут же заводила их заново —
        // «удаляю НГР-2.0 в десятый раз, а оно само подтягивается».
        var matchedSubtypeIds = new HashSet<int>();
        foreach (var s in data.EquipmentSubtypes)
        {
            if (SubtypeSeedDeleted(s.GroupName, s.Name)) continue;
            var groupId = ResolveId("equipment_groups", s.GroupSyncId, groupSyncToId, "name", s.GroupName);
            if (groupId is null) continue;

            var existing = FindSubtype(s.SyncId, groupId.Value, s.Name, s.PrevName);
            if (existing is null)
            {
                // УДАЛЁННОЕ НЕ ЗАВОДИМ ОБРАТНО. Коллега мог не повторить удаление у себя (под
                // подтипом остались версии — см. SubtypesSkippedDelete ниже) и прислать подтип
                // живым. Если удаление позже его последней правки, побеждает удаление; если он
                // правил подтип ПОСЛЕ удаления — побеждает правка, как и везде в обмене.
                // Спрашиваем ДВАЖДЫ: по идентификатору и по имени. Второе нужно там, где машины
                // идентификаторами ещё не сошлись или где у строки его нет вовсе, — именно этот
                // случай и давал «удаляю пятый раз, а оно возвращается».
                var seedRevived = SeedRevived(SeedSubtype, s.GroupName, s.Name);
                if (!seedRevived && (SubtypeDeleted(s.SyncId, s.UpdatedAt) || SubtypeDeletedByName(s.GroupName, s.Name, s.UpdatedAt)))
                {
                    counts.SubtypesSkippedResurrect++;
                    continue;
                }

                counts.SubtypesAdded++;
                if (apply)
                {
                    var sync = string.IsNullOrEmpty(s.SyncId) ? Guid.NewGuid().ToString() : s.SyncId;
                    var updatedAt = string.IsNullOrEmpty(s.UpdatedAt) ? syncNow : s.UpdatedAt;
                    ExecuteNonQuery("INSERT INTO equipment_subtypes(group_id,name,prefix,folder_name,sort_order,sync_id,updated_at,no_instruction,hidden) VALUES(@g,@n,@p,@f,@s,@sy,@u,@ni,@h)", cmd =>
                    {
                        cmd.Parameters.AddWithValue("@g", groupId.Value); cmd.Parameters.AddWithValue("@n", s.Name);
                        cmd.Parameters.AddWithValue("@p", s.Prefix); cmd.Parameters.AddWithValue("@f", string.IsNullOrEmpty(s.FolderName) ? s.Name : s.FolderName);
                        cmd.Parameters.AddWithValue("@s", s.SortOrder); cmd.Parameters.AddWithValue("@sy", sync);
                        cmd.Parameters.AddWithValue("@u", updatedAt);
                        cmd.Parameters.AddWithValue("@ni", s.NoInstruction ? 1 : 0);
                        cmd.Parameters.AddWithValue("@h", s.Hidden ? 1 : 0);
                    });
                    if (!string.IsNullOrEmpty(s.SyncId)) subtypeSyncToId[s.SyncId] = Convert.ToInt32(ExecuteScalar("SELECT last_insert_rowid()"));
                    SetHierarchyWatermark(sync, syncNow);
                }
                continue;
            }
            var (id, name, prefix, folder, sort, localSyncId, localUpdatedAt, staleForName) = existing.Value;
            // Снимок опознал эту нашу строку — неважно, по sync_id, по имени или по прежнему имени.
            // Значит подтип у отправителя ЕСТЬ, и зеркалить удаление ниже по нему нельзя.
            matchedSubtypeIds.Add(id);
            // Привязку sync_id -> наша строка ставим В ЛЮБОМ случае, даже для устаревшего снимка:
            // прошивки и резервы из него принадлежат именно этому подтипу, и без карты они осели бы
            // в никуда.
            if (!string.IsNullOrEmpty(s.SyncId)) subtypeSyncToId[s.SyncId] = id;

            // Снимок опознан по нашему ПРЕЖНЕМУ имени — значит эта машина переименования ещё не
            // получила. Её мнение об имени устарело по определению, и ни переименовывать себя
            // обратно, ни принимать её sync_id нельзя: иначе подтип «КПЧ» на каждом обмене
            // превращался бы обратно в «2.0», а следующий обмен возвращал бы его в «КПЧ». Именно
            // так выглядело «удаляю, а оно само подтягивается». Отставшая машина догонит сама: в
            // НАШЕМ снимке лежит prev_name, и она узнает свою строку по нему.
            if (staleForName) continue;

            // Признак «инструкции не будет» переносится ТОЛЬКО в сторону «поставлена» и мимо
            // разбора конфликтов выше — по той же причине, по которой синхронизация не переносит
            // удаления: машина со старой программой поля вовсе не присылает, и её молчание (false)
            // снимало бы галочку туда-сюда при каждом обмене. Снятие делается на каждой машине своими
            // руками — так же, как и удаление записей справочника.
            // У старых снимков нет и признака скрытого подтипа. Обе галочки только ставим.
            var markNoInstruction = s.NoInstruction && !SubtypeHasNoInstruction(id);
            var markHidden = s.Hidden && !SubtypeIsHidden(id);
            if (markNoInstruction || markHidden)
            {
                counts.SubtypesUpdated++;
                if (apply && markNoInstruction) SetSubtypeNoInstruction(id, true);
                if (apply && markHidden) SetSubtypeHidden(id, true);
            }
            var wantFolder = string.IsNullOrEmpty(s.FolderName) ? s.Name : s.FolderName;
            var adoptSyncId = !string.IsNullOrEmpty(s.SyncId) && s.SyncId != localSyncId;
            var effectiveSyncId = adoptSyncId ? s.SyncId : localSyncId;
            if (name != s.Name || prefix != s.Prefix || folder != wantFolder || sort != s.SortOrder)
            {
                var (conflict, applyIncoming) = ClassifyHierarchyChange(effectiveSyncId, localUpdatedAt, s.UpdatedAt);
                if (conflict)
                {
                    counts.ConflictsFound++;
                    if (apply)
                        RecordPendingConflict("subtype", effectiveSyncId, id, $"Подтип «{name}»",
                            JsonSerializer.Serialize(new ExportedSubType
                            {
                                SyncId = effectiveSyncId, Name = name, Prefix = prefix, FolderName = folder, SortOrder = sort,
                                UpdatedAt = localUpdatedAt, GroupName = s.GroupName, GroupSyncId = s.GroupSyncId,
                            }),
                            JsonSerializer.Serialize(s));
                }
                else if (applyIncoming)
                {
                    counts.SubtypesUpdated++;
                    if (apply)
                    {
                        // prev_name пишется и ЗДЕСЬ, а не только при переименовании своими руками
                        // (Database.Hierarchy.RenameEquipmentSubtype). Без этого машина, получившая
                        // переименование по синхронизации, забывала старое имя — и снимок машины,
                        // которая переименование ещё не получила и с нами по имени не сходилась
                        // (свой sync_id), заводил ВТОРОЙ подтип со старым именем в конце списка.
                        // Это и есть «2.0 вылезает из ниоткуда под индексом 7», который не помогало
                        // удалить руками: следующий же обмен приносил его снова.
                        //
                        // CASE, а не безусловная запись: правка одного префикса или порядка не
                        // должна затирать память о настоящем переименовании.
                        ExecuteNonQuery("UPDATE equipment_subtypes SET prev_name = CASE WHEN name <> @n THEN name ELSE prev_name END, name=@n, prefix=@p, folder_name=@f, sort_order=@s, sync_id=@sy, updated_at=@u WHERE id=@id", cmd =>
                        {
                            cmd.Parameters.AddWithValue("@n", s.Name); cmd.Parameters.AddWithValue("@p", s.Prefix);
                            cmd.Parameters.AddWithValue("@f", wantFolder); cmd.Parameters.AddWithValue("@s", s.SortOrder);
                            cmd.Parameters.AddWithValue("@id", id);
                            cmd.Parameters.AddWithValue("@sy", effectiveSyncId);
                            cmd.Parameters.AddWithValue("@u", string.IsNullOrEmpty(s.UpdatedAt) ? syncNow : s.UpdatedAt);
                        });
                        SetHierarchyWatermark(effectiveSyncId, syncNow);

                        // Подтип переименован — значит и папка на общем диске уже называется по-новому
                        // (её переименовала та машина, где правили). А пути прошивок И ФАЙЛОВ ПАРАМЕТРОВ
                        // на ЭТОЙ машине по-прежнему ведут на старое имя: у себя переименовывающая
                        // машина их переписала (HierarchyService.RenameSubtypeFolder → RemapPathPrefix),
                        // а до нас доехало только новое имя подтипа.
                        //
                        // Без этого у всех, кроме автора правки, ломались привязки: прошивки указывали
                        // в несуществующую папку, старое имя продолжало вылезать в путях, и поиск их
                        // не находил. Ровно это и случилось, когда «НГР / 2.0» переименовали в «КПЧ».
                        //
                        // Чиним заменой СЕГМЕНТА пути, а не его начала: корень у машин разный —
                        // у кого буква диска, у кого сетевой адрес (см. FirmwarePathLocalizer), и
                        // склеивать полный путь тут было бы неверно.
                        if (name != s.Name)
                            counts.PathsRemappedAfterRename += RemapSubtypeSegment(s.GroupName, name, s.Name);
                    }
                }
                else
                {
                    if (adoptSyncId) counts.SubtypeSyncIdsCorrelated++;
                    if (apply)
                    {
                        if (adoptSyncId)
                            ExecuteNonQuery("UPDATE equipment_subtypes SET sync_id=@sy WHERE id=@id", cmd =>
                            { cmd.Parameters.AddWithValue("@sy", s.SyncId); cmd.Parameters.AddWithValue("@id", id); });
                        SetHierarchyWatermark(effectiveSyncId, syncNow);
                    }
                }
            }
            else
            {
                if (adoptSyncId) counts.SubtypeSyncIdsCorrelated++;
                if (adoptSyncId && apply)
                    ExecuteNonQuery("UPDATE equipment_subtypes SET sync_id=@sy WHERE id=@id", cmd =>
                    { cmd.Parameters.AddWithValue("@sy", s.SyncId); cmd.Parameters.AddWithValue("@id", id); });
                if (apply) SetHierarchyWatermark(effectiveSyncId, syncNow);
            }
        }

        // ── Subtypes removed on the exporting machine — unlike groups/controllers/modifications
        //    above (upsert-only, see class doc: never deleted because fw_versions/param_files hold
        //    them by plain integer FK with no cascade), a subtype the operator explicitly deleted
        //    used to never disappear on any OTHER machine ("resurrected" subtype, reported live).
        //    Safe to mirror the deletion here because it's a full, unfiltered snapshot (same
        //    reasoning as tags/allowed_extensions) — but only for a subtype nothing local still
        //    references; one that still has uploads/params/reservations under it is left alone
        //    (SubtypesSkippedDelete) rather than orphaning that data or silently losing it.
        //    Rows without a sync_id predate this feature and are never auto-deleted — no reliable
        //    way to correlate them against the incoming set.
        var incomingSubtypeSyncIds = new HashSet<string>(
            data.EquipmentSubtypes.Where(s => !string.IsNullOrEmpty(s.SyncId) && !SubtypeSeedDeleted(s.GroupName, s.Name)).Select(s => s.SyncId));
        var localSubtypes = new List<(int Id, string SyncId, string GroupName, string Name)>();
        var removedSubtypeIds = new HashSet<int>();
        using (var r = ExecuteReader("""
            SELECT s.id, s.sync_id, g.name, s.name FROM equipment_subtypes s
            JOIN equipment_groups g ON g.id=s.group_id WHERE s.sync_id IS NOT NULL AND s.sync_id != ''
            """))
            while (r.Read())
                localSubtypes.Add((r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3)));

        foreach (var (id, syncId, groupName, name) in localSubtypes)
        {
            if (SeedRevived(SeedSubtype, groupName, name)) continue;
            if (incomingSubtypeSyncIds.Contains(syncId)) continue;
            if (matchedSubtypeIds.Contains(id)) continue; // опознан по имени/прежнему имени — не пропал

            var referenced = ExecuteScalar("""
                SELECT 1 WHERE EXISTS(SELECT 1 FROM fw_versions WHERE subtype_id=@id)
                   OR EXISTS(SELECT 1 FROM param_files WHERE subtype_id=@id)
                   OR EXISTS(SELECT 1 FROM passports WHERE subtype_id=@id)
                   OR EXISTS(SELECT 1 FROM fw_version_reservations WHERE subtype_id=@id)
                """, cmd => cmd.Parameters.AddWithValue("@id", id)) is not null;
            if (referenced)
            {
                // ЭТАЛОННАЯ СИНХРОНИЗАЦИЯ + ЯВНОЕ УДАЛЕНИЕ = УДАЛЯЕМ ВМЕСТЕ С ДАННЫМИ.
                //
                // Жалоба Ильи 21.10.2026: «я удалял 2.0 и потом делал эталонную синхронизацию и всё
                // равно не затиралось у остальных и возвращался 2.0». Так и было: у коллег под
                // «НГР 2.0» лежали старые версии, мягкий предохранитель оставлял подтип вместе с
                // ними, а их конфиг возвращал его обратно.
                //
                // Предохранитель остаётся для ОБЫЧНОГО обмена: снимок рядового коллеги не должен
                // стирать чужие записи. Но у эталонной синхронизации смысл ровно обратный —
                // администратор прямо говорит «вот полное состояние справочника для всех», и подтип
                // он УЖЕ удалил у себя вместе с его версиями (DeleteEquipmentSubtype). Оставлять их
                // у получателей значит оставлять расхождение, ради устранения которого эталон и
                // жмут.
                //
                // ⚠️ Снимаем только по НАДГРОБИЮ (явное удаление оператором), а не по простому
                // отсутствию во входящем снимке: отсутствие бывает и у машины, которая про подтип
                // просто ещё не знает, и тогда эталон сносил бы живые данные ни за что.
                if (authoritative && (data.AuthoritativeWipeData ?? true) && SubtypeDeleted(syncId, null))
                {
                    counts.SubtypesRemovedWithData++;
                    removedSubtypeIds.Add(id);
                    if (apply)
                    {
                        ExecuteNonQuery("DELETE FROM fw_versions WHERE subtype_id=@id", cmd => cmd.Parameters.AddWithValue("@id", id));
                        ExecuteNonQuery("DELETE FROM param_files WHERE subtype_id=@id", cmd => cmd.Parameters.AddWithValue("@id", id));
                        ExecuteNonQuery("DELETE FROM passports WHERE subtype_id=@id", cmd => cmd.Parameters.AddWithValue("@id", id));
                        ExecuteNonQuery("DELETE FROM fw_version_reservations WHERE subtype_id=@id", cmd => cmd.Parameters.AddWithValue("@id", id));
                        ExecuteNonQuery("DELETE FROM equipment_subtypes WHERE id=@id", cmd => cmd.Parameters.AddWithValue("@id", id));
                    }
                    continue;
                }

                counts.SubtypesSkippedDelete++;
                continue;
            }

            counts.SubtypesRemoved++;
            removedSubtypeIds.Add(id);
            if (apply) ExecuteNonQuery("DELETE FROM equipment_subtypes WHERE id=@id", cmd => cmd.Parameters.AddWithValue("@id", id));
        }

        // ── Типы шкафов, удалённые на выгружавшей машине — та же дыра, что была у подтипов и
        //    контроллеров, и последняя из этой серии. Удалённый тип шкафа возвращался с любой машины
        //    (или из лежащего на диске JSON), которая ещё не знала о его удалении — «мусорный тип
        //    шкафа», который удаляешь, а он снова тут. Правила ровно те же: только строки с sync_id
        //    (по чему ещё соотносить со входящим снимком) и только если на тип локально уже ничего
        //    не ссылается. Идёт ПОСЛЕ удаления подтипов: тип, у которого только что удалили
        //    последний подтип, в этом же проходе может уехать целиком.
        var incomingGroupSyncIds = new HashSet<string>(
            data.EquipmentGroups.Where(g => !string.IsNullOrEmpty(g.SyncId) && !GroupDeleted(g.Name)).Select(g => g.SyncId));
        var localGroups = new List<(int Id, string SyncId)>();
        using (var r = ExecuteReader("SELECT id, sync_id FROM equipment_groups WHERE sync_id IS NOT NULL AND sync_id != ''"))
            while (r.Read())
                localGroups.Add((r.GetInt32(0), r.GetString(1)));

        foreach (var (id, syncId) in localGroups)
        {
            if (matchedGroupIds.Contains(id)) continue;
            if (SeedRevived(SeedGroup, "", GroupLabel(id))) continue;
            if (incomingGroupSyncIds.Contains(syncId)) continue;

            var referenced = GetSubtypesForGroup(id).Any(s => !removedSubtypeIds.Contains(s.Id!.Value));
            if (referenced)
            {
                counts.GroupsSkippedDelete++;
                continue;
            }

            counts.GroupsRemoved++;
            if (apply) ExecuteNonQuery("DELETE FROM equipment_groups WHERE id=@id", cmd => cmd.Parameters.AddWithValue("@id", id));
        }

        // ── Controller models (upsert by sync_id, fallback to name) ─────────────
        var controllerSyncToId = new Dictionary<string, int>();
        var matchedControllerIds = new HashSet<int>();
        foreach (var c in data.ControllerModels)
        {
            if (ControllerDeleted(c.Name)) continue;
            var existing = FindBySyncOrName("controller_models", c.SyncId, "name", c.Name);
            if (existing is null)
            {
                counts.ControllersAdded++;
                if (apply)
                {
                    var sync = string.IsNullOrEmpty(c.SyncId) ? Guid.NewGuid().ToString() : c.SyncId;
                    var updatedAt = string.IsNullOrEmpty(c.UpdatedAt) ? syncNow : c.UpdatedAt;
                    ExecuteNonQuery("INSERT INTO controller_models(name,prefix,sort_order,sync_id,updated_at) VALUES(@n,@p,@s,@sy,@u)", cmd =>
                    {
                        cmd.Parameters.AddWithValue("@n", c.Name); cmd.Parameters.AddWithValue("@p", c.Prefix);
                        cmd.Parameters.AddWithValue("@s", c.SortOrder); cmd.Parameters.AddWithValue("@sy", sync);
                        cmd.Parameters.AddWithValue("@u", updatedAt);
                    });
                    if (!string.IsNullOrEmpty(c.SyncId)) controllerSyncToId[c.SyncId] = Convert.ToInt32(ExecuteScalar("SELECT last_insert_rowid()"));
                    SetHierarchyWatermark(sync, syncNow);
                }
                continue;
            }
            var (id, name, prefix, sort, localSyncId, localUpdatedAt) = existing.Value;
            matchedControllerIds.Add(id);
            if (!string.IsNullOrEmpty(c.SyncId)) controllerSyncToId[c.SyncId] = id;
            var adoptSyncId = !string.IsNullOrEmpty(c.SyncId) && c.SyncId != localSyncId;
            var effectiveSyncId = adoptSyncId ? c.SyncId : localSyncId;
            if (name != c.Name || prefix != c.Prefix || sort != c.SortOrder)
            {
                var (conflict, applyIncoming) = ClassifyHierarchyChange(effectiveSyncId, localUpdatedAt, c.UpdatedAt);
                if (conflict)
                {
                    counts.ConflictsFound++;
                    if (apply)
                        RecordPendingConflict("controller", effectiveSyncId, id, $"Контроллер «{name}»",
                            JsonSerializer.Serialize(new ExportedController { SyncId = effectiveSyncId, Name = name, Prefix = prefix, SortOrder = sort, UpdatedAt = localUpdatedAt }),
                            JsonSerializer.Serialize(c));
                }
                else if (applyIncoming)
                {
                    counts.ControllersUpdated++;
                    if (apply)
                    {
                        ExecuteNonQuery("UPDATE controller_models SET name=@n, prefix=@p, sort_order=@s, sync_id=@sy, updated_at=@u WHERE id=@id", cmd =>
                        {
                            cmd.Parameters.AddWithValue("@n", c.Name); cmd.Parameters.AddWithValue("@p", c.Prefix);
                            cmd.Parameters.AddWithValue("@s", c.SortOrder); cmd.Parameters.AddWithValue("@id", id);
                            cmd.Parameters.AddWithValue("@sy", effectiveSyncId);
                            cmd.Parameters.AddWithValue("@u", string.IsNullOrEmpty(c.UpdatedAt) ? syncNow : c.UpdatedAt);
                        });
                        SetHierarchyWatermark(effectiveSyncId, syncNow);
                    }
                }
                else if (apply)
                {
                    if (adoptSyncId)
                        ExecuteNonQuery("UPDATE controller_models SET sync_id=@sy WHERE id=@id", cmd =>
                        { cmd.Parameters.AddWithValue("@sy", c.SyncId); cmd.Parameters.AddWithValue("@id", id); });
                    SetHierarchyWatermark(effectiveSyncId, syncNow);
                }
            }
            else
            {
                if (adoptSyncId && apply)
                    ExecuteNonQuery("UPDATE controller_models SET sync_id=@sy WHERE id=@id", cmd =>
                    { cmd.Parameters.AddWithValue("@sy", c.SyncId); cmd.Parameters.AddWithValue("@id", id); });
                if (apply) SetHierarchyWatermark(effectiveSyncId, syncNow);
            }
        }

        // ── Controller modifications (upsert by sync_id, fallback to (controller,display_name)) ──
        var matchedModificationIds = new HashSet<int>();
        foreach (var m in data.ControllerModifications)
        {
            if (ModificationDeleted(m.ControllerName, m.DisplayName)) continue;
            var ctrlId = ResolveId("controller_models", m.ControllerSyncId, controllerSyncToId, "name", m.ControllerName);
            if (ctrlId is null) continue;

            var existing = FindModification(m.SyncId, ctrlId.Value, m.DisplayName);
            if (existing is null)
            {
                counts.ModificationsAdded++;
                if (apply)
                {
                    var sync = string.IsNullOrEmpty(m.SyncId) ? Guid.NewGuid().ToString() : m.SyncId;
                    var updatedAt = string.IsNullOrEmpty(m.UpdatedAt) ? syncNow : m.UpdatedAt;
                    ExecuteNonQuery(
                        "INSERT INTO controller_modifications(controller_id,display_name,hw_version,sort_order,description,sync_id,updated_at) VALUES(@c,@n,@h,@s,@d,@sy,@u)",
                        cmd =>
                        {
                            cmd.Parameters.AddWithValue("@c", ctrlId.Value); cmd.Parameters.AddWithValue("@n", m.DisplayName);
                            cmd.Parameters.AddWithValue("@h", m.HwVersion); cmd.Parameters.AddWithValue("@s", m.SortOrder);
                            cmd.Parameters.AddWithValue("@d", m.Description); cmd.Parameters.AddWithValue("@sy", sync);
                            cmd.Parameters.AddWithValue("@u", updatedAt);
                        });
                    SetHierarchyWatermark(sync, syncNow);
                }
                continue;
            }
            var (id, name, hw, sort, desc, localSyncId2, localUpdatedAt2) = existing.Value;
            matchedModificationIds.Add(id);
            var adoptSyncId2 = !string.IsNullOrEmpty(m.SyncId) && m.SyncId != localSyncId2;
            var effectiveSyncId2 = adoptSyncId2 ? m.SyncId : localSyncId2;
            if (name != m.DisplayName || hw != m.HwVersion || sort != m.SortOrder || desc != m.Description)
            {
                var (conflict, applyIncoming) = ClassifyHierarchyChange(effectiveSyncId2, localUpdatedAt2, m.UpdatedAt);
                if (conflict)
                {
                    counts.ConflictsFound++;
                    if (apply)
                        RecordPendingConflict("modification", effectiveSyncId2, id, $"Модификация «{name}»",
                            JsonSerializer.Serialize(new ExportedModification
                            {
                                SyncId = effectiveSyncId2, DisplayName = name, HwVersion = hw, SortOrder = sort, Description = desc,
                                UpdatedAt = localUpdatedAt2, ControllerName = m.ControllerName, ControllerSyncId = m.ControllerSyncId,
                            }),
                            JsonSerializer.Serialize(m));
                }
                else if (applyIncoming)
                {
                    counts.ModificationsUpdated++;
                    if (apply)
                    {
                        ExecuteNonQuery("UPDATE controller_modifications SET display_name=@n, hw_version=@h, sort_order=@s, description=@d, sync_id=@sy, updated_at=@u WHERE id=@id", cmd =>
                        {
                            cmd.Parameters.AddWithValue("@n", m.DisplayName); cmd.Parameters.AddWithValue("@h", m.HwVersion);
                            cmd.Parameters.AddWithValue("@s", m.SortOrder); cmd.Parameters.AddWithValue("@d", m.Description);
                            cmd.Parameters.AddWithValue("@id", id);
                            cmd.Parameters.AddWithValue("@sy", effectiveSyncId2);
                            cmd.Parameters.AddWithValue("@u", string.IsNullOrEmpty(m.UpdatedAt) ? syncNow : m.UpdatedAt);
                        });
                        SetHierarchyWatermark(effectiveSyncId2, syncNow);
                    }
                }
                else if (apply)
                {
                    if (adoptSyncId2)
                        ExecuteNonQuery("UPDATE controller_modifications SET sync_id=@sy WHERE id=@id", cmd =>
                        { cmd.Parameters.AddWithValue("@sy", m.SyncId); cmd.Parameters.AddWithValue("@id", id); });
                    SetHierarchyWatermark(effectiveSyncId2, syncNow);
                }
            }
            else
            {
                if (adoptSyncId2 && apply)
                    ExecuteNonQuery("UPDATE controller_modifications SET sync_id=@sy WHERE id=@id", cmd =>
                    { cmd.Parameters.AddWithValue("@sy", m.SyncId); cmd.Parameters.AddWithValue("@id", id); });
                if (apply) SetHierarchyWatermark(effectiveSyncId2, syncNow);
            }
        }

        // ── Модификации контроллеров, удалённые на выгружавшей машине — эталонная синхронизация
        //    (authoritative) ТОЛЬКО. В обычной синхронизации это единственный из справочников выше,
        //    у которого до сих пор нет зеркалирования удаления вообще (см. класс-док
        //    ImportHierarchyData) — не по недосмотру, а потому что ничем локально не ссылается на
        //    модификацию по id: fw_versions/fw_version_reservations хранят hw_version как обычное
        //    число и сверяются с controller_id+hw_version по ЗНАЧЕНИЮ, а не по строке FK на эту
        //    таблицу. Поэтому предохранитель ниже — «мягкий», того же духа, что и у подтипов/
        //    контроллеров: не удаляем модификацию, если под тем же контроллером с тем же hw_version
        //    у получателя ещё жива локальная прошивка/резерв — иначе они молча потеряют своё
        //    единственное текстовое описание/название железа.
        var removedModificationIds = new HashSet<int>();
        if (authoritative || seedState.Values.Any(s => s.IsDeleted))
        {
            var incomingModSyncIds = new HashSet<string>(
                data.ControllerModifications.Where(m => !string.IsNullOrEmpty(m.SyncId) && !ModificationDeleted(m.ControllerName, m.DisplayName)).Select(m => m.SyncId));
            var localMods = GetAllModifications().Where(m => !string.IsNullOrEmpty(m.SyncId));

            foreach (var mod in localMods)
            {
                var (id, syncId, ctrlId, hw) = (mod.Id!.Value, mod.SyncId, mod.ControllerId, mod.HwVersion);
                if (matchedModificationIds.Contains(id)) continue;
                if (SeedRevived(SeedModification, mod.ControllerName, mod.DisplayName)) continue;
                if (!authoritative && !ModificationDeleted(mod.ControllerName, mod.DisplayName)) continue;
                if (incomingModSyncIds.Contains(syncId)) continue;

                var referenced = ExecuteScalar("""
                    SELECT 1 WHERE EXISTS(SELECT 1 FROM fw_versions WHERE controller_id=@c AND hw_version=@h)
                       OR EXISTS(SELECT 1 FROM fw_version_reservations WHERE controller_id=@c AND hw_version=@h)
                    """, cmd => { cmd.Parameters.AddWithValue("@c", ctrlId); cmd.Parameters.AddWithValue("@h", hw); }) is not null;
                if (referenced)
                {
                    counts.ModificationsSkippedDelete++;
                    continue;
                }

                counts.ModificationsRemoved++;
                removedModificationIds.Add(id);
                if (apply) ExecuteNonQuery("DELETE FROM controller_modifications WHERE id=@id", cmd => cmd.Parameters.AddWithValue("@id", id));
            }
        }

        // ── Controllers removed on the exporting machine — same "resurrected row" gap that
        //    subtypes had (see the block above), just never closed for controller_models. This is
        //    the actual root cause behind the FORTUS controller repeatedly reappearing: the class
        //    doc above ("Catalog tables ... updated IN PLACE — never deleted") was accurate for
        //    controllers/modifications even after subtypes got deletion propagation, so a controller
        //    deleted locally would silently come back the moment ANY sync partner (or a stale JSON
        //    on the network drive) still listed it — nothing above this point ever removed it again.
        //    Same safety rule as subtypes: only delete a controller nothing local still references
        //    (modifications/fw_versions/reservations), and only for rows that have a sync_id to
        //    correlate against the incoming snapshot.
        // После удаления модификаций: надгробие контроллера должно убирать и освободившегося
        // родителя за один приём; removedModificationIds даёт тот же результат в предпросмотре.
        var incomingControllerSyncIds = new HashSet<string>(
            data.ControllerModels.Where(c => !string.IsNullOrEmpty(c.SyncId) && !ControllerDeleted(c.Name)).Select(c => c.SyncId));
        var localControllers = new List<(int Id, string SyncId)>();
        using (var r = ExecuteReader("SELECT id, sync_id FROM controller_models WHERE sync_id IS NOT NULL AND sync_id != ''"))
            while (r.Read())
                localControllers.Add((r.GetInt32(0), r.GetString(1)));

        foreach (var (id, syncId) in localControllers)
        {
            if (matchedControllerIds.Contains(id)) continue;
            if (SeedRevived(SeedController, "", ControllerName(id))) continue;
            if (incomingControllerSyncIds.Contains(syncId)) continue;

            var referenced = GetModificationsForController(id).Any(m => !removedModificationIds.Contains(m.Id!.Value)) || ExecuteScalar("""
                SELECT 1 WHERE EXISTS(SELECT 1 FROM fw_versions WHERE controller_id=@id)
                   OR EXISTS(SELECT 1 FROM fw_version_reservations WHERE controller_id=@id)
                """, cmd => cmd.Parameters.AddWithValue("@id", id)) is not null;
            if (referenced)
            {
                counts.ControllersSkippedDelete++;
                continue;
            }

            counts.ControllersRemoved++;
            if (apply) ExecuteNonQuery("DELETE FROM controller_models WHERE id=@id", cmd => cmd.Parameters.AddWithValue("@id", id));
        }

        // ── Плоские списки-справочники: производители ПЧ/УПП, теги, разрешённые расширения ────
        //    Раньше каждый из трёх синхронизировался «зеркалом»: чего нет во входящем наборе — то
        //    удаляется локально. Без отметок времени это «выигрывает тот, кто последним нажал
        //    импорт», и оно съедало только что добавленные записи, стоило любой машине выгрузить
        //    свой конфиг, не забрав перед этим чужой (подробный разбор — Database.FlatLists.cs).
        //    Теперь удаление и возврат — события с отметкой времени, побеждает более позднее.
        ImportFlatList(Database.FlatKindManufacturer,
            (data.ParamManufacturers ?? new()).Select(m => m.Name),
            data.FlatListState, apply, GetParamManufacturers,
            name => ExecuteNonQuery("INSERT OR IGNORE INTO param_manufacturers(name) VALUES(@n)", cmd => cmd.Parameters.AddWithValue("@n", name)),
            DeleteParamManufacturer,
            () => counts.ManufacturersAdded++, () => counts.ManufacturersRemoved++);

        ImportFlatList(Database.FlatKindTag,
            data.Tags ?? new(),
            data.FlatListState, apply, GetAllTags, AddTag, DeleteTag,
            () => counts.TagsAdded++, () => counts.TagsRemoved++);

        // Виды доп. материалов — четвёртый справочник того же устройства. Заводится администратором
        // («Прочее» на всё не хватает), поэтому и удаление/возврат вида обязаны разъезжаться так же,
        // как у тегов, а не «выигрывает тот, кто последним нажал импорт».
        ImportFlatList(Database.FlatKindAttachmentKind,
            data.FwAttachmentKinds ?? new(),
            data.FlatListState, apply, GetFwAttachmentKinds, AddFwAttachmentKind, DeleteFwAttachmentKind,
            () => counts.AttachmentKindsAdded++, () => counts.AttachmentKindsRemoved++);

        // Слова-исключения поиска — шестой справочник того же устройства. Правило «не показывать,
        // пока не спросили» обязано быть одинаковым у всех: иначе один по запросу находит, а другой
        // по тому же запросу нет, и разобраться, у кого правильно, нельзя.
        ImportFlatList(Database.FlatKindOnDemandWord,
            data.SearchOnDemandWords ?? new(),
            data.FlatListState, apply, GetOnDemandWords, AddOnDemandWord, DeleteOnDemandWord,
            () => counts.OnDemandWordsAdded++, () => counts.OnDemandWordsRemoved++);

        // Правила почты — восьмой справочник того же устройства, и надгробия здесь важнее, чем где бы
        // то ни было ещё: правило, удалённое здесь и ожившее с чужой машины, — это письма человеку, который
        // от них уже отказался, а жаловаться он пойдёт не в программу.
        ImportFlatList(Database.FlatKindEmailRule,
            data.EmailRules ?? new(),
            data.FlatListState, apply, GetEmailRulesRaw, AddEmailRuleRaw, DeleteEmailRule,
            () => counts.EmailRulesAdded++, () => counts.EmailRulesRemoved++);

        // Справочник исполнений — седьмой того же устройства. Общий по той же причине, по которой
        // исполнения сравниваются точно: заведённое на одной машине обязано предлагаться на всех,
        // иначе вторая наберёт его руками в другом написании и заведёт третью линейку.
        ImportFlatList(Database.FlatKindExecution,
            data.FwExecutions ?? new(),
            // Синхронизируется ВЕСЬ справочник, включая выключенные: «выключено» — это состояние
            // линейки на конкретной машине, а не признак «такого исполнения не существует».
            // Отдать коллеге только активные значило бы, что его машина заведёт выключенное заново
            // как новое — и линейка раздвоится по написанию.
            data.FlatListState, apply, () => GetExecutionCatalog(), AddExecutionToCatalog, DeleteExecutionFromCatalog,
            () => counts.ExecutionsAdded++, () => counts.ExecutionsRemoved++);

        // Исполнения ШКАФОВ (новая модель — исполнение это папка внутри версии, см.
        // Database.SubtypeExecutions.cs). Тот же механизм, но строка — составной ключ
        // «группа/подтип|исполнение»: без имени шкафа исполнение не адресуется, а id подтипа на
        // каждой машине свой. Исполнение шкафа, которого у получателя нет, пропускается молча
        // (AddSubtypeExecutionByKey) — завести его было бы хуже: оно появилось бы в выборе там, где
        // шкафа не существует.
        ImportFlatList(Database.FlatKindSubtypeExecution,
            data.FwSubtypeExecutions ?? new(),
            data.FlatListState, apply, GetSubtypeExecutionKeys, AddSubtypeExecutionByKey, DeleteSubtypeExecutionByKey,
            () => counts.SubtypeExecutionsAdded++, () => counts.SubtypeExecutionsRemoved++);

        // Группы параметров ПЧ/УПП — пятый справочник того же устройства. С одной особенностью:
        // главное его содержимое не имена, а ПОРЯДОК («сперва основные значения, сброс до заводских
        // в конце», см. ParamGroupCatalog), поэтому у новой группы место берётся из снимка, а не
        // «в конец списка» (см. ParamGroupOrderFrom ниже).
        var incomingGroupOrder = ParamGroupOrderFrom(data.ParamGroups);
        ImportFlatList(Database.FlatKindParamGroup,
            (data.ParamGroups ?? new()).Select(g => g.Name),
            data.FlatListState, apply, GetParamGroups,
            name => AddParamGroup(name, incomingGroupOrder.TryGetValue(name, out var order) ? order : null),
            DeleteParamGroup,
            () => counts.ParamGroupsAdded++, () => counts.ParamGroupsRemoved++);

        ImportFlatList(Database.FlatKindExtension,
            data.AllowedExtensions ?? new(),
            data.FlatListState, apply, GetAllowedExtensions, AddAllowedExtension, RemoveAllowedExtension,
            () => counts.ExtensionsAdded++, () => counts.ExtensionsRemoved++);

        ImportFlatList(Database.FlatKindExtensionHmi,
            data.AllowedExtensionsHmi ?? new(),
            data.FlatListState, apply, GetAllowedExtensionsHmi, AddAllowedExtensionHmi, RemoveAllowedExtensionHmi,
            () => counts.ExtensionsHmiAdded++, () => counts.ExtensionsHmiRemoved++);

        ImportFlatList(Database.FlatKindExtensionSchematic,
            data.AllowedExtensionsSchematic ?? new(),
            data.FlatListState, apply, GetAllowedExtensionsSchematic, AddAllowedExtensionSchematic, RemoveAllowedExtensionSchematic,
            () => counts.ExtensionsSchematicAdded++, () => counts.ExtensionsSchematicRemoved++);

        // ── Эталонная синхронизация (authoritative) ТОЛЬКО — второй, дополнительный проход поверх
        //    четырёх ImportFlatList выше. Тот уже применил всё, что входящая сторона знает как
        //    добавленное/удалённое (по отметке времени) — но сознательно НЕ трогает имя, у которого
        //    нет отметки вовсе ни на одной стороне: «отсутствие имени у собеседника означает лишь то,
        //    что он о нём не знает, а не то, что его удалили» (см. док самого ImportFlatList). Для
        //    эталонного снимка это неверно по определению: администратор прислал ПОЛНЫЙ список,
        //    отсутствие в нём означает «не должно существовать больше нигде» — тот самый пробел из
        //    задачи («мусорная запись завелась на чужой машине, эталонная её никогда не видела,
        //    поэтому надгробия для неё нет и быть не может»). isUsedLocally — «мягкий» предохранитель
        //    того же духа, что у модификаций выше: тег/производитель — не физический FK, а текст в
        //    fw_versions.tags/param_files.manufacturer/tags, поэтому проверяем текстовое совпадение,
        //    а не EXISTS по внешнему ключу. allowed_extensions/allowed_extensions_hmi ни на что не
        //    ссылаются (это просто список допустимых расширений при загрузке, не привязанный к уже
        //    загруженным файлам) — для них предохранитель не нужен.
        if (authoritative)
        {
            // Имена с состоянием (живым ИЛИ удалённым) по каждому виду — уже полностью разобраны
            // ImportFlatList выше по LWW-таймстемпам; MirrorFlatListDeletions ниже не должен трогать
            // их повторно (см. её доку про баг-фикс двойного счёта/потери более свежей локальной
            // отметки).
            var flatState = data.FlatListState ?? new();

            var usedTags = CollectUsedTagWords();
            MirrorFlatListDeletions(GetAllTags, DeleteTag, data.Tags ?? new(),
                flatState.Where(s => s.Kind == FlatKindTag).Select(s => s.Name), usedTags.Contains,
                apply, () => counts.TagsRemoved++, () => counts.TagsSkippedDelete++);

            var usedManufacturers = CollectUsedManufacturers();
            MirrorFlatListDeletions(GetParamManufacturers, DeleteParamManufacturer,
                (data.ParamManufacturers ?? new()).Select(m => m.Name),
                flatState.Where(s => s.Kind == FlatKindManufacturer).Select(s => s.Name), usedManufacturers.Contains,
                apply, () => counts.ManufacturersRemoved++, () => counts.ManufacturersSkippedDelete++);

            // Вид доп. материала — не FK, а текст в fw_attachments.kind (как тег в fw_versions.tags),
            // поэтому предохранитель тоже текстовый: вид, которым помечено живое вложение, эталонный
            // снимок не убирает — иначе у файла пропала бы единственная подпись, что это вообще такое.
            var usedKinds = CollectUsedAttachmentKinds();
            MirrorFlatListDeletions(GetFwAttachmentKinds, DeleteFwAttachmentKind, data.FwAttachmentKinds ?? new(),
                flatState.Where(s => s.Kind == FlatKindAttachmentKind).Select(s => s.Name), usedKinds.Contains,
                apply, () => counts.AttachmentKindsRemoved++, () => counts.AttachmentKindsSkippedDelete++);

            // Группа параметров — тоже не FK, а текст в param_table_rows.group_name, и
            // предохранитель тот же текстовый: группу, которой помечена живая строка таблицы,
            // эталонный снимок не убирает — иначе у полусотни строк пропала бы подпись, к чему они
            // относятся.
            var usedParamGroups = CollectUsedParamGroups();
            MirrorFlatListDeletions(GetParamGroups, DeleteParamGroup,
                (data.ParamGroups ?? new()).Select(g => g.Name),
                flatState.Where(s => s.Kind == FlatKindParamGroup).Select(s => s.Name), usedParamGroups.Contains,
                apply, () => counts.ParamGroupsRemoved++, () => counts.ParamGroupsSkippedDelete++);

            // ⚠️ Порядок групп у УЖЕ ИЗВЕСТНЫХ имён переписывается только эталонным снимком. В
            // обычном обмене между машинами он не трогается намеренно: отметок времени у порядка
            // нет, и «побеждает тот, кто последним нажал импорт» вернуло бы ровно ту болезнь, ради
            // которой у плоских списков и заведены отметки удаления/возврата.
            if (apply) ApplyParamGroupOrder(data.ParamGroups);

            MirrorFlatListDeletions(GetAllowedExtensions, RemoveAllowedExtension, data.AllowedExtensions ?? new(),
                flatState.Where(s => s.Kind == FlatKindExtension).Select(s => s.Name), null,
                apply, () => counts.ExtensionsRemoved++, () => counts.ExtensionsSkippedDelete++);

            MirrorFlatListDeletions(GetAllowedExtensionsHmi, RemoveAllowedExtensionHmi, data.AllowedExtensionsHmi ?? new(),
                flatState.Where(s => s.Kind == FlatKindExtensionHmi).Select(s => s.Name), null,
                apply, () => counts.ExtensionsHmiRemoved++, () => counts.ExtensionsHmiSkippedDelete++);

            MirrorFlatListDeletions(GetAllowedExtensionsSchematic, RemoveAllowedExtensionSchematic, data.AllowedExtensionsSchematic ?? new(),
                flatState.Where(s => s.Kind == FlatKindExtensionSchematic).Select(s => s.Name), null,
                apply, () => counts.ExtensionsSchematicRemoved++, () => counts.ExtensionsSchematicSkippedDelete++);
        }

        // Отказы нужны до резервов: они разрешают новый цикл выдачи прежнего номера.
        ImportReleaseRejections(data.FwVersions, counts, apply, subtypeSyncToId, controllerSyncToId);

        // ── Reservations (natural key = subtype+controller+hw_version+version_raw; status only
        //    ever advances reserved → fulfilled/cancelled, never the other way, so a local reservation
        //    that's already closed out is left alone even if the incoming copy still says "reserved").
        //    Исключение — новый резерв того же SW ПОСЛЕ явного отказа: это новый цикл выдачи. ─
        foreach (var res in data.Reservations)
        {
            var subId = ResolveId("equipment_subtypes", res.SubtypeSyncId, subtypeSyncToId, "name", res.SubtypeName);
            var ctrlId = ResolveId("controller_models", res.ControllerSyncId, controllerSyncToId, "name", res.ControllerName);
            if (subId is null || ctrlId is null)
            {
                // Это цикл РЕЗЕРВОВ номеров, не самих прошивок: не нашлось подтипа/контроллера —
                // резерв применить не к чему. Считаем отдельно от прошивок, иначе сводка врёт.
                counts.ReservationsSkippedNoParent++;
                continue;
            }

            var localStatus = ExecuteScalar(
                "SELECT status FROM fw_version_reservations WHERE subtype_id=@s AND controller_id=@c AND hw_version=@h AND version_raw=@v ORDER BY reserved_at DESC, id DESC LIMIT 1",
                cmd =>
                {
                    cmd.Parameters.AddWithValue("@s", subId.Value); cmd.Parameters.AddWithValue("@c", ctrlId.Value);
                    cmd.Parameters.AddWithValue("@h", res.HwVersion); cmd.Parameters.AddWithValue("@v", res.VersionRaw);
                }) as string;

            var reissued = res.Status == "reserved" && CanImportReissuedReservation(subId.Value, ctrlId.Value, res);
            if (localStatus is null || reissued)
            {
                counts.ReservationsAdded++;
                if (apply)
                    ExecuteNonQuery("""
                        INSERT INTO fw_version_reservations(subtype_id,controller_id,hw_version,version_raw,status,reserved_by,reserved_at)
                        VALUES(@s,@c,@h,@v,@st,@by,@at)
                        """, cmd =>
                    {
                        cmd.Parameters.AddWithValue("@s", subId.Value); cmd.Parameters.AddWithValue("@c", ctrlId.Value);
                        cmd.Parameters.AddWithValue("@h", res.HwVersion); cmd.Parameters.AddWithValue("@v", res.VersionRaw);
                        cmd.Parameters.AddWithValue("@st", res.Status); cmd.Parameters.AddWithValue("@by", res.ReservedBy);
                        cmd.Parameters.AddWithValue("@at", res.ReservedAt);
                    });
            }
            else if (localStatus == "reserved" && res.Status != "reserved"
                && !ReservationNumberWasFreed(new Domain.FwVersionReservation
                {
                    SubtypeId = subId.Value, ControllerId = ctrlId.Value, HwVersion = res.HwVersion,
                    VersionRaw = res.VersionRaw, ReservedAt = res.ReservedAt,
                }))
            {
                counts.ReservationsUpdated++;
                if (apply)
                    ExecuteNonQuery("""
                        UPDATE fw_version_reservations SET status=@st
                        WHERE subtype_id=@s AND controller_id=@c AND hw_version=@h AND version_raw=@v
                        """, cmd =>
                    {
                        cmd.Parameters.AddWithValue("@st", res.Status);
                        cmd.Parameters.AddWithValue("@s", subId.Value); cmd.Parameters.AddWithValue("@c", ctrlId.Value);
                        cmd.Parameters.AddWithValue("@h", res.HwVersion); cmd.Parameters.AddWithValue("@v", res.VersionRaw);
                    });
            }
        }

        // ── App users roster — see MergeAppUsersInto (Database.AppUsers.cs) for the merge rule.
        MergeAppUsersInto(data.AppUsers, counts, apply);

        // ── Статистика выборов прошивки (Database.FwUsage.cs). Намеренно НЕ учитывается в counts:
        //    она меняется от каждого поиска коллеги, и попади она в TotalChanges — плашка «Поступили
        //    изменения» дёргала бы оператора целыми днями по поводу, который его не касается.
        if (apply && data.Participants is not null)
            MergeParticipants(data.Participants.Select(p => new SyncParticipant
            {
                OriginId = p.OriginId, MachineName = p.MachineName, UserName = p.UserName,
                AppVersion = p.AppVersion, Channel = p.Channel, LastSeenAt = p.LastSeenAt,
            }));

        // ── Сеансы (Database.AppSessions.cs). В counts НЕ учитываются осознанно, по той же причине,
        //    что статистика и подписи машин: отметка живого сеанса обновляется у каждого коллеги раз
        //    в несколько минут, и попади она в TotalChanges — плашка «Поступили изменения» горела бы
        //    не переставая. Слияние построчное и по полям, см. AppSessions.Merge.
        if (apply && data.Sessions is not null)
            MergeSessions(data.Sessions.Select(s => new Domain.AppSession
            {
                SessionId = s.SessionId, OriginId = s.OriginId, MachineName = s.MachineName,
                UserLogin = s.UserLogin, AppVersion = s.AppVersion, Channel = s.Channel,
                StartedAt = s.StartedAt, HeartbeatAt = s.HeartbeatAt,
                EndedAt = s.EndedAt, EndedBy = s.EndedBy, ClosedAt = s.ClosedAt,
                EndImmediately = s.EndImmediately,
            }));

        if (apply && data.FwUsage is not null)
            ImportFwUsage(data.FwUsage.Select(u => new SharedFwUsageRow(u.Origin, u.QueryKey, u.SubtypeSyncId,
                u.ControllerSyncId, u.VersionRaw, u.Uses, u.LastUsedAt, u.Weight)), UsageOriginId());

        // ── fw_versions / param_files: additive-only, as before — each machine may have uploads
        //    the exporting one never saw, so absence locally never means "delete it". The one
        //    exception is МОДЕРАЦИЯ on an ALREADY-matched row — status, released и archived: она
        //    только продвигается вперёд (active→rolled_back, unreleased→released, 0→archived — см.
        //    тот же довод в блоке резервов выше), поэтому копию, ушедшую дальше нашей, принимаем, а
        //    назад локальную строку не тянем никогда. Без этого версия, отмодерированная на одной
        //    машине, оставалась бы в очереди модерации у всех остальных навсегда: совпадение по ключу
        //    просто пропускало бы её как «уже есть», ничего не обновляя.
        //
        //    Опознаётся строка по sync_id (см. FindFwVersionRow) с откатом на прежний натуральный ключ
        //    подтип+контроллер+version_raw. Одного натурального ключа не хватало: он ломается от
        //    правок, которые сама же программа и разрешает (переназначение контроллера, переписывание
        //    hw меняет version_raw) — после них состояние модерации и надгробие не находили, к какой
        //    строке примениться, и запись коллеги оставалась висеть в модерации, а рядом заводился
        //    дубликат.
        //
        //    Deletion (Задача 3) is the one thing that ISN'T additive-only: TombstoneFwVersion marks
        //    a row with deleted_at instead of removing it, specifically so it keeps flowing through
        //    here as a positive "this was deleted" signal (the additive/absence-based reasoning above
        //    can't express deletion — a row missing from an incoming snapshot might just be an upload
        //    that machine hasn't made yet). Two rules, both below: (1) a LOCAL tombstone always wins
        //    and is permanent — an incoming row for the same natural key that's still "active" (from a
        //    machine that hasn't caught up on the deletion yet) must never resurrect it; (2) an
        //    INCOMING tombstone not yet applied locally gets mirrored — including a best-effort
        //    on-disk cleanup, the same as SettingsView.DeleteFirmware_Click does for a direct local
        //    delete — so the deletion actually reaches every other machine, not just the one it
        //    started on.
        // Отметки «этот тег с этой записи сняли/навесили» — оба набора читаются ОДИН раз на весь
        // импорт: перебираются тысячи строк, и ходить за состоянием в таблицу на каждую было бы
        // квадратично (см. Database.FlatLists.RecordRowTagChange о том, зачем эти отметки вообще).
        var rowTags = new RowTagMerger(this, data.FlatListState);

        foreach (var fv in data.FwVersions)
        {
            var subId = ResolveId("equipment_subtypes", fv.SubtypeSyncId, subtypeSyncToId, "name", fv.SubtypeName, fv.GroupName);
            var ctrlId = ResolveId("controller_models", fv.ControllerSyncId, controllerSyncToId, "name", fv.CtrlName);
            if (subId is null || ctrlId is null)
            {
                // ⚠️ ВОТ ЗДЕСЬ прошивка и пропадала бесследно: подтип или контроллер, к которым она
                // привязана, на этой машине не нашлись — и запись молча отбрасывалась. Со стороны это
                // выглядело как «у меня прошивка есть, на диске есть, а у остальных её нет».
                // Счётчик показывается в итоге синхронизации, чтобы причина была названа, а не
                // выяснялась перебором.
                counts.FwVersionsSkippedNoParent++;
                continue;
            }

            var existingRow = FindFwVersionRow(fv.SyncId, subId.Value, ctrlId.Value, fv.VersionRaw, fv.ConfigName);

            // ⚠️ Надгробие обязано блокировать ТОЛЬКО ту же самую строку. Натуральный ключ
            // (подтип+контроллер+номер+имя конфигурации) у новой прошивки вполне может совпасть с
            // удалённой когда-то раньше — и тогда свежая, только что отмодерированная версия не
            // приезжала к коллеге НИКОГДА и молча: у него лежит надгробие, значит «удалённое не
            // воскрешаем». Так и было: прошивки не появлялись ни в списке, ни в поиске, файлы при
            // этом лежали на диске, а ревизия сходилась — потому что снимок приходил исправно, его
            // просто отбрасывали на приёме.
            //
            // Отличаем по sync_id: он свой у каждой строки и переживает правки контроллера и номера.
            // Разные sync_id — это РАЗНЫЕ прошивки, и новую надо завести отдельной строкой, а не
            // считать воскрешением старой. Пустой входящий sync_id — снимок со старой версии
            // программы, различить нечем, поведение оставляем прежним.
            if (existingRow is not null
                && !string.IsNullOrEmpty(existingRow.DeletedAt)
                && !string.IsNullOrEmpty(fv.SyncId)
                && !string.IsNullOrEmpty(existingRow.SyncId)
                && fv.SyncId != existingRow.SyncId)
            {
                counts.FwVersionsSkippedTombstone++;
                existingRow = null;
            }

            if (existingRow is not null)
            {
                var id = existingRow.Id;
                var (localStatus, localReleased, localArchived) = (existingRow.Status, existingRow.Released, existingRow.Archived);
                var (localIoMap, localInstr, localHmi) = (existingRow.IoMapPath, existingRow.InstructionsPath, existingRow.HmiPath);
                var (localExecHint, localHmiExecHint, localModbus) = (existingRow.ExecutableHint, existingRow.HmiExecutableHint, existingRow.ModbusMapPath);
                var (localDeletedAt, localDiskPath) = (existingRow.DeletedAt, existingRow.DiskPath);
                var (localDesc, localLaunchTypes, localTags) = (existingRow.Description, existingRow.LaunchTypes, existingRow.Tags);

                // Первый контакт двух независимо заведённых баз: строка нашлась по натуральному ключу,
                // а sync_id у сторон разные (каждая сгенерировала свой при миграции). Перенимаем чужой
                // прямо сейчас — ровно как это делают справочники выше (adoptSyncId), чтобы дальше обе
                // машины связывала уже отметка, переживающая правку контроллера/номера версии.
                if (apply && !string.IsNullOrEmpty(fv.SyncId) && fv.SyncId != existingRow.SyncId)
                    ExecuteNonQuery("UPDATE fw_versions SET sync_id=@sy WHERE id=@id", cmd =>
                    {
                        cmd.Parameters.AddWithValue("@sy", fv.SyncId);
                        cmd.Parameters.AddWithValue("@id", id);
                    });

                // Rule 1 — already deleted here: permanent, never revived by an incoming row that
                // just hasn't caught up yet (see class doc above).
                //
                // ⚠️ Но блокировать надгробие обязано ТОЛЬКО ту же самую строку. Натуральный ключ
                // (подтип+контроллер+номер) у новой прошивки может совпасть с удалённой когда-то
                // раньше — и тогда свежая, только что отмодерированная версия не приезжала к коллеге
                // НИКОГДА и молча: у него надгробие, значит «удалённое не воскрешаем». Отличаем по
                // sync_id: он у каждой строки свой и переживает правки. Разные sync_id — это разные
                // прошивки, и новую надо принять как новую, а не считать воскрешением старой.
                // Пустой входящий sync_id — снимок со старой версии программы, там различить нечем,
                // поведение оставляем прежним.
                //
                // Корзина (docs/firmware-trash.md) сняла с этого правила слово «безусловно», но не
                // отменила его. Надгробие остаётся вечным в двух случаях из трёх: у строк, удалённых
                // ДО корзины (purge_after пуст — возвращать их некуда, файлов давно нет) и у строк,
                // уже стёртых окончательно (purged_at непуст — иначе машина, молчавшая дольше срока
                // хранения, воскресила бы стёртое своим устаревшим снимком). Отменяет удаление
                // только одно: приехавшее восстановление, которое СВЕЖЕЕ нашего удаления.
                if (!string.IsNullOrEmpty(localDeletedAt))
                {
                    var reversible = !string.IsNullOrEmpty(existingRow.PurgeAfter)
                                     && string.IsNullOrEmpty(existingRow.PurgedAt);
                    var revives = reversible
                                  && string.IsNullOrEmpty(fv.PurgedAt)
                                  && !string.IsNullOrEmpty(fv.RestoredAt)
                                  && string.CompareOrdinal(fv.RestoredAt,
                                         Later(localDeletedAt, existingRow.RestoredAt)) > 0;
                    if (!revives) continue;

                    counts.FwVersionsRestored++;
                    if (!apply) continue;
                    ReviveFwVersionFromTrash(id, existingRow, fv.RestoredAt);
                    // Дальше строка обрабатывается как живая: тот же снимок донесёт до неё всё
                    // остальное, что изменилось за время в корзине.
                    localDeletedAt = "";
                }

                // Строка опознана по sync_id, но её натуральный ключ разошёлся — значит на машине-
                // источнике версию ПЕРЕИМЕНОВАЛИ (переписали hw: version_raw и имя папки на диске) или
                // ПЕРЕНАЗНАЧИЛИ другому контроллеру. Это ровно тот же случай «строку правили, а не
                // завели заново», ради которого sync_id и появился у справочников: применяем правку НА
                // МЕСТЕ. Раньше (без sync_id) такой снимок вставлял рядом вторую строку, а исходная
                // оставалась фантомом — с несуществующей папкой и навсегда в очереди модерации.
                //
                // Предохранитель: если целевой натуральный ключ у нас уже занят другой строкой (дубль
                // от старой версии приложения, гонка с проигрыванием hw-переписывания), переименование
                // пропускаем — два ряда с одним ключом хуже, чем один устаревший.
                // config_name здесь наравне с остальными полями тождества: переименование КОНФИГУРАЦИИ
                // («2 насоса» → «2 насоса + жокей») — такая же правка строки на месте, а не новая запись.
                var renamed = existingRow.VersionRaw != fv.VersionRaw ||
                              existingRow.SubtypeId != subId.Value || existingRow.ControllerId != ctrlId.Value ||
                              existingRow.ConfigName != (fv.ConfigName ?? "");
                if (renamed && FindFwVersionIdByNaturalKey(subId.Value, ctrlId.Value, fv.VersionRaw, id, fv.ConfigName ?? "") is not null)
                    renamed = false;
                if (renamed)
                {
                    counts.FwVersionsRenamed++;
                    if (apply)
                        ExecuteNonQuery("""
                            UPDATE fw_versions SET subtype_id=@s, controller_id=@c, version_raw=@v,
                                hw_version=@hw, sw_version=@sw, dt_str=@dt, eq_prefix=@eq, sub_prefix=@sub,
                                disk_path=@disk, config_name=@cfg
                            WHERE id=@id
                            """, cmd =>
                        {
                            cmd.Parameters.AddWithValue("@cfg", fv.ConfigName ?? "");
                            cmd.Parameters.AddWithValue("@s", subId.Value);
                            cmd.Parameters.AddWithValue("@c", ctrlId.Value);
                            cmd.Parameters.AddWithValue("@v", fv.VersionRaw);
                            cmd.Parameters.AddWithValue("@hw", fv.HwVersion);
                            cmd.Parameters.AddWithValue("@sw", fv.SwVersion);
                            cmd.Parameters.AddWithValue("@dt", fv.DtStr);
                            cmd.Parameters.AddWithValue("@eq", fv.EqPrefix);
                            cmd.Parameters.AddWithValue("@sub", fv.SubPrefix);
                            // Имя папки версии на диске = version_raw, поэтому вместе с номером
                            // переезжает и путь. Он абсолютный и записан в нотации отправителя —
                            // приводит его к нашему корню RemapFwPaths сразу после импорта (см.
                            // ConfigSyncService.ApplyToDatabase), тем же проходом, что и для строк,
                            // приехавших сюда впервые.
                            cmd.Parameters.AddWithValue("@disk", fv.DiskPath);
                            cmd.Parameters.AddWithValue("@id", id);
                        });
                    if (apply) localDiskPath = fv.DiskPath;
                }

                // Rule 2 — incoming tombstone not yet applied locally: mirror it.
                //
                // С корзиной у этого правила появилось своё «но»: удаление могло быть уже отменено
                // ЗДЕСЬ, и тогда приехавшее надгробие — устаревшая новость с машины, которая про
                // возврат ещё не знает. Сравниваем последние события обеих сторон, побеждает более
                // позднее — тот же приём, которым давно живут плоские списки (ImportFlatList).
                if (!string.IsNullOrEmpty(fv.DeletedAt))
                {
                    if (string.CompareOrdinal(Later(localDeletedAt, existingRow.RestoredAt), fv.DeletedAt) > 0)
                        continue;

                    counts.FwVersionsRemoved++;
                    if (!apply) continue;
                    // Удаление с отсрочкой зеркалим в СВОЮ корзину, а не сносом файлов: пока срок не
                    // вышел, возврат ещё возможен, и выносить файлы насовсем на каждой машине по
                    // очереди значило бы отменять отсрочку явочным порядком. Окончательное стирание
                    // (purged_at) и старое надгробие без отсрочки зеркалятся по-прежнему.
                    if (!string.IsNullOrEmpty(fv.PurgeAfter) && string.IsNullOrEmpty(fv.PurgedAt))
                        MirrorFwTrash(id, localDiskPath, localHmi, fv);
                    else
                        MirrorFwTombstone(id, localDiskPath, localHmi, fv.VersionRaw);
                    continue;
                }

                var incomingStatus = string.IsNullOrEmpty(fv.Status) ? "active" : fv.Status;

                // A version can be uploaded on one machine, exported/synced BEFORE its HMI project
                // (or Карта ВВ/Инструкция/Карта modbus) is attached, and only get those attachments
                // afterwards on the originating machine — without this, every OTHER machine's copy
                // of that row stays permanently blank on these fields (see root-cause note above:
                // this exact gap made a colleague's "HMI-проект" button show up while it silently
                // never appeared for machines that only ever received the row via config sync).
                // Never overwrites a locally-filled value — only fills in what's still empty here.
                string Backfill(string local, string incoming) => string.IsNullOrEmpty(local) ? incoming : local;
                var newIoMap = Backfill(localIoMap, fv.IoMapPath);
                var newInstr = Backfill(localInstr, fv.InstructionsPath);
                var newHmi = Backfill(localHmi, fv.HmiPath);
                // Подсказки «какой файл открывать» — НЕ Backfill, в отличие от путей выше. Решает отметка
                // времени правки (hints_changed_at): чьё значение свежее, то и стоит.
                //
                // Путь к документу у каждого свой — там «заполняем только пустое» верно. А здесь значение
                // ОДНО на всех: это имя файла внутри папки версии, одинаковой у всех машин, и правят его
                // именно затем, чтобы починить всем. С Backfill исправление не доходило до того, у кого в поле
                // уже лежало неверное значение, подобранное автоопределением, — жалоба «у меня работает, а у
                // коллег DPJ теряется». У KINCO это и вылезает: в папке несколько .dpj.
                //
                // Пустое входящее не стирает ничего никогда: машина, где подсказку ещё не трогали,
                // не должна сносить чужую починку своим молчанием.
                var incomingHintsStamp = fv.HintsChangedAt ?? "";
                var localHintsStamp = existingRow.HintsChangedAt ?? "";
                var incomingHintsWin = string.CompareOrdinal(incomingHintsStamp, localHintsStamp) > 0;
                string PickHint(string local, string incoming) =>
                    string.IsNullOrEmpty(incoming) ? local
                    : incomingHintsWin || string.IsNullOrEmpty(local) ? incoming
                    : local;
                var newExecHint = PickHint(localExecHint, fv.ExecutableHint);
                var newHmiExecHint = PickHint(localHmiExecHint, fv.HmiExecutableHint);
                var newHintsStamp = incomingHintsWin && incomingHintsStamp.Length > 0
                    ? incomingHintsStamp : localHintsStamp;
                var newModbus = Backfill(localModbus, fv.ModbusMapPath);
                // ИСПОЛНЕНИЕ — тот же Backfill: признак появился позже самих прошивок, и разносит
                // накопленное по линейкам человек руками на ОДНОЙ машине. Без пересылки эта работа
                // осталась бы местной, а у коллег обе прошивки продолжали бы считаться одной линейкой.
                // Правило «только заполняем пустое» здесь важнее обычного: перетирать чужой разбор
                // своим устаревшим снимком нельзя, а снять пометку можно там же, где её ставили.
                var newExecution = Backfill(existingRow.Execution, FwExecution.Normalize(fv.Execution));

                // Описание/типы пуска — тот же Backfill, но «пустым» здесь считается ещё и заглушка
                // ChangelogFile.DiskSyncPlaceholder. Строку могло создать сканирование диска
                // (HierarchyService.SyncFwFromDisk), которое видит только папки и о настоящем
                // описании не знает; без этого исключения заглушка выигрывала у входящего настоящего
                // описания навсегда — жалоба «прошивки с другого компа приходят с описанием
                // "синхронизировано с диска" вместо моего». В обратную сторону не работает: входящую
                // заглушку локальным описанием не перетираем (Backfill сам её отбросит как «incoming
                // пустой»), и уже заполненное вручную описание тоже неприкосновенно.
                bool IsBlankDesc(string s) => string.IsNullOrWhiteSpace(s) || s.Trim() == Services.ChangelogFile.DiskSyncPlaceholder;
                var newDesc = IsBlankDesc(localDesc) && !IsBlankDesc(fv.Description) ? fv.Description : localDesc;
                bool IsBlankLaunchTypes(string s) => string.IsNullOrWhiteSpace(s) || s.Trim() is "[]" or "null";
                var newLaunchTypes = IsBlankLaunchTypes(localLaunchTypes) && !IsBlankLaunchTypes(fv.LaunchTypes)
                    ? fv.LaunchTypes : localLaunchTypes;

                // Теги — объединение с учётом отметок о снятии (RowTagMerger). Голое объединение
                // множеств, которое было здесь раньше, решало нужную половину задачи — тег вешают на
                // давно разошедшуюся по машинам прошивку, и без объединения он к коллегам не доезжал, —
                // но не имело обратного хода: снятый тег возвращался с первой же машины, которая о
                // снятии ещё не знала, и ехал обратно к тому, кто снял. Теперь снятие — такое же
                // событие с отметкой времени, как и добавление, и выигрывает более позднее.
                var newTags = rowTags.Merge(existingRow.SyncId, fv.SyncId, localTags, fv.Tags, apply);

                // ОТКУДА ПРОШИВКА — исходное название и автор. Побеждает более поздняя правка;
                // у снимка со старой версии программы отметки нет, и тогда работает единственное
                // безопасное правило: непустое заполняет пустое, но не затирает чужое непустое.
                var incomingOrigin = fv.OriginChangedAt ?? "";
                var localOrigin = existingRow.OriginChangedAt ?? "";
                var originDecidedByTime = incomingOrigin.Length > 0 || localOrigin.Length > 0;
                var incomingOriginWins = originDecidedByTime
                    ? string.CompareOrdinal(incomingOrigin, localOrigin) > 0
                    : string.IsNullOrWhiteSpace(existingRow.SourceName) && !string.IsNullOrWhiteSpace(fv.SourceName);
                var newSourceName = incomingOriginWins ? fv.SourceName ?? "" : existingRow.SourceName ?? "";
                var newSourcePath = incomingOriginWins ? fv.SourcePath ?? "" : existingRow.SourcePath ?? "";
                var newAuthorName = incomingOriginWins ? fv.AuthorName ?? "" : existingRow.AuthorName ?? "";
                var newOriginStamp = incomingOriginWins && incomingOrigin.Length > 0 ? incomingOrigin : localOrigin;

                // ЗАВОДСКОЙ НОМЕР ШКАФА — обычный Backfill: непустое заполняет пустое, чужое
                // непустое не затирается. Так и работают с ОПЦ: заявка известна сразу, а SN
                // дописывают позже, когда шкаф собран, и дописать его может не тот, кто заводил
                // запись. До этой правки поле не ездило вовсе — см. CabinetSn в HierarchyExportData.
                var newCabinetSn = Backfill(existingRow.CabinetSn ?? "", fv.CabinetSn ?? "");

                // ИМЯ ФАЙЛА НА ДИСКЕ. Файл лежит в общей папке версии, то есть имя у всех одно, —
                // но переименовывает его операция над диском на ОДНОЙ машине («Перестроить
                // структуру диска», чистильщик). Побеждает более поздняя правка; отметок нет ни у
                // кого (старый снимок, никто не переименовывал) — имя не трогаем вовсе, как было до
                // этой правки. Пустое имя не приезжает никогда: стирать им своё нельзя.
                var incomingFileStamp = fv.FilenameChangedAt ?? "";
                var localFileStamp = existingRow.FilenameChangedAt ?? "";
                var incomingFileWins = !string.IsNullOrWhiteSpace(fv.Filename)
                                       && string.CompareOrdinal(incomingFileStamp, localFileStamp) > 0;
                var newFilename = incomingFileWins ? fv.Filename : existingRow.Filename ?? "";
                var newFileStamp = incomingFileWins ? incomingFileStamp : localFileStamp;

                var fieldsChanged = newFilename != (existingRow.Filename ?? "") ||
                                    newCabinetSn != (existingRow.CabinetSn ?? "") ||
                                    newSourceName != (existingRow.SourceName ?? "") ||
                                    newSourcePath != (existingRow.SourcePath ?? "") ||
                                    newAuthorName != (existingRow.AuthorName ?? "") ||
                                    newIoMap != localIoMap || newInstr != localInstr || newHmi != localHmi ||
                                    newExecHint != localExecHint || newHmiExecHint != localHmiExecHint || newModbus != localModbus ||
                                    newDesc != localDesc || newLaunchTypes != localLaunchTypes || newTags != localTags ||
                                    newExecution != existingRow.Execution;

                // Архивирование — третья составляющая состояния модерации, наравне со status и
                // released (очередь модерации отбирает строки по всем трём сразу, см.
                // GetUnreleasedFwVersionsWithNames). Раньше archived писался ТОЛЬКО при первичной
                // вставке: версия, убранная в архив на одной машине, у всех остальных так и оставалась
                // активной и продолжала висеть у них в модерации — ровно тот же класс расхождения, что
                // и с released до его появления здесь. Правило то же, монотонное: 0 → 1 применяем,
                // назад (разархивирование) не тянем — снимок мог быть собран до архивирования.
                // Отметка «эта версия сейчас в шкафах» считается изменением наравне с остальным.
                // Без этого случай «кроме отметки, ничего не поменялось» проходил мимо: строку
                // признавали неизменной и отметку не применяли вовсе — а именно так чаще всего и
                // бывает, отметку ставят отдельным действием, ничего больше не трогая.
                var markArrives = fv.ManualCurrent && !existingRow.ManualCurrent;

                // Состояние версии (активна / откатана) переносится ПО ВРЕМЕНИ ПРАВКИ, а не
                // монотонно. Прежнее правило звучало «активная может стать откатанной, обратно
                // никогда» — и получалась дверь в одну сторону: вернул версию в строй, отправил
                // изменения, а первый же снимок машины, которая об отмене ещё не знает, откатывал её
                // снова. Именно так выглядело «делаю актуальной новую, она откатывается сама».
                //
                // У снимка со старой версии программы отметки нет — тогда ведём себя как раньше
                // (только вперёд), иначе чужое молчание отменяло бы наш свежий откат.
                var incomingStamp = fv.StatusChangedAt ?? "";
                var localStamp = existingRow.StatusChangedAt ?? "";
                var statusDecidedByTime = incomingStamp.Length > 0 || localStamp.Length > 0;
                var incomingStatusWins = statusDecidedByTime
                    ? string.CompareOrdinal(incomingStamp, localStamp) > 0
                    : localStatus == "active";
                var newStatus = incomingStatusWins ? incomingStatus : localStatus;
                var newStatusStamp = incomingStatusWins && incomingStamp.Length > 0 ? incomingStamp : localStamp;
                var statusAdvances = newStatus != localStatus;

                var advances = statusAdvances ||
                               (localReleased == 0 && fv.Released != 0) ||
                               (localArchived == 0 && fv.Archived != 0) || fieldsChanged || markArrives;
                if (!advances) continue;

                counts.FwVersions++;
                if (!apply) continue;
                ExecuteNonQuery("""
                    UPDATE fw_versions SET status=@st, released=@rel, archived=@arch, io_map_path=@io, instructions_path=@instr,
                        hmi_path=@hmi, executable_hint=@eh, hmi_executable_hint=@heh, modbus_map_path=@mb,
                        description=@desc, launch_types=@lt, tags=@tags, execution=@execution,
                        status_changed_at=@st_at, hints_changed_at=@hints_at,
                        source_name=@source_name, source_path=@source_path, author_name=@author_name, origin_changed_at=@origin_at,
                        cabinet_sn=@cabinet_sn, filename=@filename, filename_changed_at=@filename_at
                    WHERE id=@id
                    """, cmd =>
                {
                    cmd.Parameters.AddWithValue("@cabinet_sn", newCabinetSn);
                    cmd.Parameters.AddWithValue("@filename", newFilename);
                    cmd.Parameters.AddWithValue("@filename_at", newFileStamp);
                    cmd.Parameters.AddWithValue("@source_name", newSourceName);
                    cmd.Parameters.AddWithValue("@source_path", newSourcePath);
                    cmd.Parameters.AddWithValue("@author_name", newAuthorName);
                    cmd.Parameters.AddWithValue("@origin_at", newOriginStamp);
                    cmd.Parameters.AddWithValue("@execution", newExecution);
                    cmd.Parameters.AddWithValue("@desc", newDesc);
                    cmd.Parameters.AddWithValue("@lt", newLaunchTypes);
                    cmd.Parameters.AddWithValue("@tags", newTags);
                    cmd.Parameters.AddWithValue("@st", newStatus);
                    cmd.Parameters.AddWithValue("@st_at", newStatusStamp);
                    cmd.Parameters.AddWithValue("@hints_at", newHintsStamp);
                    cmd.Parameters.AddWithValue("@rel", localReleased != 0 ? 1 : fv.Released);
                    cmd.Parameters.AddWithValue("@arch", localArchived != 0 ? 1 : fv.Archived);
                    cmd.Parameters.AddWithValue("@io", newIoMap);
                    cmd.Parameters.AddWithValue("@instr", newInstr);
                    cmd.Parameters.AddWithValue("@hmi", newHmi);
                    cmd.Parameters.AddWithValue("@eh", newExecHint);
                    cmd.Parameters.AddWithValue("@heh", newHmiExecHint);
                    cmd.Parameters.AddWithValue("@mb", newModbus);
                    cmd.Parameters.AddWithValue("@id", id);
                });

                // Отметка «эта версия сейчас в шкафах» переносится ТОЛЬКО в сторону «поставлена»,
                // как и «инструкции не будет»: машина со старой программой поля не присылает вовсе,
                // и её молчание (false) снимало бы отметку туда-сюда при каждом обмене. Снимается
                // отметка руками на каждой машине — как и удаление записей справочника.
                //
                // Ставим через SetFwVersionManualCurrent, а не полем в UPDATE: отметка в группе
                // может быть только одна, и снять её у соседей обязано то же самое место, что и при
                // ручной установке, — иначе после обмена их окажется две.
                if (fv.ManualCurrent) SetFwVersionManualCurrent(id);
                continue;
            }

            // No local row at all — if the source had already deleted it, there's nothing to
            // materialize: inserting it just to immediately hide it behind deleted_at would be
            // pointless (and would leave a phantom row with no matching on-disk folder on THIS
            // machine to ever clean up).
            if (!string.IsNullOrEmpty(fv.DeletedAt)) continue;

            counts.FwVersions++;
            if (!apply) continue;

            ExecuteNonQuery("""
                INSERT INTO fw_versions
                   (subtype_id, controller_id, eq_prefix, sub_prefix, hw_version, sw_version,
                    dt_str, version_raw, filename, filename_changed_at, source_name, source_path, author_name, disk_path, local_path, description, changelog,
                    launch_types, io_map_path, instructions_path, hmi_path, executable_hint, hmi_executable_hint,
                    modbus_map_path, is_opc, request_num, cabinet_sn,
                    upload_date, archived, tags, status, released, sync_id, config_name, copy_of, execution)
                VALUES(@subtype_id,@controller_id,@eq_prefix,@sub_prefix,@hw_version,@sw_version,
                    @dt_str,@version_raw,@filename,@filename_at,@source_name,@source_path,@author_name,@disk_path,@local_path,@description,@changelog,
                    @launch_types,@io_map_path,@instructions_path,@hmi_path,@executable_hint,@hmi_executable_hint,
                    @modbus_map_path,@is_opc,@request_num,@cabinet_sn,
                    @upload_date,@archived,@tags,@status,@released,@sync_id,@config_name,@copy_of,@execution)
                """, cmd =>
            {
                cmd.Parameters.AddWithValue("@config_name", fv.ConfigName ?? "");
                // Исходное имя файла едет вместе со строкой и больше не меняется: его задаёт загрузка
                // (FirmwareUploadService), и перетирать его чужим значением при обновлении записи
                // незачем — файл-то один и тот же.
                cmd.Parameters.AddWithValue("@source_name", fv.SourceName ?? "");
                cmd.Parameters.AddWithValue("@source_path", fv.SourcePath ?? "");
                cmd.Parameters.AddWithValue("@author_name", fv.AuthorName ?? "");
                // ИСПОЛНЕНИЕ едет вместе со строкой: без него прошивка «3 насоса» приезжала бы к
                // коллеге обычной и тут же считалась заменой соседней линейки (см. FwExecution).
                // Снимок со старой версии приложения этого поля не содержит — приезжает '', то есть
                // ровно «обычная прошивка», и поведение у получателя прежнее.
                cmd.Parameters.AddWithValue("@execution", FwExecution.Normalize(fv.Execution));
                // Родство копий (см. столбец fw_versions.copy_of) едет вместе с записью: оно указано
                // через sync_id, то есть у коллеги значит ровно то же самое, что у автора.
                cmd.Parameters.AddWithValue("@copy_of", fv.CopyOf ?? "");
                // Прошивка заводится с ТЕМ ЖЕ sync_id, что у отправителя, — иначе строка «та же
                // самая», но связать её с оригиналом было бы уже нечем. Пустой (старый экспорт) —
                // заводим свой: он ничего не ломает, а следующая синхронизация с обновлённой машины
                // перенимет её значение по натуральному ключу.
                cmd.Parameters.AddWithValue("@sync_id", string.IsNullOrEmpty(fv.SyncId) ? Guid.NewGuid().ToString() : fv.SyncId);
                cmd.Parameters.AddWithValue("@subtype_id", subId.Value);
                cmd.Parameters.AddWithValue("@controller_id", ctrlId.Value);
                cmd.Parameters.AddWithValue("@eq_prefix", fv.EqPrefix);
                cmd.Parameters.AddWithValue("@sub_prefix", fv.SubPrefix);
                cmd.Parameters.AddWithValue("@hw_version", fv.HwVersion);
                cmd.Parameters.AddWithValue("@sw_version", fv.SwVersion);
                cmd.Parameters.AddWithValue("@dt_str", fv.DtStr);
                cmd.Parameters.AddWithValue("@version_raw", fv.VersionRaw);
                cmd.Parameters.AddWithValue("@filename", fv.Filename);
                cmd.Parameters.AddWithValue("@disk_path", fv.DiskPath);
                cmd.Parameters.AddWithValue("@local_path", fv.LocalPath);
                cmd.Parameters.AddWithValue("@description", fv.Description);
                cmd.Parameters.AddWithValue("@changelog", fv.Changelog);
                cmd.Parameters.AddWithValue("@launch_types", fv.LaunchTypes);
                cmd.Parameters.AddWithValue("@io_map_path", fv.IoMapPath);
                cmd.Parameters.AddWithValue("@instructions_path", fv.InstructionsPath);
                cmd.Parameters.AddWithValue("@hmi_path", fv.HmiPath);
                cmd.Parameters.AddWithValue("@executable_hint", fv.ExecutableHint);
                cmd.Parameters.AddWithValue("@hmi_executable_hint", fv.HmiExecutableHint);
                cmd.Parameters.AddWithValue("@modbus_map_path", fv.ModbusMapPath);
                cmd.Parameters.AddWithValue("@is_opc", fv.IsOpc);
                cmd.Parameters.AddWithValue("@request_num", fv.RequestNum);
                // Заводской номер шкафа — вторая половина «адреса» разовой прошивки. Без него у
                // коллеги не достраивалось ни имя файла, ни копируемый номер версии (см. CabinetSn
                // в HierarchyExportData).
                cmd.Parameters.AddWithValue("@cabinet_sn", fv.CabinetSn ?? "");
                // Отметка переименования едет вместе с именем: иначе следующая же синхронизация с
                // машины, которая о переименовании не знает, выглядела бы свежее.
                cmd.Parameters.AddWithValue("@filename_at", fv.FilenameChangedAt ?? "");
                cmd.Parameters.AddWithValue("@upload_date", string.IsNullOrEmpty(fv.UploadDate) ? NowIso() : fv.UploadDate);
                cmd.Parameters.AddWithValue("@archived", fv.Archived);
                cmd.Parameters.AddWithValue("@tags", fv.Tags);
                cmd.Parameters.AddWithValue("@status", string.IsNullOrEmpty(fv.Status) ? "active" : fv.Status);
                cmd.Parameters.AddWithValue("@released", fv.Released);
            });

            // Та же отметка «эта версия сейчас в шкафах» у только что заведённой строки — по тем же
            // правилам, что и выше: переносится лишь «поставлена», и ставится тем же методом, чтобы
            // в группе она осталась одна.
            if (fv.ManualCurrent)
                SetFwVersionManualCurrent(Convert.ToInt32(ExecuteScalar("SELECT last_insert_rowid()")));
        }

        // ── Узкий канал доставки решений модерации (см. ExportedModerationDecision). ИДЁТ ПОСЛЕ
        //    блока fw_versions выше намеренно: решение может относиться к строке, которую этот же
        //    импорт только что и вставил.
        ApplyModerationDecisions(data.ModerationDecisions, counts, apply, subtypeSyncToId, controllerSyncToId);

        ImportParamFiles(data, subtypeSyncToId, counts, apply, authoritative);
        // Доп. материалы — ПОСЛЕ блока fw_versions и решений модерации, по той же причине, что и они:
        // вложение может относиться к прошивке, которую этот же импорт только что и завёл.
        ImportFwAttachments(data, subtypeSyncToId, controllerSyncToId, counts, apply);
        // Таблицы параметров привязаны к ФАЙЛУ на диске (папка + имя), а не к строке param_files, и
        // ни от какой другой секции не зависят — но идут после param_files намеренно: документ и
        // файл, к которому он относится, обычно приезжают одним снимком, и заводить документ раньше
        // файла незачем.
        ImportParamTables(data, subtypeSyncToId, counts, apply);
        // Паспорта из синхронизации убраны: секцию data.Passports эта версия не читает вовсе (см.
        // ExportHierarchyData). Старый клиент мог прислать её заполненной — она просто игнорируется.

        return counts;
    }

    /// <summary>Синхронизация доп. материалов прошивок (см. ExportedFwAttachment). Секция аддитивная,
    /// как fw_versions/param_files, и правила ровно те же, слово в слово:
    /// <list type="bullet">
    /// <item>секции нет вовсе (null — снимок со старой версии приложения) — не трогаем НИЧЕГО. Это не
    ///       то же самое, что пустой список: пустой означает «у отправителя вложений нет», а null —
    ///       «отправитель о них не знает», и принять второе за первое значило бы позволить старому
    ///       клиенту стирать чужие вложения;</item>
    /// <item>локальное снятие постоянно: приехавшая «живая» копия с машины, которая об удалении ещё не
    ///       знает, вложение не воскрешает;</item>
    /// <item>приехавший тумбстоун зеркалится — но ТОЛЬКО в БД: файл на диске не трогаем, он общий и
    ///       может быть единственной копией (удаляет его лишь оператор своей рукой, см.
    ///       FirmwareExtraFilesService);</item>
    /// <item>вид и комментарий у совпавшей строки сводятся по updated_at — выигрывает более поздняя
    ///       правка, а не тот, кто позже нажал импорт.</item>
    /// </list>
    /// Вид из чужой строки в СПРАВОЧНИК не добавляется намеренно: осознанно удалённый вид иначе
    /// воскресал бы с каждым приехавшим вложением — ровно та грабля, ради которой заведён
    /// flat_list_state. Сам справочник едет своей секцией и разбирается ImportFlatList выше; вложение
    /// же показывает свой вид в любом случае, даже если в списке его уже нет.</summary>
    private void ImportFwAttachments(HierarchyExportData data, Dictionary<string, int> subtypeSyncToId,
        Dictionary<string, int> controllerSyncToId, ImportCounts counts, bool apply)
    {
        if (data.FwAttachments is null) return;

        foreach (var inc in data.FwAttachments)
        {
            var local = FindFwAttachmentBySyncId(inc.SyncId);
            if (local is not null)
            {
                if (!string.IsNullOrEmpty(local.DeletedAt)) continue;

                if (!string.IsNullOrEmpty(inc.DeletedAt))
                {
                    counts.FwAttachmentsRemoved++;
                    if (apply) TombstoneFwAttachment(local.Id!.Value, inc.DeletedAt);
                    continue;
                }

                if (string.CompareOrdinal(inc.UpdatedAt, local.UpdatedAt) <= 0) continue;
                if (inc.Kind == local.Kind && inc.Comment == local.Comment) continue;

                counts.FwAttachmentsUpdated++;
                if (apply) UpdateFwAttachment(local.Id!.Value, inc.Kind, inc.Comment, inc.UpdatedAt);
                continue;
            }

            // Строки нет, а входящая уже снята — материализовать нечего: завести её только чтобы тут
            // же спрятать под тумбстоуном значит показать фантом (та же логика, что у fw_versions).
            if (!string.IsNullOrEmpty(inc.DeletedAt)) continue;

            var fwId = ResolveFwVersionForAttachment(inc, subtypeSyncToId, controllerSyncToId);
            if (fwId is null) continue;

            counts.FwAttachmentsAdded++;
            if (!apply) continue;
            AddFwAttachment(new Domain.FwAttachment
            {
                FwVersionId = fwId.Value,
                Filename = inc.Filename,
                // Путь абсолютный и записан в нотации отправителя — к нашему корню его приводит тот же
                // RemapFwPaths, что и остальные пути прошивки (см. ConfigSyncService.ApplyToDatabase),
                // а при открытии ещё и FirmwarePathLocalizer.
                DiskPath = inc.DiskPath,
                Kind = inc.Kind,
                Comment = inc.Comment,
                AddedBy = inc.AddedBy,
                AddedAt = inc.AddedAt,
                SyncId = inc.SyncId,
                UpdatedAt = inc.UpdatedAt,
            });
        }
    }

    /// <summary>Порядок групп из входящего снимка, с игнором регистра. ⚠️ Через TryAdd, а не
    /// ToDictionary: «Двигатель» и «двигатель» для SQLite — разные строки, обе могли доехать с разных
    /// машин, и ToDictionary с OrdinalIgnoreCase упал бы на такой паре (та же грабля, что описана у
    /// ImportFlatList).</summary>
    private static Dictionary<string, int> ParamGroupOrderFrom(List<ExportedManufacturer>? incoming)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in incoming ?? new())
            result.TryAdd(group.Name, group.SortOrder);
        return result;
    }

    /// <summary>Расставить группы по местам из ЭТАЛОННОГО снимка — только для тех, что уже есть
    /// локально (новые встали на своё место при заведении). Написание берётся местное: имя группы
    /// лежит в строках таблиц текстом, и переписать его значило бы разойтись с ними.</summary>
    private void ApplyParamGroupOrder(List<ExportedManufacturer>? incoming)
    {
        if (incoming is null) return;
        var order = ParamGroupOrderFrom(incoming);
        foreach (var name in GetParamGroups())
            if (order.TryGetValue(name, out var sortOrder))
                ExecuteNonQuery("UPDATE param_groups SET sort_order=@s WHERE name=@n", cmd =>
                {
                    cmd.Parameters.AddWithValue("@s", sortOrder);
                    cmd.Parameters.AddWithValue("@n", name);
                });
    }

    /// <summary>Синхронизация таблиц параметров ПЧ/УПП (см. ExportedParamTable). Секция аддитивная,
    /// правила те же, что у доп. материалов выше, и по тем же причинам: null — «отправитель о секции
    /// не знает» (снимок со старой версии), локальное снятие постоянно, приехавший тумбстоун
    /// зеркалится, шапка документа (название, производитель) сводится по updated_at.
    ///
    /// Своё здесь — РЕВИЗИИ. Ревизия неизменяема, кроме поля «зачем», поэтому:
    /// <list type="bullet">
    /// <item>ревизии, которой нет локально, строки приезжают вместе с ней и записываются как есть —
    ///       сводить в них нечего, у одинакового sync_id они одинаковы по определению;</item>
    /// <item>у совпавшей ревизии сводится ОДНО поле — reason, по updated_at. Summary не сводится
    ///       вовсе: его считает программа по строкам, а строки неизменяемы;</item>
    /// <item>⚠️ НОМЕР приехавшей ревизии сохраняется как прислан и не пересчитывается — но и
    ///       человеку он больше не показывается. Хранимый номер присвоила заведшая машина, между
    ///       машинами он не уникален (две, не видевшие правок друг друга, обе заведут «третью»), и
    ///       переписывать его у себя нельзя: под ним ревизия названа в чужих Summary. Человеку
    ///       показывается место ревизии в истории по времени заведения — оно считается при чтении и
    ///       одинаково у всех, см. ParamTableNumbering.</item>
    /// </list>
    /// Группа строки в СПРАВОЧНИК не добавляется — ровно как вид доп. материала: осознанно удалённая
    /// группа иначе воскресала бы с каждой приехавшей ревизией. Справочник едет своей секцией.</summary>
    /// <summary>Подтипы свободной таблицы ДЛЯ ВЫГРУЗКИ — местные id переводятся в переносимую
    /// адресацию (sync_id подтипа плюс имена типа и подтипа запасным ключом), ровно как у
    /// param_files. Подтип, которого в справочнике уже нет, пропускается: слать пустую ссылку
    /// значит просить получателя гадать.</summary>
    private List<ExportedParamTableSubtype> ExportParamTableSubtypes(Domain.ParamTable table)
    {
        var result = new List<ExportedParamTableSubtype>();
        var wanted = Services.ParamTableBinding.ParseIds(table.SubtypeIds);
        if (wanted.Count == 0) return result;

        foreach (var id in wanted)
            using (var r = ExecuteReader("""
                SELECT es.sync_id AS subtype_sync_id, es.name AS subtype_name, eg.name AS group_name
                FROM equipment_subtypes es JOIN equipment_groups eg ON es.group_id = eg.id
                WHERE es.id=@id
                """, cmd => cmd.Parameters.AddWithValue("@id", id)))
                if (r.Read())
                    result.Add(new ExportedParamTableSubtype
                    {
                        SubtypeSyncId = GetString(r, "subtype_sync_id"),
                        SubtypeName = GetString(r, "subtype_name"),
                        GroupName = GetString(r, "group_name"),
                    });

        return result;
    }

    /// <summary>Подтипы приехавшей свободной таблицы — в местные id. Подтип, которого у получателя
    /// нет вовсе, пропускается молча: завести его здесь значило бы вырастить справочник шкафов из
    /// документа, а он едет своей секцией.
    ///
    /// Пустая строка на выходе — это «привязки нет», и записывается она так же честно, как
    /// непустая: отправитель мог привязку СНЯТЬ, и промолчать об этом — оставить её жить вечно.
    /// Различать «снял» и «не знает о поле» приходится выше по вызову, по null самого списка.</summary>
    private string ResolveParamTableSubtypes(List<ExportedParamTableSubtype> incoming,
        Dictionary<string, int> subtypeSyncToId)
    {
        var ids = new List<int>();
        foreach (var s in incoming)
        {
            var id = ResolveId("equipment_subtypes", s.SubtypeSyncId, subtypeSyncToId, "name", s.SubtypeName, s.GroupName);
            if (id is int value) ids.Add(value);
        }
        return Services.ParamTableBinding.FormatIds(ids);
    }

    private void ImportParamTables(HierarchyExportData data, Dictionary<string, int> subtypeSyncToId,
        ImportCounts counts, bool apply)
    {
        if (data.ParamTables is null) return;

        foreach (var inc in data.ParamTables)
        {
            if (string.IsNullOrWhiteSpace(inc.SyncId)) continue;

            var local = FindParamTableBySyncId(inc.SyncId);
            if (local is null)
            {
                // Строки нет, а входящая уже снята — материализовать нечего (та же логика, что у
                // fw_versions и доп. материалов): завести документ только чтобы тут же спрятать его
                // под тумбстоуном значит показать фантом.
                if (!string.IsNullOrEmpty(inc.DeletedAt)) continue;

                counts.ParamTablesAdded++;
                if (!apply)
                {
                    // Ревизии нового документа считаются и в сухом прогоне: плашка приёма обязана
                    // обещать ровно то, что применение применит, иначе она обещает «1 документ», а
                    // приезжает документ с восемью редакциями (тот же довод, что у CountSettingsChanges).
                    // Номер документа здесь не нужен — писать всё равно нечего.
                    ImportParamTableRevisions(0, inc, counts, apply: false);
                    continue;
                }

                var id = AddParamTable(new Domain.ParamTable
                {
                    // Путь абсолютный и в нотации отправителя — к нашему корню его приводит тот же
                    // RemapFwPaths, что и остальные пути (см. ConfigSyncService.ApplyToDatabase).
                    DiskPath = inc.DiskPath,
                    Filename = inc.Filename,
                    Name = inc.Name,
                    Manufacturer = inc.Manufacturer,
                    Tags = inc.Tags,
                    // Привязка к шкафам приезжает переносимой (sync_id подтипа + имена) и здесь же
                    // переводится в местные id: чужая «31» у нас означала бы другой шкаф.
                    SubtypeIds = inc.Subtypes is null ? "" : ResolveParamTableSubtypes(inc.Subtypes, subtypeSyncToId),
                    CreatedAt = inc.CreatedAt,
                    UpdatedAt = inc.UpdatedAt,
                    SyncId = inc.SyncId,
                });
                ImportParamTableColumns(id, inc);
                ImportParamTableRevisions(id, inc, counts, apply: true);
                continue;
            }

            if (!string.IsNullOrEmpty(local.DeletedAt)) continue;

            if (!string.IsNullOrEmpty(inc.DeletedAt))
            {
                counts.ParamTablesRemoved++;
                if (apply) TombstoneParamTable(local.Id!.Value, inc.DeletedAt);
                continue;
            }

            // Привязка к шкафам сводится вместе с остальной шапкой и той же отметкой времени.
            // null — снимок со старой версии: отправитель о поле не знает, и трогать свою привязку
            // по его молчанию нельзя (тот же принцип, что у param_columns выше).
            var incomingSubtypes = inc.Subtypes is null
                ? local.SubtypeIds
                : ResolveParamTableSubtypes(inc.Subtypes, subtypeSyncToId);

            if (string.CompareOrdinal(inc.UpdatedAt, local.UpdatedAt) > 0
                && (inc.Name != local.Name || inc.Manufacturer != local.Manufacturer || inc.Tags != local.Tags
                    || incomingSubtypes != local.SubtypeIds))
            {
                counts.ParamTablesUpdated++;
                if (apply)
                {
                    UpdateParamTable(local.Id!.Value, inc.Name, inc.Manufacturer, inc.UpdatedAt);
                    // Подтипы отдельным вызовом — по той же причине, что и теги: общий метод шапки
                    // о них не знает, а отметка времени нужна ЧУЖАЯ, иначе применённая правка
                    // коллеги поехала бы обратно как более свежая.
                    UpdateParamTableSubtypes(local.Id.Value, incomingSubtypes, inc.UpdatedAt);
                    // Теги отдельным вызовом: их правят из своего окна, и общий метод шапки о них
                    // не знает. Отметка времени та же — иначе применённая правка коллеги поехала бы
                    // обратно как более свежая.
                    UpdateParamTableTags(local.Id.Value, inc.Tags, inc.UpdatedAt);
                }
            }

            if (apply) ImportParamTableColumns(local.Id!.Value, inc);

            // Ревизии разбираются ВСЕГДА, а не только когда изменилась шапка: обычный случай
            // синхронизации — «документ у всех давно есть, приехала его новая редакция».
            ImportParamTableRevisions(local.Id!.Value, inc, counts, apply);
        }
    }

    /// <summary>Свои столбцы документа. Опознаются по КЛЮЧУ, а не по заголовку: заголовок
    /// переименовывают, и матч по нему завёл бы у получателя второй такой же столбец, а содержимое
    /// строк осталось бы у первого.
    ///
    /// Сводится по updated_at, как и всё прочее LWW-хозяйство: переименование и перестановка
    /// уезжают к коллегам, снятие — тоже (тумбстоуном, иначе убранный столбец воскресал бы с первым
    /// же снимком с машины, которая о снятии ещё не знает).
    ///
    /// ⚠️ Снимок со СТАРОЙ версии (param_columns == null) разбирается по прежнему полю columns и
    /// строго аддитивно: там одни заголовки, и отличить «этого столбца у отправителя нет» от «он
    /// его убрал» невозможно — а раз невозможно, то ничего и не убираем.</summary>
    private void ImportParamTableColumns(int tableId, ExportedParamTable inc)
    {
        if (inc.ParamColumns is null)
        {
            foreach (var title in inc.Columns) AddParamTableColumn(tableId, title);
            return;
        }

        foreach (var column in inc.ParamColumns)
        {
            var key = string.IsNullOrWhiteSpace(column.Key) ? column.Title : column.Key;
            if (string.IsNullOrWhiteSpace(key)) continue;

            var local = FindParamTableColumn(tableId, key);
            if (local?.Id is not int localId)
            {
                // Столбец, снятый ещё до того, как доехал до нас: заводить его, чтобы тут же
                // спрятать под тумбстоуном, значит показать фантом (как у самих документов).
                if (column.DeletedAt.Length > 0) continue;
                AddParamTableColumn(tableId, column.Title, key, column.UpdatedAt);
                continue;
            }

            // Местное снятие постоянно: чужая живая копия его не отменяет — иначе убранный столбец
            // возвращался бы каждым снимком с машины, до которой снятие ещё не доехало.
            if (local.DeletedAt.Length > 0) continue;

            if (column.DeletedAt.Length > 0)
            {
                TombstoneParamTableColumn(localId, column.DeletedAt);
                continue;
            }

            if (string.CompareOrdinal(column.UpdatedAt, local.UpdatedAt) > 0
                && (column.Title != local.Title || column.SortOrder != local.SortOrder))
                UpdateParamTableColumn(localId, column.Title, column.SortOrder, column.UpdatedAt);
        }
    }

    private void ImportParamTableRevisions(int tableId, ExportedParamTable inc, ImportCounts counts, bool apply)
    {
        foreach (var rev in inc.Revisions)
        {
            if (string.IsNullOrWhiteSpace(rev.SyncId)) continue;

            var local = FindParamTableRevisionBySyncId(rev.SyncId);
            if (local is null)
            {
                if (!string.IsNullOrEmpty(rev.DeletedAt)) continue;

                counts.ParamTableRevisionsAdded++;
                if (!apply) continue;

                AddParamTableRevision(new Domain.ParamTableRevision
                {
                    TableId = tableId,
                    Number = rev.Number,
                    Reason = rev.Reason,
                    Summary = rev.Summary,
                    Author = rev.Author,
                    CreatedAt = rev.CreatedAt,
                    SyncId = rev.SyncId,
                    UpdatedAt = rev.UpdatedAt,
                    Rows = rev.Rows.Select(r => new Domain.ParamTableRow
                    {
                        Kind = r.Kind,
                        GroupName = r.GroupName,
                        Code = r.Code,
                        Title = r.Title,
                        Value = r.Value,
                        ValueState = r.ValueState,
                        Factory = r.Factory,
                        Unit = r.Unit,
                        Description = r.Description,
                        Applicability = r.Applicability,
                        AppliesWhen = r.AppliesWhen,
                        Purpose = r.Purpose,
                        Extra = r.Extra,
                    }).ToList(),
                });
                continue;
            }

            if (!string.IsNullOrEmpty(local.DeletedAt)) continue;

            if (!string.IsNullOrEmpty(rev.DeletedAt))
            {
                counts.ParamTableRevisionsRemoved++;
                if (apply) TombstoneParamTableRevision(local.Id!.Value, rev.DeletedAt);
                continue;
            }

            // Единственное сводимое поле ревизии. Строки — снимок, и переписывать их приехавшей
            // копией значит рассказывать про прошлое неправду.
            if (string.CompareOrdinal(rev.UpdatedAt, local.UpdatedAt) > 0 && rev.Reason != local.Reason && apply)
                UpdateParamTableRevisionReason(local.Id!.Value, rev.Reason, rev.UpdatedAt);
        }
    }

    /// <summary>К какой ЛОКАЛЬНОЙ строке прошивки относится приехавшее вложение: сначала по sync_id
    /// прошивки, потом по её натуральному ключу (подтип + контроллер + version_raw + config_name) —
    /// запасной вариант нужен на первом контакте двух независимо заведённых баз, пока строки ещё не
    /// обменялись sync_id. Прошивки нет — вложение пропускается: приедет со следующей синхронизацией,
    /// когда доедет и сама версия (секция аддитивная, терять здесь нечего).</summary>
    private int? ResolveFwVersionForAttachment(ExportedFwAttachment inc,
        Dictionary<string, int> subtypeSyncToId, Dictionary<string, int> controllerSyncToId)
    {
        if (!string.IsNullOrEmpty(inc.FwSyncId))
        {
            var bySync = ExecuteScalar("SELECT id FROM fw_versions WHERE sync_id=@sy AND deleted_at=''",
                cmd => cmd.Parameters.AddWithValue("@sy", inc.FwSyncId));
            if (bySync is long l) return (int)l;
        }

        var subId = ResolveId("equipment_subtypes", inc.SubtypeSyncId, subtypeSyncToId, "name", inc.SubtypeName, inc.GroupName);
        var ctrlId = ResolveId("controller_models", inc.ControllerSyncId, controllerSyncToId, "name", inc.ControllerName);
        if (subId is null || ctrlId is null) return null;

        var byKey = ExecuteScalar("""
            SELECT id FROM fw_versions
            WHERE subtype_id=@s AND controller_id=@c AND version_raw=@v
              AND COALESCE(config_name,'') = @cfg AND deleted_at=''
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@s", subId.Value);
            cmd.Parameters.AddWithValue("@c", ctrlId.Value);
            cmd.Parameters.AddWithValue("@v", inc.VersionRaw);
            cmd.Parameters.AddWithValue("@cfg", inc.ConfigName ?? "");
        });
        return byKey is long l2 ? (int)l2 : null;
    }

    /// <summary>Синхронизация файлов параметров. Раньше здесь было три строки: «нашли по тройке
    /// (подтип + производитель + имя файла) → пропустить, не нашли → вставить». Из-за этого
    /// (а) удаление/архивация записи не уезжали к коллегам вообще (в снимок архивные не попадали, а
    /// для аддитивного импорта «строки нет» неотличимо от «эта машина о ней ещё не знает»),
    /// (б) уже совпавшая строка не обновлялась никогда — ни свежая дата перезаливки, ни описание, ни
    /// теги до коллег не доезжали, (в) переименование файла выглядело как новая запись, а старая
    /// оставалась висеть. Итог: «у меня 2 записи, а у коллеги 4, и все не те».
    ///
    /// Теперь ровно та же схема, что давно работает для иерархии:
    ///   • соотнесение по sync_id; при первом контакте двух независимо заведённых баз (у обеих строк
    ///     свои GUID) — откат на натуральный ключ и «усыновление» входящего sync_id, после чего
    ///     стороны говорят об одной и той же строке уже по идентификатору;
    ///   • архив (archived=1) — положительный тумбстоун: приезжает как «снято» и архивируется здесь;
    ///   • локальная архивация постоянна и не воскрешается входящей «живой» копией с машины, которая
    ///     об удалении ещё не знает (правило 1 у fw_versions, дословно);
    ///   • совпавшая живая строка обновляется: дата/описание — от более свежей загрузки, теги —
    ///     объединением (тег добавляют уже разошедшейся записи, поэтому именно union, а не замена).
    ///
    /// disk_path у совпавшей строки НЕ трогается: это абсолютный путь машины-источника, у получателя
    /// свой корень/буква диска (см. FirmwarePathLocalizer). Он копируется только при вставке новой
    /// строки — ровно как было до этой правки.</summary>
    private void ImportParamFiles(HierarchyExportData data, Dictionary<string, int> subtypeSyncToId,
        ImportCounts counts, bool apply, bool authoritative)
    {
        var incomingSyncIds = new HashSet<string>(StringComparer.Ordinal);
        // sync_id локальных строк, которые этот проход уже «занял» под конкретную входящую запись —
        // иначе две входящие строки с одинаковым натуральным ключом (такое бывает у снимка со старой
        // версии, где тройка не была уникальной) обе усыновили бы одну и ту же локальную строку.
        var claimed = new HashSet<int>();
        var rowTags = new RowTagMerger(this, data.FlatListState);

        foreach (var pf in data.ParamFiles)
        {
            if (!string.IsNullOrEmpty(pf.SyncId)) incomingSyncIds.Add(pf.SyncId);

            var subId = ResolveId("equipment_subtypes", pf.SubtypeSyncId, subtypeSyncToId, "name", pf.SubtypeName, pf.GroupName);
            if (subId is null) continue;

            var local = FindParamFileBySyncId(pf.SyncId);
            var adoptSyncId = false;
            if (local is null)
            {
                // Первый контакт: соотносим по натуральному ключу. Тот же ключ, что и раньше, и
                // намеренно БЕЗ disk_path — он абсолютный и на разных машинах разный, из-за чего
                // старое сравнение с ним не совпадало никогда и каждый цикл синхронизации вставлял
                // те же файлы заново (178 строк на 2 реальных файла).
                local = FindLiveParamFile(subId.Value, pf.Manufacturer, pf.Filename);
                if (local is not null && local.Id is not null && claimed.Contains(local.Id.Value)) local = null;
                adoptSyncId = local is not null && !string.IsNullOrEmpty(pf.SyncId) && local.SyncId != pf.SyncId;
            }

            if (local is null)
            {
                // Строки нет и входящая уже снята — материализовать нечего: завести её только чтобы
                // тут же спрятать под archived, значит показать коллеге фантом (та же логика, что у
                // входящего tombstone'а fw_versions без локальной строки).
                if (pf.Archived != 0) continue;

                counts.ParamFiles++;
                if (!apply) continue;
                AddParamFile(new Domain.ParamFile
                {
                    SubtypeId = subId.Value,
                    Manufacturer = pf.Manufacturer,
                    Filename = pf.Filename,
                    DiskPath = pf.DiskPath,
                    Description = pf.Description,
                    UploadDate = string.IsNullOrEmpty(pf.UploadDate) ? NowIso() : pf.UploadDate,
                    Tags = pf.Tags,
                    SyncId = pf.SyncId,
                });
                continue;
            }

            var localId = local.Id!.Value;
            claimed.Add(localId);
            if (apply && adoptSyncId) SetParamFileSyncId(localId, pf.SyncId);

            // Локальная архивация постоянна: снятую здесь запись не воскрешает входящая живая копия.
            if (local.Archived) continue;

            if (pf.Archived != 0)
            {
                counts.ParamFilesRemoved++;
                if (apply) DeleteParamFile(localId);
                continue;
            }

            var incomingNewer = string.CompareOrdinal(pf.UploadDate, local.UploadDate) > 0;
            var newDescription = local.Description;
            if (!string.IsNullOrWhiteSpace(pf.Description) &&
                (incomingNewer || string.IsNullOrWhiteSpace(local.Description)))
                newDescription = pf.Description;
            var newUploadDate = incomingNewer ? pf.UploadDate : local.UploadDate;

            // Теги — объединение с учётом отметок о снятии, дословно как у fw_versions (см.
            // RowTagMerger): добавленный где угодно тег доезжает везде, а снятый больше не
            // воскресает с машины, которая о снятии ещё не знает.
            var newTags = rowTags.Merge(local.SyncId, pf.SyncId, local.Tags, pf.Tags, apply);

            if (newDescription == local.Description && newUploadDate == local.UploadDate && newTags == local.Tags)
                continue;

            counts.ParamFilesUpdated++;
            if (!apply) continue;
            UpdateParamFileUpload(localId, local.DiskPath, newDescription, newUploadDate);
            // Отметки о снятии/навешивании уже расставлены самим слиянием — здесь нужна ТОЛЬКО запись
            // строки тегов, иначе UpdateParamFileTags поставил бы поверх свежие «сейчас» и чужое
            // решение поехало бы обратно как наше собственное, только что принятое.
            if (newTags != local.Tags)
                ExecuteNonQuery("UPDATE param_files SET tags=@t WHERE id=@id",
                    cmd => { cmd.Parameters.AddWithValue("@t", newTags); cmd.Parameters.AddWithValue("@id", localId); });
        }

        // ── Эталонная синхронизация: записи параметров, которых в ПОЛНОМ снимке отправителя нет
        //    вовсе (ни живых, ни архивных) — та же механика, что уже есть у подтипов/типов/
        //    контроллеров/модификаций выше. Закрывает ровно тот случай, который тумбстоуном не
        //    закрывается в принципе: мусорная строка завелась на чужой машине, «эталонная» её никогда
        //    не видела, поэтому надгробия для неё нет и быть не может.
        //    Архивируем, а не удаляем: файл на диске остаётся, запись просто перестаёт мешаться, и
        //    решение уезжает дальше тумбстоуном.
        //    ParamFilesHaveSync — обязательный предохранитель: снимок со старой версии приложения не
        //    содержит ни sync_id, ни архивных строк, и принять его за полный означало бы вычистить у
        //    всех получателей всю таблицу параметров разом.
        if (!authoritative || !data.ParamFilesHaveSync) return;

        var localLive = new List<(int Id, string SyncId)>();
        using (var r = ExecuteReader("SELECT id, sync_id FROM param_files WHERE archived = 0 AND sync_id IS NOT NULL AND sync_id != ''"))
            while (r.Read())
                localLive.Add((r.GetInt32(0), r.GetString(1)));

        foreach (var (id, syncId) in localLive)
        {
            // claimed — строки, которые цикл выше уже соотнёс с входящей записью. Проверять только
            // incomingSyncIds нельзя: при первом контакте строка совпадает по натуральному ключу и
            // усыновляет чужой sync_id, а в режиме предпросмотра (apply=false) усыновление физически
            // не выполняется — без этой проверки предпросмотр показывал бы «будет снято» для строк,
            // которые на самом деле спокойно совпали.
            if (incomingSyncIds.Contains(syncId) || claimed.Contains(id)) continue;
            counts.ParamFilesRemoved++;
            if (apply) DeleteParamFile(id);
        }
    }

    // ── Sync-id-aware lookup helpers ─────────────────────────────────────────

    /// <summary>Локальная строка fw_versions в том объёме, который нужен импорту (см.
    /// ImportHierarchyDataCore) — всё, что он сравнивает и переносит.</summary>
    private sealed record LocalFwRow(int Id, string SyncId, string Status, int Released, int Archived,
        string IoMapPath, string InstructionsPath, string HmiPath, string ExecutableHint,
        string HmiExecutableHint, string ModbusMapPath, string DeletedAt, string DiskPath,
        string Description, string LaunchTypes, string Tags,
        int SubtypeId, int ControllerId, string VersionRaw, string ConfigName, string Execution,
        bool ManualCurrent, string StatusChangedAt, string HintsChangedAt,
        string SourceName, string SourcePath, string AuthorName, string OriginChangedAt, string CabinetSn,
        string Filename, string FilenameChangedAt,
        // Корзина (docs/firmware-trash.md): по этим трём приём решает, обратимо ли надгробие.
        // RestoredAt — когда вернули; PurgeAfter пусто означает старое, вечное надгробие;
        // PurgedAt непусто — стёрто окончательно, снова вечное.
        string RestoredAt, string PurgeAfter, string PurgedAt);

    /// <summary>«Та же самая» прошивка в локальной базе: СНАЧАЛА по sync_id, и только если его нет
    /// (или строка по нему не нашлась) — по прежнему натуральному ключу подтип+контроллер+version_raw.
    ///
    /// Порядок именно такой, и в этом весь смысл столбца. Натуральный ключ не переживает правок,
    /// которые программа сама же и разрешает: «переназначить версию другому контроллеру» меняет
    /// controller_id, переписывание hw модификации — version_raw (а с ним и имя папки). После любой из
    /// них снимок с машины-автора переставал находить соответствующую строку у получателя: приехавшее
    /// надгробие/вывод из модерации применять было не к чему, рядом вставлялся дубликат, а исходная
    /// запись получателя оставалась висеть в очереди модерации навсегда. sync_id переживает обе
    /// правки, поэтому состояние доезжает до той же строки. Откат на натуральный ключ обязателен для
    /// первого контакта (у сторон разные sync_id) и для снимков со старой версии приложения.</summary>
    /// <param name="configName">Имя конфигурации из снимка; null/пусто — обычная запись (снимок со
    /// старой версии приложения этого поля не содержит вовсе).</param>
    private LocalFwRow? FindFwVersionRow(string syncId, int subtypeId, int controllerId, string versionRaw,
        string? configName)
    {
        const string cols = """
            id, sync_id, status, released, archived, io_map_path, instructions_path, hmi_path,
            executable_hint, hmi_executable_hint, modbus_map_path, deleted_at, disk_path, hints_changed_at,
            description, launch_types, tags, subtype_id, controller_id, version_raw, config_name,
            execution, manual_current, status_changed_at, source_name, source_path, author_name, origin_changed_at,
            cabinet_sn, filename, filename_changed_at, restored_at, purge_after, purged_at
            """;

        if (!string.IsNullOrEmpty(syncId))
        {
            using var bySync = ExecuteReader($"SELECT {cols} FROM fw_versions WHERE sync_id=@sy",
                cmd => cmd.Parameters.AddWithValue("@sy", syncId));
            if (bySync.Read()) return ReadLocalFwRow(bySync);
        }

        // config_name — полноправная часть натурального ключа: у всех КОНФИГУРАЦИЙ одной прошивки
        // (см. столбец config_name в Database.cs) подтип, контроллер и version_raw совпадают, и без
        // имени варианта приёмник соотносил бы каждую следующую конфигурацию с той же самой локальной
        // строкой — все заготовленные варианты схлопывались бы в один с объединёнными тегами. Пустое
        // имя ищет ровно обычные записи, поэтому для снимка со старой версии приложения (где поля нет
        // вовсе) сопоставление остаётся ровно прежним.
        using var byKey = ExecuteReader(
            $"""
            SELECT {cols} FROM fw_versions
            WHERE subtype_id=@s AND controller_id=@c AND version_raw=@v
              AND COALESCE(config_name,'') = @cfg
            """,
            cmd =>
            {
                cmd.Parameters.AddWithValue("@s", subtypeId);
                cmd.Parameters.AddWithValue("@c", controllerId);
                cmd.Parameters.AddWithValue("@v", versionRaw);
                cmd.Parameters.AddWithValue("@cfg", configName ?? "");
            });
        return byKey.Read() ? ReadLocalFwRow(byKey) : null;
    }

    private static LocalFwRow ReadLocalFwRow(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        GetInt(r, "id"), GetString(r, "sync_id"), GetString(r, "status"), GetInt(r, "released"), GetInt(r, "archived"),
        GetString(r, "io_map_path"), GetString(r, "instructions_path"), GetString(r, "hmi_path"),
        GetString(r, "executable_hint"), GetString(r, "hmi_executable_hint"), GetString(r, "modbus_map_path"),
        GetString(r, "deleted_at"), GetString(r, "disk_path"),
        GetString(r, "description"), GetString(r, "launch_types", "[]"), GetString(r, "tags"),
        GetInt(r, "subtype_id"), GetInt(r, "controller_id"), GetString(r, "version_raw"), GetString(r, "config_name"),
        GetString(r, "execution"), GetInt(r, "manual_current") != 0, GetString(r, "status_changed_at"),
        GetString(r, "hints_changed_at"),
        GetString(r, "source_name"), GetString(r, "source_path"), GetString(r, "author_name"), GetString(r, "origin_changed_at"),
        GetString(r, "cabinet_sn"), GetString(r, "filename"), GetString(r, "filename_changed_at"),
        GetString(r, "restored_at"), GetString(r, "purge_after"), GetString(r, "purged_at"));

    private (int Id, string Name, int Prefix, int SortOrder, string SyncId, string UpdatedAt)? FindBySyncOrName(string table, string syncId, string nameCol, string name)
    {
        if (!string.IsNullOrEmpty(syncId))
        {
            using var r1 = ExecuteReader($"SELECT id, {nameCol}, prefix, sort_order, sync_id, updated_at FROM {table} WHERE sync_id=@sy", cmd => cmd.Parameters.AddWithValue("@sy", syncId));
            if (r1.Read()) return (r1.GetInt32(0), r1.GetString(1), r1.GetInt32(2), r1.GetInt32(3), GetString(r1, "sync_id"), GetString(r1, "updated_at"));
        }
        using var r2 = ExecuteReader($"SELECT id, {nameCol}, prefix, sort_order, sync_id, updated_at FROM {table} WHERE {nameCol}=@n", cmd => cmd.Parameters.AddWithValue("@n", name));
        return r2.Read() ? (r2.GetInt32(0), r2.GetString(1), r2.GetInt32(2), r2.GetInt32(3), GetString(r2, "sync_id"), GetString(r2, "updated_at")) : null;
    }

    private (int Id, string Name, int Prefix, string Folder, int SortOrder, string SyncId, string UpdatedAt, bool StaleForName)? FindSubtype(string syncId, int groupId, string name, string prevName = "")
    {
        if (!string.IsNullOrEmpty(syncId))
        {
            using var r1 = ExecuteReader("SELECT id, name, prefix, folder_name, sort_order, sync_id, updated_at FROM equipment_subtypes WHERE sync_id=@sy AND group_id=@g",
                cmd => { cmd.Parameters.AddWithValue("@sy", syncId); cmd.Parameters.AddWithValue("@g", groupId); });
            if (r1.Read()) return (r1.GetInt32(0), r1.GetString(1), r1.GetInt32(2), r1.GetString(3), r1.GetInt32(4), GetString(r1, "sync_id"), GetString(r1, "updated_at"), false);
        }
        using var r2 = ExecuteReader("SELECT id, name, prefix, folder_name, sort_order, sync_id, updated_at FROM equipment_subtypes WHERE group_id=@g AND name=@n",
            cmd => { cmd.Parameters.AddWithValue("@g", groupId); cmd.Parameters.AddWithValue("@n", name); });
        if (r2.Read()) return (r2.GetInt32(0), r2.GetString(1), r2.GetInt32(2), r2.GetString(3), r2.GetInt32(4), GetString(r2, "sync_id"), GetString(r2, "updated_at"), false);

        // Третья попытка — по ПРЕЖНЕМУ имени. Без неё переименование на машине, чей sync_id ещё не
        // согласован с нашим, выглядит здесь как «появился новый подтип»: старый остаётся рядом,
        // прошивки висят на нём, а поиск разъезжается. Ровно это и случилось, когда «НГР / 2.0»
        // переименовали в «КПЧ».
        //
        // Ищем в ОБЕ стороны: их prev_name против нашего имени (переименовали у них — догоняем мы),
        // и наш prev_name против их имени (переименовали у нас, а они прислали снимок постарше —
        // тогда это та же строка, а не новая).
        if (!string.IsNullOrEmpty(prevName))
        {
            using var r3 = ExecuteReader(
                "SELECT id, name, prefix, folder_name, sort_order, sync_id, updated_at FROM equipment_subtypes WHERE group_id=@g AND name=@p",
                cmd => { cmd.Parameters.AddWithValue("@g", groupId); cmd.Parameters.AddWithValue("@p", prevName); });
            if (r3.Read()) return (r3.GetInt32(0), r3.GetString(1), r3.GetInt32(2), r3.GetString(3), r3.GetInt32(4), GetString(r3, "sync_id"), GetString(r3, "updated_at"), false);
        }

        using var r4 = ExecuteReader(
            "SELECT id, name, prefix, folder_name, sort_order, sync_id, updated_at FROM equipment_subtypes WHERE group_id=@g AND prev_name<>'' AND prev_name=@n",
            cmd => { cmd.Parameters.AddWithValue("@g", groupId); cmd.Parameters.AddWithValue("@n", name); });
        // Совпало по НАШЕМУ прежнему имени: снимок приехал с машины, которая переименование ещё
        // не получила. Для имени он заведомо устаревший — отсюда StaleForName, см. место вызова.
        return r4.Read() ? (r4.GetInt32(0), r4.GetString(1), r4.GetInt32(2), r4.GetString(3), r4.GetInt32(4), GetString(r4, "sync_id"), GetString(r4, "updated_at"), true) : null;
    }

    private (int Id, string Name, int HwVersion, int SortOrder, string Description, string SyncId, string UpdatedAt)? FindModification(string syncId, int controllerId, string displayName)
    {
        if (!string.IsNullOrEmpty(syncId))
        {
            using var r1 = ExecuteReader("SELECT id, display_name, hw_version, sort_order, description, sync_id, updated_at FROM controller_modifications WHERE sync_id=@sy AND controller_id=@c",
                cmd => { cmd.Parameters.AddWithValue("@sy", syncId); cmd.Parameters.AddWithValue("@c", controllerId); });
            if (r1.Read()) return (r1.GetInt32(0), r1.GetString(1), r1.GetInt32(2), r1.GetInt32(3), r1.GetString(4), GetString(r1, "sync_id"), GetString(r1, "updated_at"));
        }
        using var r2 = ExecuteReader("SELECT id, display_name, hw_version, sort_order, description, sync_id, updated_at FROM controller_modifications WHERE controller_id=@c AND display_name=@n",
            cmd => { cmd.Parameters.AddWithValue("@c", controllerId); cmd.Parameters.AddWithValue("@n", displayName); });
        return r2.Read() ? (r2.GetInt32(0), r2.GetString(1), r2.GetInt32(2), r2.GetInt32(3), r2.GetString(4), GetString(r2, "sync_id"), GetString(r2, "updated_at")) : null;
    }

    /// <summary>Зеркалит приехавшее удаление прошивки: чистит файлы (best-effort) и ставит локальный
    /// tombstone. Выделено из блока fw_versions, потому что ровно то же самое должен делать узкий
    /// канал модерации (ApplyModerationDecisions ниже) — удаление, сделанное на машине наладчика,
    /// обязано доезжать так же, как сделанное на машине администратора.
    ///
    /// Файлы — только если они больше никому не нужны. Прошивка, привязанная к нескольким подтипам
    /// шкафов, лежит на диске ОДИН раз, а записей у неё несколько (см. FirmwareSubtypeLinkService):
    /// отвязка лишнего подтипа приезжает таким же tombstone'ом, и без этой проверки она уносила бы
    /// саму прошивку у всех. Оставшаяся неудалённой папка — это нехватка места на диске, а не
    /// нарушение целостности: источник истины «версия удалена» — сам tombstone, он и продолжает
    /// разъезжаться по машинам.</summary>
    private void MirrorFwTombstone(int id, string localDiskPath, string localHmi, string versionRaw)
    {
        if (!MirrorFirmwareFileDeletes)
        {
            TombstoneFwVersion(id);
            return;
        }

        var filesShared = IsDiskPathSharedByOtherVersions(localDiskPath, id);

        try { if (!filesShared && !string.IsNullOrEmpty(localDiskPath) && Directory.Exists(localDiskPath)) Infrastructure.FileSystemHelpers.RmtreeSafe(localDiskPath); }
        catch { /* best-effort, same as SettingsView.DeleteFirmware_Click */ }
        try
        {
            if (!filesShared && !string.IsNullOrEmpty(localHmi) && localHmi.Contains(versionRaw, StringComparison.OrdinalIgnoreCase))
            {
                if (Directory.Exists(localHmi)) Infrastructure.FileSystemHelpers.RmtreeSafe(localHmi);
                else if (File.Exists(localHmi)) File.Delete(localHmi);
            }
        }
        catch { /* best-effort */ }

        TombstoneFwVersion(id);
    }

    /// <summary>Применяет приехавшие решения модерации (см. ExportedModerationDecision). Это ОТДЕЛЬНЫЙ
    /// от fw_versions канал, и существует он ровно потому, что fw_versions в снимке — состояние базы
    /// машины-ЭКСПОРТЁРА: полный снимок выгружает только администратор, поэтому решение, принятое
    /// наладчиком у себя, до появления этой секции физически не имело пути к остальным машинам.
    ///
    /// Правила — те же, что у блока fw_versions выше, ни на йоту не шире:
    /// • локальный tombstone постоянен: приехавшее решение никогда не воскрешает удалённую строку;
    /// • приехавший tombstone зеркалится (MirrorFwTombstone) — включая уборку файлов;
    /// • released 0→1, archived 0→1, status active→иной — только вперёд, назад никогда.
    /// Из монотонности следует главное свойство: две машины, принявшие РАЗНЫЕ решения по одной
    /// версии, сходятся на объединении решений независимо от порядка обмена, а повторное применение
    /// того же снимка ничего не меняет.
    ///
    /// Прав этот канал не выдаёт: он доставляет уже принятое решение, а кто вправе его принимать,
    /// решает роль на стороне UI (страница «Модерация прошивок», см. RolesConfig.RoleAccess).
    ///
    /// Строки, для которой решение, здесь ещё нет — пропускаем: применять решение не к чему. Раньше
    /// это была настоящая дыра в доставке — прошивка, залитая на машине наладчика, к коллеге не
    /// приезжала вовсе, и решение по ней тихо утекало в никуда. Теперь узкий канал отправляет решение
    /// ВМЕСТЕ с самой строкой (ConfigSyncService.PushFirmwareAndModerationOnly), а этот метод вызван
    /// ПОСЛЕ блока fw_versions — то есть к моменту разбора решений строка в базе уже есть. Пропуск
    /// остался предохранителем на редкий случай (решение из старого снимка про версию, которой здесь
    /// не было и нет): решение всё равно ляжет в местный журнал ниже и уедет дальше.</summary>
    private void ApplyModerationDecisions(List<ExportedModerationDecision>? decisions, ImportCounts counts, bool apply,
        Dictionary<string, int> subtypeSyncToId, Dictionary<string, int> controllerSyncToId)
    {
        if (decisions is null || decisions.Count == 0) return;

        foreach (var d in decisions)
        {
            if (string.IsNullOrEmpty(d.VersionRaw)) continue;
            var subId = ResolveId("equipment_subtypes", d.SubtypeSyncId, subtypeSyncToId, "name", d.SubtypeName, d.GroupName);
            var ctrlId = ResolveId("controller_models", d.ControllerSyncId, controllerSyncToId, "name", d.ControllerName);
            if (subId is null || ctrlId is null) continue;

            (int Id, int Released, int Archived, string Status, string DeletedAt, string DiskPath, string HmiPath)? row = null;
            using (var r = ExecuteReader("""
                SELECT id, released, archived, status, deleted_at, disk_path, hmi_path
                FROM fw_versions WHERE subtype_id=@s AND controller_id=@c AND version_raw=@v
                  AND ((@sy<>'' AND sync_id=@sy) OR (@sy='' AND
                    (SELECT COUNT(*) FROM fw_versions WHERE subtype_id=@s AND controller_id=@c AND version_raw=@v)=1))
                """, cmd =>
            {
                cmd.Parameters.AddWithValue("@s", subId.Value);
                cmd.Parameters.AddWithValue("@c", ctrlId.Value);
                cmd.Parameters.AddWithValue("@v", d.VersionRaw);
                cmd.Parameters.AddWithValue("@sy", d.FwSyncId ?? "");
            }))
                if (r.Read())
                    row = (r.GetInt32(0), GetInt(r, "released"), GetInt(r, "archived"),
                        GetString(r, "status", "active"), GetString(r, "deleted_at"),
                        GetString(r, "disk_path"), GetString(r, "hmi_path"));
            if (row is null) continue;

            var (id, localReleased, localArchived, localStatusRaw, localDeletedAt, localDiskPath, localHmi) = row.Value;
            if (!string.IsNullOrEmpty(localDeletedAt)) continue;

            if (!string.IsNullOrEmpty(d.DeletedAt))
            {
                counts.ModerationApplied++;
                if (apply) MirrorFwTombstone(id, localDiskPath, localHmi, d.VersionRaw);
                continue;
            }

            var localStatus = string.IsNullOrEmpty(localStatusRaw) ? "active" : localStatusRaw;
            var incomingStatus = string.IsNullOrEmpty(d.Status) ? "active" : d.Status;
            var newReleased = localReleased != 0 || d.Released != 0 ? 1 : 0;
            var newArchived = localArchived != 0 || d.Archived != 0 ? 1 : 0;
            var newStatus = localStatus == "active" ? incomingStatus : localStatus;
            if (newReleased == localReleased && newArchived == localArchived && newStatus == localStatus) continue;

            counts.ModerationApplied++;
            if (!apply) continue;
            ExecuteNonQuery("UPDATE fw_versions SET released=@rel, archived=@arch, status=@st WHERE id=@id", cmd =>
            {
                cmd.Parameters.AddWithValue("@rel", newReleased);
                cmd.Parameters.AddWithValue("@arch", newArchived);
                cmd.Parameters.AddWithValue("@st", newStatus);
                cmd.Parameters.AddWithValue("@id", id);
            });
        }

        // Принимаем решения в СВОЙ журнал — чтобы эта машина пересылала их дальше своим собственным
        // экспортом, а не теряла в момент, когда администратор перезапишет общий конфиг целиком.
        // Делается независимо от того, нашлась ли строка: версия могла ещё не доехать сюда, а решение
        // по ней всё равно должно продолжить путь.
        if (apply) AbsorbModerationDecisions(decisions);
    }

    /// <summary>Resolves a hierarchy row's local id: prefer the sync_id map built earlier in THIS
    /// import pass (covers rows renamed earlier in the same batch), else look the row up fresh by
    /// sync_id, else fall back to name (older exports, or first contact between two independently-
    /// built databases that happen to use the same names already).</summary>
    private int? ResolveId(string table, string syncId, Dictionary<string, int> syncMap, string nameCol, string name, string? groupName = null)
    {
        if (!string.IsNullOrEmpty(syncId) && syncMap.TryGetValue(syncId, out var mapped)) return mapped;
        if (!string.IsNullOrEmpty(syncId))
        {
            var byId = ExecuteScalar($"SELECT id FROM {table} WHERE sync_id=@sy", cmd => cmd.Parameters.AddWithValue("@sy", syncId));
            if (byId is long l) return (int)l;
        }
        if (table == "equipment_subtypes" && groupName is not null)
        {
            var byName = ExecuteScalar("""
                SELECT es.id FROM equipment_subtypes es JOIN equipment_groups eg ON es.group_id = eg.id
                WHERE eg.name=@g AND es.name=@n
                """, cmd => { cmd.Parameters.AddWithValue("@g", groupName); cmd.Parameters.AddWithValue("@n", name); });
            return byName is long l2 ? (int)l2 : null;
        }
        var byName2 = ExecuteScalar($"SELECT id FROM {table} WHERE {nameCol}=@n", cmd => cmd.Parameters.AddWithValue("@n", name));
        return byName2 is long l3 ? (int)l3 : null;
    }

    /// <summary>Replace old_root prefix with new_root in fw_versions/param_files path columns
    /// (normalizes separators so mixed forward/backward slashes still match).</summary>
    public void RemapFwPaths(string oldRoot, string newRoot) => RemapPathPrefix(oldRoot, newRoot);

    /// <summary>Same prefix-replace as RemapFwPaths but for an arbitrary path segment — used after
    /// renaming an equipment group/subtype's disk folder (see SettingsView RenameGroup/RenameSubtype),
    /// where only the group/subtype segment of the path changes, not the whole root. Returns how many
    /// rows were touched, so the caller can report it.</summary>
    /// <summary>Переписывает в путях один сегмент — папку подтипа внутри его группы:
    /// <c>…\ПО\НГР.0\…</c> → <c>…\ПО\НГР\КПЧ\…</c>. Именно сегмент, а не начало пути:
    /// корень у машин разный (у кого буква диска, у кого сетевой адрес), и склеивать полный путь
    /// здесь было бы неверно — см. FirmwarePathLocalizer.
    ///
    /// Нужно на ПРИЁМЕ переименования: у себя переименовывающая машина пути уже переписала
    /// (HierarchyService.RenameSubtypeFolder), а к остальным доезжает только новое имя подтипа —
    /// и их прошивки продолжают указывать на папку, которой на диске больше нет.</summary>
    public int RemapSubtypeSegment(string groupName, string oldSubtypeName, string newSubtypeName)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(oldSubtypeName)
            || oldSubtypeName == newSubtypeName) return 0;

        // Оба разделителя: пути в базе могли прийти с машины, писавшей их по-своему.
        var changed = 0;
        foreach (var sep in new[] { '\\', '/' })
        {
            var from = $"{sep}{groupName}{sep}{oldSubtypeName}{sep}";
            var to = $"{sep}{groupName}{sep}{newSubtypeName}{sep}";
            changed += ReplaceInPathColumns(from, to);

            // Хвост пути без завершающего разделителя — сама папка подтипа как конечная точка.
            var fromEnd = $"{sep}{groupName}{sep}{oldSubtypeName}";
            var toEnd = $"{sep}{groupName}{sep}{newSubtypeName}";
            changed += ReplaceInPathColumnsSuffix(fromEnd, toEnd);
        }
        return changed;
    }

    private int ReplaceInPathColumns(string from, string to)
    {
        var n = 0;
        foreach (var (table, col) in PathColumns)
            n += ExecuteNonQuery($"UPDATE {table} SET {col} = REPLACE({col}, @f, @t) WHERE {col} LIKE @like",
                cmd =>
                {
                    cmd.Parameters.AddWithValue("@f", from);
                    cmd.Parameters.AddWithValue("@t", to);
                    cmd.Parameters.AddWithValue("@like", "%" + from + "%");
                });
        return n;
    }

    private int ReplaceInPathColumnsSuffix(string from, string to)
    {
        var n = 0;
        foreach (var (table, col) in PathColumns)
            n += ExecuteNonQuery($"UPDATE {table} SET {col} = SUBSTR({col}, 1, LENGTH({col}) - LENGTH(@f)) || @t WHERE {col} LIKE @like",
                cmd =>
                {
                    cmd.Parameters.AddWithValue("@f", from);
                    cmd.Parameters.AddWithValue("@t", to);
                    cmd.Parameters.AddWithValue("@like", "%" + from);
                });
        return n;
    }

    /// <summary>Все колонки, где лежат пути к файлам на общем диске. Держим списком в одном месте:
    /// забыть колонку здесь значит оставить часть записей указывать в старую папку.</summary>
    private static readonly (string Table, string Column)[] PathColumns =
    {
        ("fw_versions", "disk_path"), ("fw_versions", "io_map_path"), ("fw_versions", "instructions_path"),
        ("fw_versions", "hmi_path"), ("fw_versions", "modbus_map_path"),
        ("param_files", "disk_path"),
    };

    /// <summary>Сколько записей указывает внутрь этой папки — по тем же колонкам, что переписывает
    /// <see cref="RemapPathPrefix"/>. Нужно консольной утилите переезда, чтобы показать объём работы
    /// ДО правки и проверить, что после неё под старым корнем не осталось ничего.</summary>
    public int CountFwPathsUnder(string prefix)
    {
        var norm = Path.TrimEndingDirectorySeparator(prefix);
        if (string.IsNullOrEmpty(norm)) return 0;
        var count = 0;
        foreach (var (table, column) in PathColumns)
        {
            using var reader = ExecuteReader($"SELECT {column} FROM {table} WHERE {column} <> ''");
            while (reader.Read())
            {
                var value = reader.IsDBNull(0) ? "" : reader.GetString(0);
                if (value.StartsWith(norm, StringComparison.OrdinalIgnoreCase)) count++;
            }
        }
        return count;
    }

    /// <summary>Все сохранённые пути по тем же колонкам — для досмотра после переезда дерева:
    /// запись может указывать в существующий корень и при этом в папку, которой в новом дереве нет.
    /// Пустые значения пропускаем: «документа нет» — это не потерянный путь.</summary>
    public IEnumerable<(string Table, string Column, string Value)> EnumerateStoredPaths()
    {
        foreach (var (table, column) in PathColumns)
        {
            var values = new List<string>();
            using (var reader = ExecuteReader($"SELECT {column} FROM {table} WHERE {column} <> ''"))
                while (reader.Read())
                    if (!reader.IsDBNull(0)) values.Add(reader.GetString(0));
            foreach (var value in values)
                if (!string.IsNullOrWhiteSpace(value)) yield return (table, column, value);
        }
    }

    public int RemapPathPrefix(string oldPrefix, string newPrefix)
    {
        var oldNorm = Path.TrimEndingDirectorySeparator(oldPrefix);
        var newNorm = Path.TrimEndingDirectorySeparator(newPrefix);
        if (string.IsNullOrEmpty(oldNorm) || oldNorm == newNorm) return 0;

        // У корня диска (Z:\) TrimEndingDirectorySeparator оставляет разделитель.
        // Двойной слеш при проверке префикса терял все карты ВВ с подключённых дисков.
        var prefix = Path.EndsInDirectorySeparator(oldNorm) ? oldNorm : oldNorm + Path.DirectorySeparatorChar;
        (string Value, bool Changed) Remap(string val)
        {
            if (string.IsNullOrEmpty(val)) return (val, false);
            var norm = Path.GetFullPath(val);
            if (string.Equals(norm, oldNorm, StringComparison.OrdinalIgnoreCase))
                return (newNorm, true);
            if (norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return (Path.Join(newNorm, norm[prefix.Length..]), true);
            return (val, false);
        }

        var changedCount = 0;

        var fwRows = new List<(int Id, string DiskPath, string IoMapPath, string InstructionsPath, string HmiPath, string ModbusMapPath)>();
        using (var r = ExecuteReader("SELECT id, disk_path, io_map_path, instructions_path, hmi_path, modbus_map_path FROM fw_versions"))
            while (r.Read())
                fwRows.Add((r.GetInt32(0), GetString(r, "disk_path"), GetString(r, "io_map_path"), GetString(r, "instructions_path"),
                    GetString(r, "hmi_path"), GetString(r, "modbus_map_path")));

        foreach (var row in fwRows)
        {
            var (disk, c1) = Remap(row.DiskPath);
            var (io, c2) = Remap(row.IoMapPath);
            var (instr, c3) = Remap(row.InstructionsPath);
            var (hmi, c4) = Remap(row.HmiPath);
            var (modbus, c5) = Remap(row.ModbusMapPath);
            if (!c1 && !c2 && !c3 && !c4 && !c5) continue;
            ExecuteNonQuery("""
                UPDATE fw_versions SET disk_path=@d, io_map_path=@io, instructions_path=@instr,
                    hmi_path=@hmi, modbus_map_path=@mb WHERE id=@id
                """, cmd =>
            {
                cmd.Parameters.AddWithValue("@d", disk);
                cmd.Parameters.AddWithValue("@io", io);
                cmd.Parameters.AddWithValue("@instr", instr);
                cmd.Parameters.AddWithValue("@hmi", hmi);
                cmd.Parameters.AddWithValue("@mb", modbus);
                cmd.Parameters.AddWithValue("@id", row.Id);
            });
            changedCount++;
        }

        var pfRows = new List<(int Id, string DiskPath)>();
        using (var r = ExecuteReader("SELECT id, disk_path FROM param_files"))
            while (r.Read())
                pfRows.Add((r.GetInt32(0), GetString(r, "disk_path")));

        foreach (var row in pfRows)
        {
            var (disk, changed) = Remap(row.DiskPath);
            if (!changed) continue;
            ExecuteNonQuery("UPDATE param_files SET disk_path=@d WHERE id=@id", cmd =>
            {
                cmd.Parameters.AddWithValue("@d", disk);
                cmd.Parameters.AddWithValue("@id", row.Id);
            });
            changedCount++;
        }

        // Таблицы параметров привязаны к файлу параметров ПАПКОЙ И ИМЕНЕМ, и папка та же самая, что
        // у param_files выше. Не переставь её — и документ, приехавший с машины с другой буквой
        // диска, перестал бы находиться по своему файлу вовсе (отбор идёт сравнением путей, см.
        // GetParamTablesForFile), то есть таблица просто исчезла бы с глаз.
        var paramTableRows = new List<(int Id, string DiskPath)>();
        using (var r = ExecuteReader("SELECT id, disk_path FROM param_tables"))
            while (r.Read())
                paramTableRows.Add((r.GetInt32(0), GetString(r, "disk_path")));

        foreach (var row in paramTableRows)
        {
            var (disk, changed) = Remap(row.DiskPath);
            if (!changed) continue;
            ExecuteNonQuery("UPDATE param_tables SET disk_path=@d WHERE id=@id", cmd =>
            {
                cmd.Parameters.AddWithValue("@d", disk);
                cmd.Parameters.AddWithValue("@id", row.Id);
            });
            changedCount++;
        }

        // Доп. материалы лежат в папке версии (или в общей папке контроллера у неперестроенной) —
        // тот же корень и то же дерево, что у самой прошивки, поэтому их путь задевает и смена корня,
        // и переименование папки типа/подтипа. Без этого доп. материал, приехавший с машины с другой
        // буквой диска, не открывался бы (см. FirmwarePathLocalizer — он спасает при открытии, но
        // хранить в базе заведомо чужой путь после переименования незачем).
        var attachmentRows = new List<(int Id, string DiskPath)>();
        using (var r = ExecuteReader("SELECT id, disk_path FROM fw_attachments"))
            while (r.Read())
                attachmentRows.Add((r.GetInt32(0), GetString(r, "disk_path")));

        foreach (var row in attachmentRows)
        {
            var (disk, changed) = Remap(row.DiskPath);
            if (!changed) continue;
            ExecuteNonQuery("UPDATE fw_attachments SET disk_path=@d WHERE id=@id", cmd =>
            {
                cmd.Parameters.AddWithValue("@d", disk);
                cmd.Parameters.AddWithValue("@id", row.Id);
            });
            changedCount++;
        }

        // Паспорта лежат в дереве ПО (ПО\<тип>[\<подтип>]\Паспорт\<название>), поэтому их путь
        // задевает и смена корня, и переименование папки типа/подтипа — ровно как у прошивок выше.
        var passportRows = new List<(int Id, string DiskPath)>();
        using (var r = ExecuteReader("SELECT id, disk_path FROM passports"))
            while (r.Read())
                passportRows.Add((r.GetInt32(0), GetString(r, "disk_path")));

        foreach (var row in passportRows)
        {
            var (disk, changed) = Remap(row.DiskPath);
            if (!changed) continue;
            ExecuteNonQuery("UPDATE passports SET disk_path=@d WHERE id=@id", cmd =>
            {
                cmd.Parameters.AddWithValue("@d", disk);
                cmd.Parameters.AddWithValue("@id", row.Id);
            });
            changedCount++;
        }

        return changedCount;
    }
}
