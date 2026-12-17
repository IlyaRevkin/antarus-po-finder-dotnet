using System.Collections.Generic;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Data;

public partial class Database
{
    // ── Equipment Groups ─────────────────────────────────────────────────────

    public List<EquipmentGroup> GetAllEquipmentGroups()
    {
        var result = new List<EquipmentGroup>();
        using var reader = ExecuteReader("SELECT * FROM equipment_groups ORDER BY sort_order, name");
        while (reader.Read())
        {
            result.Add(new EquipmentGroup
            {
                Id = GetInt(reader, "id"),
                Name = GetString(reader, "name"),
                Prefix = GetInt(reader, "prefix"),
                SortOrder = GetInt(reader, "sort_order"),
                SyncId = GetString(reader, "sync_id"),
                UpdatedAt = GetString(reader, "updated_at"),
            });
        }
        return result;
    }

    public int UpsertEquipmentGroup(EquipmentGroup g)
    {
        ExecuteNonQuery(
            "INSERT INTO equipment_groups(name,prefix,sort_order,sync_id,updated_at) VALUES(@n,@p,@s,@sy,@u) " +
            "ON CONFLICT(name) DO UPDATE SET prefix=excluded.prefix, sort_order=excluded.sort_order, updated_at=excluded.updated_at",
            cmd =>
            {
                cmd.Parameters.AddWithValue("@n", g.Name);
                cmd.Parameters.AddWithValue("@p", g.Prefix);
                cmd.Parameters.AddWithValue("@s", g.SortOrder);
                cmd.Parameters.AddWithValue("@sy", Guid.NewGuid().ToString());
                cmd.Parameters.AddWithValue("@u", NowIso());
            });
        var id = ExecuteScalar("SELECT id FROM equipment_groups WHERE name=@n",
            cmd => cmd.Parameters.AddWithValue("@n", g.Name));
        MarkSeedValue(SeedGroup, "", g.Name, deleted: false);
        return id is long l ? (int)l : -1;
    }

    /// <summary>Prefix feeds directly into the firmware version number (eq_prefix — see
    /// FwVersionNumber), so two groups sharing one would produce colliding/ambiguous version
    /// numbers. excludeGroupId lets an edit check against everyone else without tripping on itself.</summary>
    public bool GroupPrefixTaken(int prefix, int? excludeGroupId = null)
    {
        var sql = "SELECT COUNT(*) FROM equipment_groups WHERE prefix=@p" + (excludeGroupId.HasValue ? " AND id<>@id" : "");
        var count = ExecuteScalar(sql, cmd =>
        {
            cmd.Parameters.AddWithValue("@p", prefix);
            if (excludeGroupId.HasValue) cmd.Parameters.AddWithValue("@id", excludeGroupId.Value);
        });
        return count is long l && l > 0;
    }

    /// <summary>Direct UPDATE by id, unlike UpsertEquipmentGroup which conflicts on the (unique)
    /// name column — calling Upsert with a changed name would INSERT a second row instead of
    /// renaming the existing one.</summary>
    public void RenameEquipmentGroup(int id, string newName) =>
        ExecuteNonQuery("UPDATE equipment_groups SET name=@n, updated_at=@u WHERE id=@id", cmd =>
        {
            cmd.Parameters.AddWithValue("@n", newName);
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@u", NowIso());
        });

    /// <summary>Занято ли имя типа оборудования.
    ///
    /// ⚠️ Сравнение в .NET, а не COLLATE NOCASE: имена здесь кириллические, а NOCASE у SQLite
    /// сворачивает только латиницу. С ним «ПИ» и «пи» считались свободными друг от друга, и
    /// заводились два типа, неразличимых для остального кода — он-то сравнивает через
    /// OrdinalIgnoreCase. Дальше словарь имён падал на дубликате либо молча терял один из типов.</summary>
    public bool GroupNameTaken(string name, int? excludeGroupId = null)
    {
        name = (name ?? "").Trim();
        using var reader = ExecuteReader("SELECT id, name FROM equipment_groups");
        while (reader.Read())
        {
            if (excludeGroupId.HasValue && reader.GetInt32(0) == excludeGroupId.Value) continue;
            if (string.Equals(reader.GetString(1).Trim(), name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public void DeleteEquipmentGroup(int groupId)
    {
        var groupName = GroupLabel(groupId);
        MarkSeedValue(SeedGroup, "", groupName, deleted: true);
        foreach (var subtype in GetSubtypesForGroup(groupId))
            MarkSeedValue(SeedSubtype, groupName, subtype.Name, deleted: true);
        // Надгробия и на сам тип, и на каждый его подтип: подтипы уходят вместе с типом (ON DELETE
        // CASCADE), и без своих надгробий они вернулись бы по отдельности, как только тип заведут
        // заново или пришлют с другой машины.
        MarkHierarchyDeleted(TombstoneGroup, GroupSyncId(groupId), GroupLabel(groupId));

        var subtypeIds = QueryIntsParam("SELECT id FROM equipment_subtypes WHERE group_id=@g", "@g", groupId);
        foreach (var id in subtypeIds)
            MarkHierarchyDeleted(TombstoneSubtype, SubtypeSyncId(id), SubtypeLabel(id));

        if (subtypeIds.Count > 0)
        {
            var ph = IntParamPlaceholders(subtypeIds);
            ExecWithIntParams($"DELETE FROM fw_versions WHERE subtype_id IN ({ph})", subtypeIds);
            ExecWithIntParams($"DELETE FROM param_files WHERE subtype_id IN ({ph})", subtypeIds);
        }
        ExecuteNonQuery("DELETE FROM equipment_groups WHERE id=@g", cmd => cmd.Parameters.AddWithValue("@g", groupId));
    }

    // ── Equipment SubTypes ────────────────────────────────────────────────────

    public List<EquipmentSubType> GetAllEquipmentSubtypes()
    {
        var result = new List<EquipmentSubType>();
        using var reader = ExecuteReader("SELECT * FROM equipment_subtypes ORDER BY group_id, sort_order, name");
        while (reader.Read())
            result.Add(ReadSubType(reader));
        return result;
    }

    public List<EquipmentSubType> GetSubtypesForGroup(int groupId)
    {
        var result = new List<EquipmentSubType>();
        using var reader = ExecuteReader("SELECT * FROM equipment_subtypes WHERE group_id=@g ORDER BY sort_order, name",
            cmd => cmd.Parameters.AddWithValue("@g", groupId));
        while (reader.Read())
            result.Add(ReadSubType(reader));
        return result;
    }

    private static EquipmentSubType ReadSubType(Microsoft.Data.Sqlite.SqliteDataReader r) => new()
    {
        Id = GetInt(r, "id"),
        GroupId = GetInt(r, "group_id"),
        Name = GetString(r, "name"),
        Prefix = GetInt(r, "prefix"),
        FolderName = GetString(r, "folder_name"),
        SortOrder = GetInt(r, "sort_order"),
        SyncId = GetString(r, "sync_id"),
        UpdatedAt = GetString(r, "updated_at"),
        NoInstruction = GetInt(r, "no_instruction") == 1,
        Hidden = GetInt(r, "hidden") == 1,
    };

    /// <summary>Отметить подтип как шкаф, на который инструкции не будет вовсе
    /// (<see cref="AntarusPoFinder.Core.Domain.EquipmentSubType.NoInstruction"/>). updated_at трогается, как и при
    /// любой другой правке справочника: без этого синхронизация сочла бы запись нетронутой и
    /// переехала её чужим значением.</summary>
    public void SetSubtypeNoInstruction(int subtypeId, bool value) =>
        ExecuteNonQuery("UPDATE equipment_subtypes SET no_instruction=@v, updated_at=@u WHERE id=@id", cmd =>
        {
            cmd.Parameters.AddWithValue("@v", value ? 1 : 0);
            cmd.Parameters.AddWithValue("@u", NowIso());
            cmd.Parameters.AddWithValue("@id", subtypeId);
        });

    /// <summary>На этот подтип инструкции не будет. Ответ на один id — его спрашивают по карточке
    /// версии, то есть по одной штуке, а не списком.</summary>
    public bool SubtypeHasNoInstruction(int subtypeId) =>
        ExecuteScalar("SELECT no_instruction FROM equipment_subtypes WHERE id=@id",
            cmd => cmd.Parameters.AddWithValue("@id", subtypeId)) is long l && l == 1;

    public void SetSubtypeHidden(int subtypeId, bool value) =>
        ExecuteNonQuery("UPDATE equipment_subtypes SET hidden=@v, updated_at=@u WHERE id=@id", cmd =>
        {
            cmd.Parameters.AddWithValue("@v", value ? 1 : 0);
            cmd.Parameters.AddWithValue("@u", NowIso());
            cmd.Parameters.AddWithValue("@id", subtypeId);
        });

    private bool SubtypeIsHidden(int subtypeId) =>
        ExecuteScalar("SELECT hidden FROM equipment_subtypes WHERE id=@id",
            cmd => cmd.Parameters.AddWithValue("@id", subtypeId)) is long l && l == 1;

    public int UpsertEquipmentSubtype(EquipmentSubType s)
    {
        ExecuteNonQuery(
            "INSERT INTO equipment_subtypes(group_id,name,prefix,folder_name,sort_order,sync_id,updated_at,hidden) VALUES(@g,@n,@p,@f,@s,@sy,@u,@h) " +
            "ON CONFLICT(group_id,name) DO UPDATE SET prefix=excluded.prefix, folder_name=excluded.folder_name, sort_order=excluded.sort_order, updated_at=excluded.updated_at",
            cmd =>
            {
                cmd.Parameters.AddWithValue("@g", s.GroupId);
                cmd.Parameters.AddWithValue("@n", s.Name);
                cmd.Parameters.AddWithValue("@p", s.Prefix);
                cmd.Parameters.AddWithValue("@f", s.FolderName);
                cmd.Parameters.AddWithValue("@h", s.Hidden ? 1 : 0);
                cmd.Parameters.AddWithValue("@s", s.SortOrder);
                cmd.Parameters.AddWithValue("@sy", Guid.NewGuid().ToString());
                cmd.Parameters.AddWithValue("@u", NowIso());
            });
        var id = ExecuteScalar("SELECT id FROM equipment_subtypes WHERE group_id=@g AND name=@n", cmd =>
        {
            cmd.Parameters.AddWithValue("@g", s.GroupId);
            cmd.Parameters.AddWithValue("@n", s.Name);
        });
        MarkSeedValue(SeedSubtype, GroupLabel(s.GroupId), s.Name, deleted: false);
        return id is long l ? (int)l : -1;
    }

    /// <summary>Same collision reasoning as GroupPrefixTaken, but scoped to one group: sub_prefix
    /// only needs to be unique among the subtypes of the same group, since eq_prefix already
    /// separates the version numbering of different groups.</summary>
    public bool SubtypePrefixTakenInGroup(int groupId, int prefix, int? excludeSubtypeId = null)
    {
        var sql = "SELECT COUNT(*) FROM equipment_subtypes WHERE group_id=@g AND prefix=@p" + (excludeSubtypeId.HasValue ? " AND id<>@id" : "");
        var count = ExecuteScalar(sql, cmd =>
        {
            cmd.Parameters.AddWithValue("@g", groupId);
            cmd.Parameters.AddWithValue("@p", prefix);
            if (excludeSubtypeId.HasValue) cmd.Parameters.AddWithValue("@id", excludeSubtypeId.Value);
        });
        return count is long l && l > 0;
    }

    /// <summary>Direct UPDATE by id, unlike UpsertEquipmentSubtype which conflicts on the (unique)
    /// (group_id,name) pair — calling Upsert with a changed name would INSERT a second row instead
    /// of renaming the existing one. FolderName is a legacy display field mirroring Name (see
    /// AddSubtype_Click) — kept in sync here purely for cosmetic consistency; nothing reads it to
    /// build the actual on-disk path, that's always live off Name (see HierarchyService).</summary>
    public void RenameEquipmentSubtype(int id, string newName, string newFolderName) =>
        // prev_name запоминает имя ДО правки — по нему переименование опознается на машине, где
        // sync_id этого подтипа ещё не согласован с нашим. Раньше там искали по новому имени, не
        // находили и заводили второй подтип: у коллег оставался старый рядом с новым, прошивки
        // висели на старом, поиск разъезжался.
        //
        // Пишем только при РЕАЛЬНОЙ смене имени: иначе правка одного лишь префикса затирала бы
        // прежнее имя своим же текущим, и подсказка для приёмника пропадала бы впустую.
        ExecuteNonQuery("""
            UPDATE equipment_subtypes
               SET prev_name = CASE WHEN name <> @n THEN name ELSE prev_name END,
                   name=@n, folder_name=@f, updated_at=@u
             WHERE id=@id
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@n", newName);
            cmd.Parameters.AddWithValue("@f", newFolderName);
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@u", NowIso());
        });

    /// <summary>Занято ли имя подтипа внутри типа. Регистр сворачивается в .NET по той же причине,
    /// что и у GroupNameTaken выше: COLLATE NOCASE кириллицу не сворачивает.</summary>
    public bool SubtypeNameTakenInGroup(int groupId, string name, int? excludeSubtypeId = null)
    {
        name = (name ?? "").Trim();
        using var reader = ExecuteReader("SELECT id, name FROM equipment_subtypes WHERE group_id=@g",
            cmd => cmd.Parameters.AddWithValue("@g", groupId));
        while (reader.Read())
        {
            if (excludeSubtypeId.HasValue && reader.GetInt32(0) == excludeSubtypeId.Value) continue;
            if (string.Equals(reader.GetString(1).Trim(), name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>Number of subtype rows a group currently has — used to block deleting the last one
    /// (a group must never end up with zero subtypes; see Database.EnsureEveryGroupHasSubtype).</summary>
    public int CountSubtypesForGroup(int groupId) =>
        ExecuteScalar("SELECT COUNT(*) FROM equipment_subtypes WHERE group_id=@g", cmd => cmd.Parameters.AddWithValue("@g", groupId)) is long l ? (int)l : 0;

    public void DeleteEquipmentSubtype(int subtypeId)
    {
        var subtype = GetAllEquipmentSubtypes().Find(s => s.Id == subtypeId);
        if (subtype is not null)
            MarkSeedValue(SeedSubtype, GroupLabel(subtype.GroupId), subtype.Name, deleted: true);
        // НАДГРОБИЕ — ДО удаления: после него sync_id уже негде взять, а без него факт удаления не
        // доедет до других машин и подтип вернётся с первым же чужим конфигом (см.
        // Database.HierarchyTombstones — там разобрано, как именно он возвращался).
        MarkHierarchyDeleted(TombstoneSubtype, SubtypeSyncId(subtypeId), SubtypeLabel(subtypeId));

        ExecuteNonQuery("DELETE FROM fw_versions WHERE subtype_id=@s", cmd => cmd.Parameters.AddWithValue("@s", subtypeId));
        ExecuteNonQuery("DELETE FROM param_files WHERE subtype_id=@s", cmd => cmd.Parameters.AddWithValue("@s", subtypeId));
        ExecuteNonQuery("DELETE FROM equipment_subtypes WHERE id=@s", cmd => cmd.Parameters.AddWithValue("@s", subtypeId));
    }

    private string? SubtypeSyncId(int subtypeId) =>
        ExecuteScalar("SELECT sync_id FROM equipment_subtypes WHERE id=@s",
            cmd => cmd.Parameters.AddWithValue("@s", subtypeId)) as string;

    /// <summary>Подпись для надгробия — «НГР / 2.0». Нужна только людям: в отчёте обмена и в журнале
    /// должно быть видно, ЧТО именно не стали заводить обратно, а не голый идентификатор.</summary>
    private string SubtypeLabel(int subtypeId) =>
        ExecuteScalar("""
            SELECT eg.name || ' / ' || es.name
            FROM equipment_subtypes es JOIN equipment_groups eg ON eg.id = es.group_id
            WHERE es.id=@s
            """, cmd => cmd.Parameters.AddWithValue("@s", subtypeId)) as string ?? "";

    private string? GroupSyncId(int groupId) =>
        ExecuteScalar("SELECT sync_id FROM equipment_groups WHERE id=@g",
            cmd => cmd.Parameters.AddWithValue("@g", groupId)) as string;

    private string GroupLabel(int groupId) =>
        ExecuteScalar("SELECT name FROM equipment_groups WHERE id=@g",
            cmd => cmd.Parameters.AddWithValue("@g", groupId)) as string ?? "";

    // ── Controller Models ─────────────────────────────────────────────────────

    public List<ControllerModel> GetAllControllerModels()
    {
        var result = new List<ControllerModel>();
        using var reader = ExecuteReader("SELECT * FROM controller_models ORDER BY sort_order, name");
        while (reader.Read())
        {
            result.Add(new ControllerModel
            {
                Id = GetInt(reader, "id"),
                Name = GetString(reader, "name"),
                Prefix = GetInt(reader, "prefix"),
                SortOrder = GetInt(reader, "sort_order"),
                SyncId = GetString(reader, "sync_id"),
                UpdatedAt = GetString(reader, "updated_at"),
            });
        }
        return result;
    }

    public int UpsertControllerModel(ControllerModel c)
    {
        ExecuteNonQuery(
            "INSERT INTO controller_models(name,prefix,sort_order,sync_id,updated_at) VALUES(@n,@p,@s,@sy,@u) " +
            "ON CONFLICT(name) DO UPDATE SET prefix=excluded.prefix, sort_order=excluded.sort_order, updated_at=excluded.updated_at",
            cmd =>
            {
                cmd.Parameters.AddWithValue("@n", c.Name);
                cmd.Parameters.AddWithValue("@p", c.Prefix);
                cmd.Parameters.AddWithValue("@s", c.SortOrder);
                cmd.Parameters.AddWithValue("@sy", Guid.NewGuid().ToString());
                cmd.Parameters.AddWithValue("@u", NowIso());
            });
        var id = ExecuteScalar("SELECT id FROM controller_models WHERE name=@n", cmd => cmd.Parameters.AddWithValue("@n", c.Name));
        MarkSeedValue(SeedController, "", c.Name, deleted: false);
        return id is long l ? (int)l : -1;
    }

    public void DeleteControllerModel(int ctrlId)
    {
        var controllerName = ControllerName(ctrlId);
        MarkSeedValue(SeedController, "", controllerName, deleted: true);
        foreach (var modification in GetModificationsForController(ctrlId))
            MarkSeedValue(SeedModification, controllerName, modification.DisplayName, deleted: true);
        ExecuteNonQuery("DELETE FROM fw_versions WHERE controller_id=@c", cmd => cmd.Parameters.AddWithValue("@c", ctrlId));
        ExecuteNonQuery("DELETE FROM controller_models WHERE id=@c", cmd => cmd.Parameters.AddWithValue("@c", ctrlId));
    }

    // ── Controller Modifications ─────────────────────────────────────────────

    public List<ControllerModification> GetAllModifications()
    {
        var result = new List<ControllerModification>();
        using var reader = ExecuteReader("""
            SELECT cm_mod.*, cm.name AS controller_name
            FROM controller_modifications cm_mod
            JOIN controller_models cm ON cm_mod.controller_id = cm.id
            ORDER BY cm.sort_order, cm_mod.sort_order, cm_mod.display_name
            """);
        while (reader.Read())
            result.Add(ReadModification(reader, includeControllerName: true));
        return result;
    }

    public List<ControllerModification> GetModificationsForController(int controllerId)
    {
        var result = new List<ControllerModification>();
        using var reader = ExecuteReader(
            "SELECT * FROM controller_modifications WHERE controller_id=@c ORDER BY sort_order, display_name",
            cmd => cmd.Parameters.AddWithValue("@c", controllerId));
        while (reader.Read())
            result.Add(ReadModification(reader, includeControllerName: false));
        return result;
    }

    private static ControllerModification ReadModification(Microsoft.Data.Sqlite.SqliteDataReader r, bool includeControllerName) => new()
    {
        Id = GetInt(r, "id"),
        ControllerId = GetInt(r, "controller_id"),
        DisplayName = GetString(r, "display_name"),
        HwVersion = GetInt(r, "hw_version"),
        SortOrder = GetInt(r, "sort_order"),
        Description = GetString(r, "description"),
        SyncId = GetString(r, "sync_id"),
        UpdatedAt = GetString(r, "updated_at"),
        ControllerName = includeControllerName ? GetString(r, "controller_name") : "",
    };

    public int AddControllerModification(int controllerId, string displayName, int hwVersion, string description = "")
    {
        ExecuteNonQuery(
            "INSERT INTO controller_modifications (controller_id, display_name, hw_version, description, sync_id, updated_at) VALUES (@c,@d,@h,@desc,@sy,@u)",
            cmd =>
            {
                cmd.Parameters.AddWithValue("@c", controllerId);
                cmd.Parameters.AddWithValue("@d", displayName);
                cmd.Parameters.AddWithValue("@h", hwVersion);
                cmd.Parameters.AddWithValue("@desc", description);
                cmd.Parameters.AddWithValue("@sy", Guid.NewGuid().ToString());
                cmd.Parameters.AddWithValue("@u", NowIso());
            });
        var id = ExecuteScalar("SELECT last_insert_rowid()");
        MarkSeedValue(SeedModification, ControllerName(controllerId), displayName, deleted: false);
        return id is long l ? (int)l : -1;
    }

    /// <summary>Правит существующую модификацию (двойной клик по строке в Настройки → Иерархия):
    /// тип-контроллер, название, hw_version и описание. controller_id тоже правится — оператор может
    /// перенести ошибочно заведённую модификацию к другому типу. updated_at бампается ради синка.
    /// Смена hw_version уже загруженных прошивок этой модификации выполняется ОТДЕЛЬНО
    /// (HierarchyService.RewriteControllerHwVersion) — здесь меняется только справочная запись.</summary>
    public void UpdateControllerModification(int modId, int controllerId, string displayName, int hwVersion, string description) =>
        ExecuteNonQuery(
            "UPDATE controller_modifications SET controller_id=@c, display_name=@d, hw_version=@h, description=@desc, updated_at=@u WHERE id=@m",
            cmd =>
            {
                cmd.Parameters.AddWithValue("@c", controllerId);
                cmd.Parameters.AddWithValue("@d", displayName);
                cmd.Parameters.AddWithValue("@h", hwVersion);
                cmd.Parameters.AddWithValue("@desc", description);
                cmd.Parameters.AddWithValue("@u", NowIso());
                cmd.Parameters.AddWithValue("@m", modId);
            });

    /// <summary>Переименовывает тип контроллера по id (двойной клик по строке-контроллеру без
    /// модификаций). UpsertControllerModel матчит по имени и для переименования не годится.</summary>
    public void UpdateControllerModelName(int id, string newName) =>
        ExecuteNonQuery("UPDATE controller_models SET name=@n, updated_at=@u WHERE id=@id",
            cmd =>
            {
                cmd.Parameters.AddWithValue("@n", newName);
                cmd.Parameters.AddWithValue("@u", NowIso());
                cmd.Parameters.AddWithValue("@id", id);
            });

    public void DeleteControllerModification(int modId)
    {
        var modification = GetAllModifications().Find(m => m.Id == modId);
        if (modification is not null)
            MarkSeedValue(SeedModification, modification.ControllerName, modification.DisplayName, deleted: true);
        ExecuteNonQuery("DELETE FROM controller_modifications WHERE id=@m", cmd => cmd.Parameters.AddWithValue("@m", modId));
    }

    private List<int> QueryIntsParam(string sql, string paramName, int value)
    {
        var result = new List<int>();
        using var reader = ExecuteReader(sql, cmd => cmd.Parameters.AddWithValue(paramName, value));
        while (reader.Read())
            result.Add(reader.GetInt32(0));
        return result;
    }
}
