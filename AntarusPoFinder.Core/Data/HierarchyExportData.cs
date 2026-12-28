using System.Text.Json.Serialization;

namespace AntarusPoFinder.Core.Data;

public class ExportedGroup
{
    [JsonPropertyName("sync_id")] public string SyncId { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("prefix")] public int Prefix { get; set; }
    [JsonPropertyName("sort_order")] public int SortOrder { get; set; }
    // Missing (older export) deserializes to "" — treated as "no edit history known" by the conflict
    // detector, which falls back to the pre-conflict-detection behavior for that row. See
    // Database.ConflictResolution.ClassifyHierarchyChange.
    [JsonPropertyName("updated_at")] public string UpdatedAt { get; set; } = "";
}

public class ExportedSubType
{
    [JsonPropertyName("sync_id")] public string SyncId { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("prefix")] public int Prefix { get; set; }
    [JsonPropertyName("folder_name")] public string FolderName { get; set; } = "";
    [JsonPropertyName("sort_order")] public int SortOrder { get; set; }
    [JsonPropertyName("group_sync_id")] public string GroupSyncId { get; set; } = "";
    [JsonPropertyName("group_name")] public string GroupName { get; set; } = "";
    [JsonPropertyName("updated_at")] public string UpdatedAt { get; set; } = "";

    /// <summary>Имя, которое подтип носил ДО переименования. Нужно приёмнику, у которого sync_id
    /// этого подтипа ещё не согласован с отправителем: по НОВОМУ имени он подтип не найдёт и заведёт
    /// второй, оставив старый рядом — прошивки повиснут на старом, а поиск разъедется. Ровно это и
    /// случилось, когда «НГР / 2.0» переименовали в «КПЧ».
    ///
    /// Старая версия программы поля не присылает — тогда пусто, и приём ведёт себя как прежде.</summary>
    [JsonPropertyName("prev_name")] public string PrevName { get; set; } = "";

    /// <summary>«Инструкции на этот шкаф не будет» (см. EquipmentSubType.NoInstruction). Ездит в общем
    /// конфиге: это свойство изделия, а не машины. Старый клиент поля не присылает вовсе — тогда
    /// здесь false, и приём это учитывает (см. Database.ConfigExchange): молчание старой машины не должно
    /// снимать галочку, поставленную на новой.</summary>
    [JsonPropertyName("no_instruction")] public bool NoInstruction { get; set; }
    [JsonPropertyName("hidden")] public bool Hidden { get; set; }
}

public class ExportedController
{
    [JsonPropertyName("sync_id")] public string SyncId { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("prefix")] public int Prefix { get; set; }
    [JsonPropertyName("sort_order")] public int SortOrder { get; set; }
    [JsonPropertyName("updated_at")] public string UpdatedAt { get; set; } = "";
}

public class ExportedModification
{
    [JsonPropertyName("sync_id")] public string SyncId { get; set; } = "";
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("hw_version")] public int HwVersion { get; set; }
    [JsonPropertyName("sort_order")] public int SortOrder { get; set; }
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("controller_sync_id")] public string ControllerSyncId { get; set; } = "";
    [JsonPropertyName("controller_name")] public string ControllerName { get; set; } = "";
    [JsonPropertyName("updated_at")] public string UpdatedAt { get; set; } = "";
}

public class ExportedManufacturer
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("sort_order")] public int SortOrder { get; set; }
}

public class ExportedReservation
{
    [JsonPropertyName("subtype_sync_id")] public string SubtypeSyncId { get; set; } = "";
    [JsonPropertyName("subtype_name")] public string SubtypeName { get; set; } = "";
    [JsonPropertyName("controller_sync_id")] public string ControllerSyncId { get; set; } = "";
    [JsonPropertyName("controller_name")] public string ControllerName { get; set; } = "";
    [JsonPropertyName("hw_version")] public int HwVersion { get; set; }
    [JsonPropertyName("version_raw")] public string VersionRaw { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "reserved";
    [JsonPropertyName("reserved_by")] public string ReservedBy { get; set; } = "";
    [JsonPropertyName("reserved_at")] public string ReservedAt { get; set; } = "";
}

public class ExportedFwVersion
{
    /// <summary>Переносимый идентификатор строки прошивки (fw_versions.sync_id) — по нему импорт
    /// в первую очередь и опознаёт «ту же самую» запись, откатываясь на прежний натуральный ключ
    /// (подтип + контроллер + version_raw) только когда его нет. Пустая строка = экспорт со старой
    /// версии приложения, поведение тогда ровно прежнее. Подробности — Database.cs, столбец sync_id.</summary>
    [JsonPropertyName("sync_id")] public string SyncId { get; set; } = "";
    /// <summary>Имя конфигурации шкафа (fw_versions.config_name) — '' у обычной записи. Входит в
    /// натуральный ключ сопоставления наравне с подтипом/контроллером/version_raw: у всех конфигураций
    /// одной прошивки эти три поля совпадают, и без имени приёмник считал бы их одной строкой и
    /// схлопывал бы заготовленные варианты в один. Пусто в снимке со старой версии приложения — тогда
    /// поведение ровно прежнее.</summary>
    [JsonPropertyName("config_name")] public string ConfigName { get; set; } = "";

    /// <summary>sync_id исходной версии, если эта запись — её копия под другой подтип шкафа
    /// (fw_versions.copy_of). Пусто у обычной загрузки и у снимков со старых версий приложения —
    /// тогда родство просто неизвестно, и всё работает как раньше.</summary>
    [JsonPropertyName("copy_of")] public string CopyOf { get; set; } = "";

    /// <summary>ИСПОЛНЕНИЕ прошивки (fw_versions.execution) — '' у обычной и у снимков со старых
    /// версий приложения, где поля нет вовсе; тогда поведение у получателя ровно прежнее. Ехать
    /// обязано: прошивки разных исполнений актуальны одновременно, и приехавшая без пометки сразу
    /// считалась бы заменой соседней линейки. См. FwExecution.</summary>
    [JsonPropertyName("execution")] public string Execution { get; set; } = "";

    /// <summary>Отметка «эта версия сейчас в шкафах» (fw_versions.manual_current), поставленная
    /// человеком руками. Ехать обязана: её ставят именно для того, чтобы остальные видели, какая
    /// версия считается текущей, когда более свежая по номеру забракована. Пока она не ездила,
    /// отметка жила только на машине того, кто её поставил, — «делает текущей, а она откатывается».</summary>
    [JsonPropertyName("manual_current")] public bool ManualCurrent { get; set; }

    /// <summary>Когда в последний раз меняли состояние версии — откатили или вернули в строй.
    /// По ней решается, чьё состояние новее: без этого перенос был односторонним, откат уезжал ко
    /// всем, а его отмена нет, и вернувшаяся в строй версия откатывалась снова первым же чужим
    /// снимком. Пусто у снимков со старых версий программы — тогда правило прежнее, монотонное.</summary>
    [JsonPropertyName("status_changed_at")] public string StatusChangedAt { get; set; } = "";

    /// <summary>Когда последний раз правили подсказки «какой файл открывать». По ней приём решает,
    /// чьё значение свежее — иначе исправление не доходило до того, у кого в поле уже лежало
    /// неверное (см. Database.cs, hints_changed_at).</summary>
    [JsonPropertyName("hints_changed_at")] public string HintsChangedAt { get; set; } = "";
    /// <summary>Исходное имя файла прошивки (fw_versions.source_name) — то, под которым её принесли
    /// на загрузку. Ехать обязано: на диске файл лежит переименованным в номер версии, и у коллеги
    /// восстановить прежнее название было бы неоткуда. Пусто в снимке со старой версии программы —
    /// тогда у приехавшей записи его просто нет, как и у всех загруженных до появления столбца.</summary>
    [JsonPropertyName("source_name")] public string SourceName { get; set; } = "";
    /// <summary>Полный путь к исходному файлу в старой раскладке диска (fw_versions.source_path).
    /// Едет вместе с названием и по той же отметке времени: это одно сведение «откуда прошивка».
    /// Путь указывает на ОБЩИЙ сетевой диск, одинаково видимый всем, — поэтому он переносим, в
    /// отличие от disk_path, который у разных машин начинается по-разному.</summary>
    [JsonPropertyName("source_path")] public string SourcePath { get; set; } = "";

    /// <summary>Когда последний раз правили исходное название или автора. По ней обмен решает, чьё
    /// значение свежее; пусто — снимок со старой версии программы.</summary>
    [JsonPropertyName("origin_changed_at")] public string OriginChangedAt { get; set; } = "";
    /// <summary>Имя автора прошивки (fw_versions.author_name) — строкой, потому что ссылка на
    /// локальную таблицу users у коллеги не значит ничего. Пусто в снимке со старой программы.</summary>
    [JsonPropertyName("author_name")] public string AuthorName { get; set; } = "";
    [JsonPropertyName("version_raw")] public string VersionRaw { get; set; } = "";
    [JsonPropertyName("hw_version")] public int HwVersion { get; set; }
    [JsonPropertyName("sw_version")] public int SwVersion { get; set; }
    [JsonPropertyName("eq_prefix")] public int EqPrefix { get; set; }
    [JsonPropertyName("sub_prefix")] public int SubPrefix { get; set; }
    [JsonPropertyName("dt_str")] public string DtStr { get; set; } = "";
    [JsonPropertyName("filename")] public string Filename { get; set; } = "";

    /// <summary>Когда файл прошивки переименовали на диске (fw_versions.filename_changed_at).
    /// По ней приём решает, чьё имя свежее. Пусто у снимка со старой версии программы и у записей,
    /// которых переименование не касалось, — тогда имя у получателя не трогается, как и раньше.</summary>
    [JsonPropertyName("filename_changed_at")] public string FilenameChangedAt { get; set; } = "";
    [JsonPropertyName("disk_path")] public string DiskPath { get; set; } = "";
    [JsonPropertyName("local_path")] public string LocalPath { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("changelog")] public string Changelog { get; set; } = "";
    [JsonPropertyName("launch_types")] public string LaunchTypes { get; set; } = "[]";
    [JsonPropertyName("io_map_path")] public string IoMapPath { get; set; } = "";
    [JsonPropertyName("instructions_path")] public string InstructionsPath { get; set; } = "";
    [JsonPropertyName("hmi_path")] public string HmiPath { get; set; } = "";
    [JsonPropertyName("executable_hint")] public string ExecutableHint { get; set; } = "";
    [JsonPropertyName("hmi_executable_hint")] public string HmiExecutableHint { get; set; } = "";
    [JsonPropertyName("modbus_map_path")] public string ModbusMapPath { get; set; } = "";
    [JsonPropertyName("is_opc")] public int IsOpc { get; set; }
    [JsonPropertyName("request_num")] public string RequestNum { get; set; } = "";

    /// <summary>ЗАВОДСКОЙ НОМЕР ШКАФА у разовой прошивки (fw_versions.cabinet_sn).
    ///
    /// Не ездил вовсе — ни в экспорте, ни в приёме, — хотя заведён одновременно с номером заявки и
    /// значит ровно столько же. У коллеги ОПЦ оказывалась без него, а он входит И в имя файла на
    /// диске, И в строку, которую карточка кладёт в буфер по «Копировать»
    /// (FirmwareNaming.CopyableVersionName/BuildFirmwareFilename). Отсюда жалоба коллеги на 3.0.4.0:
    /// названия файлов «не перенеслись» — на самом деле у него просто нечем было достроить ту часть
    /// имени, что идёт после заявки. Поиск по серийнику у него по той же причине не находил ничего.
    ///
    /// Пусто у снимка со старой версии программы и у обычных прошивок — поведение прежнее.</summary>
    [JsonPropertyName("cabinet_sn")] public string CabinetSn { get; set; } = "";
    [JsonPropertyName("upload_date")] public string UploadDate { get; set; } = "";
    [JsonPropertyName("archived")] public int Archived { get; set; }
    [JsonPropertyName("tags")] public string Tags { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "active";
    [JsonPropertyName("released")] public int Released { get; set; }
    // Deletion tombstone (Задача 3) — '' means not deleted. Present on every export (never omitted
    // like Tags/AllowedExtensions above) so an older exporting app version simply sends '' for every
    // row, which ImportHierarchyDataCore correctly reads as "nothing deleted here" rather than
    // wiping anything.
    [JsonPropertyName("deleted_at")] public string DeletedAt { get; set; } = "";

    /// <summary>Корзина (docs/firmware-trash.md). Три отметки времени, по которым приём решает, в
    /// каком состоянии версия на самом деле, вместо прежнего «удалено здесь — значит навсегда».
    ///
    /// <c>restored_at</c> — когда версию вернули из корзины; сравнивается с <see cref="DeletedAt"/>
    /// строкой (ISO-время сортируется лексикографически), и побеждает более позднее событие. Ровно
    /// тот же приём, что у плоских списков с их RevivedAt — см. ImportFlatList.
    ///
    /// <c>purge_after</c> — до какого момента версию ещё можно вернуть. Пусто означает «это старое
    /// надгробие, корзины у него нет»: такие не воскресают никогда, как и раньше.
    ///
    /// <c>purged_at</c> — когда версию стёрли окончательно. Непусто снова делает надгробие вечным,
    /// иначе машина, молчавшая дольше срока хранения, воскресила бы стёртое своим устаревшим
    /// снимком.
    ///
    /// Снимок со старой версии программы не содержит ни одного из трёх: все три приедут пустыми, и
    /// приём отработает ровно как до корзины — удаление необратимо. Это и есть правильное поведение,
    /// пока парк обновлён наполовину.</summary>
    [JsonPropertyName("restored_at")] public string RestoredAt { get; set; } = "";
    [JsonPropertyName("purge_after")] public string PurgeAfter { get; set; } = "";
    [JsonPropertyName("purged_at")] public string PurgedAt { get; set; } = "";
    [JsonPropertyName("group_name")] public string GroupName { get; set; } = "";
    [JsonPropertyName("subtype_sync_id")] public string SubtypeSyncId { get; set; } = "";
    [JsonPropertyName("subtype_name")] public string SubtypeName { get; set; } = "";
    [JsonPropertyName("controller_sync_id")] public string ControllerSyncId { get; set; } = "";
    [JsonPropertyName("ctrl_name")] public string CtrlName { get; set; } = "";
}

public class ExportedParamFile
{
    [JsonPropertyName("filename")] public string Filename { get; set; } = "";
    [JsonPropertyName("disk_path")] public string DiskPath { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("upload_date")] public string UploadDate { get; set; } = "";
    /// <summary>1 — запись снята (архивирована) на выгружавшей машине. Именно ТУМБСТОУН, а не
    /// «строки просто нет в снимке»: param_files аддитивна по своей природе (у каждой машины бывают
    /// свои загрузки), поэтому отсутствие строки никогда не означает удаление — его нужно передавать
    /// положительным сигналом, ровно как fw_versions.deleted_at.</summary>
    [JsonPropertyName("archived")] public int Archived { get; set; }
    [JsonPropertyName("manufacturer")] public string Manufacturer { get; set; } = "";
    /// <summary>Стабильный идентификатор строки. Пусто у экспорта со старой версии приложения —
    /// импорт тогда соотносит по натуральному ключу, как раньше.</summary>
    [JsonPropertyName("sync_id")] public string SyncId { get; set; } = "";
    /// <summary>Теги файла параметров. Раньше в общий конфиг вообще не выгружались — тег, навешенный
    /// на одной машине, до коллег не доезжал, и поиск по нему у них ничего не находил.</summary>
    [JsonPropertyName("tags")] public string Tags { get; set; } = "";
    [JsonPropertyName("subtype_sync_id")] public string SubtypeSyncId { get; set; } = "";
    [JsonPropertyName("subtype_name")] public string SubtypeName { get; set; } = "";
    [JsonPropertyName("group_name")] public string GroupName { get; set; } = "";
}

/// <summary>Шаблон паспорта шкафа в общем конфиге. Устроен дословно как ExportedParamFile выше и по
/// тем же причинам: archived=1 едет ПОЛОЖИТЕЛЬНЫМ тумбстоуном (таблица аддитивная — у каждой машины
/// бывают свои загрузки, поэтому «строки нет в снимке» никогда не означает «удалили»), подтип
/// адресуется переносимо (sync_id + запасной ключ по именам на первом контакте двух баз).</summary>
public class ExportedPassport
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("filename")] public string Filename { get; set; } = "";
    [JsonPropertyName("disk_path")] public string DiskPath { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("upload_date")] public string UploadDate { get; set; } = "";
    [JsonPropertyName("archived")] public int Archived { get; set; }
    [JsonPropertyName("sync_id")] public string SyncId { get; set; } = "";
    [JsonPropertyName("tags")] public string Tags { get; set; } = "";
    [JsonPropertyName("subtype_sync_id")] public string SubtypeSyncId { get; set; } = "";
    [JsonPropertyName("subtype_name")] public string SubtypeName { get; set; } = "";
    [JsonPropertyName("group_name")] public string GroupName { get; set; } = "";

    /// <summary>1 — типовой паспорт: бланк, не привязанный ни к какому шкафу (НКУ, Щит СПЛ, ШР —
    /// см. PassportService). Признак явный, а не «подтип пустой»: подтип у такой записи пуст
    /// НЕИЗБЕЖНО, и без флага получатель не отличил бы «это бланк» от «подтип не доехал/потерялся»
    /// и молча выбросил бы запись. Старый снимок флага не содержит — там 0, и всё как раньше.</summary>
    [JsonPropertyName("general")] public int General { get; set; }
}

/// <summary>Один доп. материал версии прошивки в общем конфиге (см. FwAttachment и
/// Database.FwAttachments.cs). Секция аддитивная, как fw_versions/param_files: отсутствие строки в
/// снимке означает «отправитель о ней не знает», а не «её удалили», — поэтому удаление едет
/// ПОЛОЖИТЕЛЬНЫМ сигналом <see cref="DeletedAt"/>, а снимок выгружается целиком, вместе со снятыми.
///
/// Прошивка адресуется переносимо: сначала её sync_id (<see cref="FwSyncId"/>), а запасным ключом —
/// тот же натуральный ключ, которым пользуется сама секция fw_versions (подтип + контроллер +
/// version_raw + config_name, все по sync_id с откатом на имена). Запасной нужен ровно для первого
/// контакта двух независимо заведённых баз: пока строки не обменялись sync_id, связать их больше
/// нечем.
///
/// <see cref="UpdatedAt"/> — отметка последней правки вида/комментария: выигрывает более поздняя, а не
/// тот, кто позже нажал импорт (тот же принцип, что у flat_list_state).</summary>
public class ExportedFwAttachment
{
    [JsonPropertyName("sync_id")] public string SyncId { get; set; } = "";
    [JsonPropertyName("fw_sync_id")] public string FwSyncId { get; set; } = "";
    [JsonPropertyName("filename")] public string Filename { get; set; } = "";
    [JsonPropertyName("disk_path")] public string DiskPath { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("comment")] public string Comment { get; set; } = "";
    [JsonPropertyName("added_by")] public string AddedBy { get; set; } = "";
    [JsonPropertyName("added_at")] public string AddedAt { get; set; } = "";
    [JsonPropertyName("deleted_at")] public string DeletedAt { get; set; } = "";
    [JsonPropertyName("updated_at")] public string UpdatedAt { get; set; } = "";
    [JsonPropertyName("version_raw")] public string VersionRaw { get; set; } = "";
    [JsonPropertyName("config_name")] public string ConfigName { get; set; } = "";
    [JsonPropertyName("subtype_sync_id")] public string SubtypeSyncId { get; set; } = "";
    [JsonPropertyName("subtype_name")] public string SubtypeName { get; set; } = "";
    [JsonPropertyName("group_name")] public string GroupName { get; set; } = "";
    [JsonPropertyName("controller_sync_id")] public string ControllerSyncId { get; set; } = "";
    [JsonPropertyName("controller_name")] public string ControllerName { get; set; } = "";
}

/// <summary>Один ДОКУМЕНТ-таблица параметров ПЧ/УПП вместе со всеми своими ревизиями и столбцами
/// (см. Domain/ParamTable.cs). Ревизии вложены, а не вынесены отдельной секцией верхнего уровня,
/// намеренно: ревизия неизменяема и без своего документа не значит ничего — приехать «наполовину»
/// (ревизия есть, документа нет) она не должна в принципе.
///
/// Файл, к которому документ привязан, адресуется путём и именем, а не строкой param_files: у одного
/// файла в param_files по записи на каждый привязанный подтип (см. ParamFileLinkService), и
/// адресация по строке размножила бы документ по числу подтипов.</summary>
public class ExportedParamTable
{
    [JsonPropertyName("sync_id")] public string SyncId { get; set; } = "";
    [JsonPropertyName("disk_path")] public string DiskPath { get; set; } = "";
    [JsonPropertyName("filename")] public string Filename { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("manufacturer")] public string Manufacturer { get; set; } = "";
    /// <summary>Теги документа. Едут вместе с названием и производителем и сводятся по той же
    /// отметке времени: снимок со старой версии этого поля не содержит, и там останется пустая
    /// строка — приёмник различает «тегов нет» и «отправитель о поле не знает» по updated_at, как и
    /// у остальных полей шапки.</summary>
    [JsonPropertyName("tags")] public string Tags { get; set; } = "";
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = "";
    [JsonPropertyName("updated_at")] public string UpdatedAt { get; set; } = "";
    [JsonPropertyName("deleted_at")] public string DeletedAt { get; set; } = "";
    /// <summary>Свои столбцы ОДНИМИ ЗАГОЛОВКАМИ — так их выгружала 1.74.2, и так их читают уже
    /// установленные копии. Поле оставлено ради них: убери его — и у коллеги на 1.74.2 столбцы
    /// перестали бы приезжать вовсе. Живые заголовки, без снятых: старый приёмник о тумбстоунах
    /// столбцов не знает и снятый завёл бы заново.</summary>
    [JsonPropertyName("columns")] public List<string> Columns { get; set; } = new();

    /// <summary>Свои столбцы ЦЕЛИКОМ: ключ, заголовок, порядок, снятие. null — «отправитель об
    /// этом поле не знает» (снимок с 1.74.2), тогда приёмник откатывается на <see cref="Columns"/>
    /// и заводит столбцы по заголовкам, как раньше.</summary>
    [JsonPropertyName("param_columns")] public List<ExportedParamTableColumn>? ParamColumns { get; set; }

    /// <summary>Подтипы шкафов СВОБОДНОЙ таблицы — к каким шкафам она относится. Едут ПЕРЕНОСИМО
    /// (sync_id подтипа плюс имена запасным ключом), а не местными id, как они лежат в базе: id у
    /// каждой машины свои, и приехавшая «31» означала бы у получателя чужой шкаф.
    ///
    /// null — «отправитель об этом поле не знает» (снимок со старой версии): тогда местный набор не
    /// трогается вовсе. Пустой список — «у таблицы привязки нет», и это разные вещи: в первом случае
    /// затирать свою привязку чужим молчанием нельзя.
    ///
    /// У таблицы при файле список пуст всегда: там привязка выводится из param_files и ездит
    /// вместе с ними (см. Services/ParamTableBinding.cs).</summary>
    [JsonPropertyName("subtypes")] public List<ExportedParamTableSubtype>? Subtypes { get; set; }

    [JsonPropertyName("revisions")] public List<ExportedParamTableRevision> Revisions { get; set; } = new();
}

/// <summary>Один подтип шкафа, к которому привязана свободная таблица параметров. Адресуется ровно
/// так же, как подтип у файла параметров (ExportedParamFile): sync_id, а запасным ключом — имена
/// типа и подтипа, по которым две независимо заведённые базы находят друг друга на первом
/// контакте.</summary>
public class ExportedParamTableSubtype
{
    [JsonPropertyName("subtype_sync_id")] public string SubtypeSyncId { get; set; } = "";
    [JsonPropertyName("subtype_name")] public string SubtypeName { get; set; } = "";
    [JsonPropertyName("group_name")] public string GroupName { get; set; } = "";
}

/// <summary>Свой столбец документа. Ключ и заголовок разведены: заголовок переименовывают, а
/// содержимое в строках помечено ключом (см. Domain/ParamTable.cs, ParamTableColumn.Key).</summary>
public class ExportedParamTableColumn
{
    [JsonPropertyName("key")] public string Key { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("sort_order")] public int SortOrder { get; set; }
    [JsonPropertyName("updated_at")] public string UpdatedAt { get; set; } = "";
    [JsonPropertyName("deleted_at")] public string DeletedAt { get; set; } = "";
}

/// <summary>Одна ревизия документа в выгрузке — со всеми своими строками. Ревизия НЕИЗМЕНЯЕМА, кроме
/// поля «зачем» (reason), поэтому сводить у неё по updated_at приходится ровно одно это поле, а
/// строки не сводятся вовсе: у одинакового sync_id они одинаковы по определению.</summary>
public class ExportedParamTableRevision
{
    [JsonPropertyName("sync_id")] public string SyncId { get; set; } = "";
    [JsonPropertyName("number")] public int Number { get; set; }
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("author")] public string Author { get; set; } = "";
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = "";
    [JsonPropertyName("deleted_at")] public string DeletedAt { get; set; } = "";
    [JsonPropertyName("updated_at")] public string UpdatedAt { get; set; } = "";
    [JsonPropertyName("rows")] public List<ExportedParamTableRow> Rows { get; set; } = new();
}

/// <summary>Строка ревизии. Своего sync_id у неё нет и не нужно: строка живёт только внутри своей
/// ревизии, а та неизменяема — соотносить строки между машинами не приходится ни разу.</summary>
public class ExportedParamTableRow
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "param";
    [JsonPropertyName("group_name")] public string GroupName { get; set; } = "";
    [JsonPropertyName("code")] public string Code { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("value")] public string Value { get; set; } = "";
    [JsonPropertyName("value_state")] public string ValueState { get; set; } = "set";
    [JsonPropertyName("factory")] public string Factory { get; set; } = "";
    [JsonPropertyName("unit")] public string Unit { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("applicability")] public string Applicability { get; set; } = "";
    [JsonPropertyName("applies_when")] public string AppliesWhen { get; set; } = "";

    /// <summary>Назначение строки — «для наладки»/«для сервиса» (ParamRowPurpose). Поле младше
    /// остальных: в снимке от старой машины его нет вовсе, и читается это как «не размечено».</summary>
    [JsonPropertyName("purpose")] public string Purpose { get; set; } = "";
    [JsonPropertyName("extra")] public string Extra { get; set; } = "";
}

public class ExportedAppUser
{
    [JsonPropertyName("ad_groups")] public List<string> AdGroups { get; set; } = new();
    [JsonPropertyName("ad_groups_captured_at")] public string AdGroupsCapturedAt { get; set; } = "";
    [JsonPropertyName("ad_groups_domain")] public string AdGroupsDomain { get; set; } = "";
    [JsonPropertyName("ad_groups_attempted_at")] public string AdGroupsAttemptedAt { get; set; } = "";
    [JsonPropertyName("ad_groups_status")] public string AdGroupsStatus { get; set; } = "";

    [JsonPropertyName("sync_id")] public string SyncId { get; set; } = "";
    [JsonPropertyName("ad_login")] public string AdLogin { get; set; } = "";
    [JsonPropertyName("role")] public string Role { get; set; } = "naladchik";
    [JsonPropertyName("first_login_at")] public string FirstLoginAt { get; set; } = "";
    [JsonPropertyName("last_login_at")] public string LastLoginAt { get; set; } = "";
    [JsonPropertyName("role_updated_at")] public string RoleUpdatedAt { get; set; } = "";

    /// <summary>Откуда роль (см. Domain/AppUserRoleSource) — едет вместе с самой ролью и
    /// побеждает/проигрывает слияние тем же сравнением role_updated_at. Снимок, сделанный версией
    /// приложения старше этого поля, его не содержит — там останется пустая строка, то есть честное
    /// «неизвестно», а не выдуманный источник.</summary>
    [JsonPropertyName("role_source")] public string RoleSource { get; set; } = "";

    /// <summary>Когда строку последний раз сверяли с составом настроенных AD-групп и нашлась ли
    /// она там. В отличие от роли, это НЕ решение человека, а наблюдение: при слиянии побеждает
    /// просто более поздняя сверка — её делают с одной машины, а знать результат должны все.</summary>
    [JsonPropertyName("domain_checked_at")] public string DomainCheckedAt { get; set; } = "";
    [JsonPropertyName("domain_found")] public bool DomainFound { get; set; }

    /// <summary>Из какого домена человек входил в последний раз и когда (см. Domain/AppUser.cs).
    /// Тоже наблюдение, а не решение: при слиянии побеждает просто более поздний вход — ровно
    /// затем, чтобы на вопрос «а другие к какому домену относятся» отвечала любая машина, а не
    /// только та, за которой человек тогда сидел.</summary>
    [JsonPropertyName("logon_domain")] public string LogonDomain { get; set; } = "";
    [JsonPropertyName("logon_domain_at")] public string LogonDomainAt { get; set; } = "";
}

/// <summary>Одно переписывание hw модификации контроллера (напр. PIXEL2 044 → 1321), сделанное
/// оператором на своей машине и разосланное остальным как ЯВНАЯ операция-переименование (см.
/// Database.HwRewriteLog.cs и ConfigSyncService.ReplayHwRewrites). Без этого события смена hw ехала
/// бы как обычный дифф строк fw_versions: hw зашит в version_raw (натуральный ключ синхронизации),
/// поэтому у получателя старая строка (044) оставалась фантомом «нет папки на диске», а новая (1321)
/// вставлялась дублем. Событие адресует контроллер переносимо (sync_id — локальные id на машинах
/// разные) и несёт отметку времени, по которой каждая машина проигрывает только то, чего ещё не
/// применяла (watermark hw_rewrite_applied_at). Nullable-список без дефолта в HierarchyExportData по
/// той же причине, что Tags/FwUsage: экспорт со старой версии приложения ключа не содержит вовсе.</summary>
public class ExportedHwRewrite
{
    [JsonPropertyName("controller_sync_id")] public string ControllerSyncId { get; set; } = "";
    [JsonPropertyName("controller_name")] public string ControllerName { get; set; } = "";
    [JsonPropertyName("old_hw")] public int OldHw { get; set; }
    [JsonPropertyName("new_hw")] public int NewHw { get; set; }
    [JsonPropertyName("ts")] public string Ts { get; set; } = "";
    [JsonPropertyName("author")] public string Author { get; set; } = "";
}

/// <summary>Одно решение модерации (вывод из модерации, архивирование, откат, удаление), принятое на
/// какой-то машине — см. Database.ModerationLog.cs и ConfigSyncService.PushFirmwareAndModerationOnly. Отдельная
/// секция общего конфига именно потому, что полный снимок выгружает только администратор: решение
/// наладчика/программиста иначе физически не могло уехать к остальным, ведь fw_versions в снимке —
/// это состояние БД машины-экспортёра, а не чужой.
///
/// Прошивка адресуется переносимо (sync_id подтипа и модели контроллера + version_raw), как и
/// ExportedFwUsage: локальные id прошивок на разных машинах разные. Имена (group/subtype/controller)
/// едут рядом запасным ключом ровно как у ExportedFwVersion — на самом первом контакте двух
/// независимо собранных баз sync_id ещё не совпадают.
///
/// Все четыре признака монотонные («только вперёд»): released 0→1, archived 0→1, status active→иной,
/// deleted_at ''→отметка. Поэтому применение идемпотентно, порядок решений не важен, а две машины,
/// принявшие РАЗНЫЕ решения по одной версии, сходятся на объединении (см.
/// Database.ApplyModerationDecisions).</summary>
public class ExportedModerationDecision
{
    [JsonPropertyName("fw_sync_id")] public string FwSyncId { get; set; } = "";
    [JsonPropertyName("subtype_sync_id")] public string SubtypeSyncId { get; set; } = "";
    [JsonPropertyName("subtype_name")] public string SubtypeName { get; set; } = "";
    [JsonPropertyName("group_name")] public string GroupName { get; set; } = "";
    [JsonPropertyName("controller_sync_id")] public string ControllerSyncId { get; set; } = "";
    [JsonPropertyName("controller_name")] public string ControllerName { get; set; } = "";
    [JsonPropertyName("version_raw")] public string VersionRaw { get; set; } = "";
    [JsonPropertyName("released")] public int Released { get; set; }
    [JsonPropertyName("archived")] public int Archived { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("deleted_at")] public string DeletedAt { get; set; } = "";
    [JsonPropertyName("ts")] public string Ts { get; set; } = "";
    [JsonPropertyName("author")] public string Author { get; set; } = "";

    /// <summary>Ключ дедупликации при склейке журналов разных машин (см.
    /// ConfigSyncService.PushFirmwareAndModerationOnly и Database.AbsorbModerationDecisions): одно и то же
    /// решение приезжает обратно на машину-автора при каждом полном экспорте, и без ключа журнал
    /// разрастался бы копиями. Отметка времени входит в ключ намеренно — два РАЗНЫХ решения по одной
    /// версии (сначала выпустили, потом откатили) обязаны остаться двумя записями.</summary>
    public string DedupKey() =>
        string.Join("|", FwSyncId, SubtypeSyncId, SubtypeName, ControllerSyncId, ControllerName, VersionRaw,
            Released, Archived, Status, DeletedAt, Ts);
}

/// <summary>Один перенос версии прошивки на другую модель контроллера, сделанный оператором на своей
/// машине (см. Database.CtrlReassignLog.cs и ConfigSyncService.ReplayCtrlReassigns). Ровно та же
/// логика, что у ExportedHwRewrite: контроллер входит и в натуральный ключ синхронизации, и в путь
/// папки на диске, поэтому без явного события перенос выглядел бы у коллег как «удалили + завели
/// заново». Nullable-список без дефолта в HierarchyExportData — экспорт со старой версии приложения
/// ключа не содержит вовсе.</summary>
public class ExportedCtrlReassign
{
    [JsonPropertyName("subtype_sync_id")] public string SubtypeSyncId { get; set; } = "";
    [JsonPropertyName("subtype_name")] public string SubtypeName { get; set; } = "";
    [JsonPropertyName("group_name")] public string GroupName { get; set; } = "";
    [JsonPropertyName("old_controller_sync_id")] public string OldControllerSyncId { get; set; } = "";
    [JsonPropertyName("old_controller_name")] public string OldControllerName { get; set; } = "";
    [JsonPropertyName("new_controller_sync_id")] public string NewControllerSyncId { get; set; } = "";
    [JsonPropertyName("new_controller_name")] public string NewControllerName { get; set; } = "";
    [JsonPropertyName("version_raw")] public string VersionRaw { get; set; } = "";
    [JsonPropertyName("ts")] public string Ts { get; set; } = "";
    [JsonPropertyName("author")] public string Author { get; set; } = "";
}

/// <summary>Вклад одной машины в общую статистику выборов прошивки — см. Database.FwUsage.cs.
/// Прошивка адресуется переносимо (sync_id подтипа и модели контроллера + version_raw): локальные id
/// на разных машинах разные.</summary>
public class ExportedFwUsage
{
    [JsonPropertyName("origin")] public string Origin { get; set; } = "";
    [JsonPropertyName("query_key")] public string QueryKey { get; set; } = "";
    [JsonPropertyName("subtype_sync_id")] public string SubtypeSyncId { get; set; } = "";
    [JsonPropertyName("controller_sync_id")] public string ControllerSyncId { get; set; } = "";
    [JsonPropertyName("version_raw")] public string VersionRaw { get; set; } = "";
    [JsonPropertyName("uses")] public int Uses { get; set; }
    [JsonPropertyName("last_used_at")] public string LastUsedAt { get; set; } = "";
    /// <summary>Ручной вес выдачи (см. Database.FwUsage.cs weight). Ноль, если машина-источник не
    /// делится своим весом (ConfigService.FwWeightShared) — счётчик открытий при этом уезжает всё
    /// равно. Дефолт 0 и по той же причине, что и остальные новые поля: экспорт со старой версии
    /// приложения ключа не содержит вовсе, и это «источник о нём не знает», а не «у источника вес нулевой».</summary>
    [JsonPropertyName("weight")] public int Weight { get; set; }
}

/// <summary>Запись об удалении из справочника — kind + sync_id + когда.</summary>
public class ExportedTombstone
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("sync_id")] public string SyncId { get; set; } = "";
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("deleted_at")] public string DeletedAt { get; set; } = "";
}

/// <summary>Подпись машины под своим вкладом: кто прислал, под кем работали и на какой версии.
///
/// Нужна затем, что чинить беду, которую приносит старая версия, бесполезно, пока не видно, у кого
/// она осталась. Едет рядом со статистикой выборов и по тем же правилам: машина пересылает и чужие
/// подписи тоже, иначе выгрузивший только себя стёр бы в снимке остальных.</summary>
public class ExportedParticipant
{
    [JsonPropertyName("origin_id")] public string OriginId { get; set; } = "";
    [JsonPropertyName("machine_name")] public string MachineName { get; set; } = "";
    [JsonPropertyName("user_name")] public string UserName { get; set; } = "";
    [JsonPropertyName("app_version")] public string AppVersion { get; set; } = "";
    [JsonPropertyName("channel")] public string Channel { get; set; } = "";
    [JsonPropertyName("last_seen_at")] public string LastSeenAt { get; set; } = "";
}

/// <summary>Один сеанс работы программы в общем конфиге — см. Core/Domain/AppSession.cs.
///
/// Едет рядом с подписями машин и по тем же правилам: машина пересылает и ЧУЖИЕ сеансы тоже, иначе
/// выгрузивший только свои стёр бы в снимке остальных, и администратор увидел бы ровно тех, кто
/// синхронизировался последним.
///
/// ⚠️ ended_at здесь — то самое, ради чего список вообще едет: просьба администратора завершить
/// сеанс доезжает до чужой машины ДОПИСАННЫМ ПОЛЕМ, а не удалением строки (удаления общий конфиг
/// не переносит).</summary>
public class ExportedSession
{
    [JsonPropertyName("session_id")] public string SessionId { get; set; } = "";
    [JsonPropertyName("origin_id")] public string OriginId { get; set; } = "";
    [JsonPropertyName("machine_name")] public string MachineName { get; set; } = "";
    [JsonPropertyName("user_login")] public string UserLogin { get; set; } = "";
    [JsonPropertyName("app_version")] public string AppVersion { get; set; } = "";
    [JsonPropertyName("channel")] public string Channel { get; set; } = "";
    [JsonPropertyName("started_at")] public string StartedAt { get; set; } = "";
    [JsonPropertyName("heartbeat_at")] public string HeartbeatAt { get; set; } = "";
    [JsonPropertyName("ended_at")] public string EndedAt { get; set; } = "";
    [JsonPropertyName("ended_by")] public string EndedBy { get; set; } = "";
    [JsonPropertyName("end_immediately")] public bool EndImmediately { get; set; }
    [JsonPropertyName("closed_at")] public string ClosedAt { get; set; } = "";
}

public class HierarchyExportData
{
    // Удаления сидов и ручные восстановления; отсутствие секции у старого клиента ничего не снимает.
    [JsonPropertyName("hierarchy_seed_state")] public List<ExportedHierarchySeedState>? HierarchySeedState { get; set; }
    /// <summary>Кто собрал ЭТОТ снимок и на какой версии. Пусто у снимка со старой версии
    /// программы — и это означает «не знаем», а не «нулевая версия»: см. VersionGate.</summary>
    [JsonPropertyName("sender_origin_id")] public string? SenderOriginId { get; set; }

    [JsonPropertyName("sender_version")] public string? SenderVersion { get; set; }

    /// <summary>Кто и на какой версии работает с этим конфигом. Пусто у снимка, собранного старой
    /// версией программы — это «источник о них не знает», а не «никого нет».</summary>
    [JsonPropertyName("participants")] public List<ExportedParticipant>? Participants { get; set; }

    /// <summary>Сеансы работы программы — см. <see cref="ExportedSession"/>. Пусто у снимка со
    /// старой версии: «источник про сеансы не знает», а не «никто не работает».</summary>
    [JsonPropertyName("sessions")] public List<ExportedSession>? Sessions { get; set; }

    [JsonPropertyName("equipment_groups")] public List<ExportedGroup> EquipmentGroups { get; set; } = new();
    [JsonPropertyName("equipment_subtypes")] public List<ExportedSubType> EquipmentSubtypes { get; set; } = new();
    [JsonPropertyName("controller_models")] public List<ExportedController> ControllerModels { get; set; } = new();
    [JsonPropertyName("controller_modifications")] public List<ExportedModification> ControllerModifications { get; set; } = new();
    // Deliberately nullable with NO default: an export written by an older app version simply omits
    // these keys, which System.Text.Json leaves as null (vs. an empty array, which means "the
    // source genuinely has zero of these"). Database.ConfigExchange relies on telling those two
    // cases apart before doing a full-mirror delete of what's missing locally.
    [JsonPropertyName("param_manufacturers")] public List<ExportedManufacturer>? ParamManufacturers { get; set; }
    [JsonPropertyName("tags")] public List<string>? Tags { get; set; }
    [JsonPropertyName("allowed_extensions")] public List<string>? AllowedExtensions { get; set; }
    // Независимый список расширений HMI-проектов — та же логика nullable-без-дефолта, что и у
    // AllowedExtensions выше (старый экспорт ключа просто не содержит).
    [JsonPropertyName("allowed_extensions_hmi")] public List<string>? AllowedExtensionsHmi { get; set; }
    // Третий независимый список — расширения поиска схем на втором диске (SchematicService), та же
    // nullable-без-дефолта логика: старый экспорт ключа не содержит вовсе.
    [JsonPropertyName("allowed_extensions_schematic")] public List<string>? AllowedExtensionsSchematic { get; set; }
    [JsonPropertyName("fw_version_reservations")] public List<ExportedReservation> Reservations { get; set; } = new();
    [JsonPropertyName("fw_versions")] public List<ExportedFwVersion> FwVersions { get; set; } = new();
    [JsonPropertyName("param_files")] public List<ExportedParamFile> ParamFiles { get; set; } = new();

    /// <summary>ЧТО УДАЛИЛИ ИЗ СПРАВОЧНИКА. Без этого списка удаление подтипа не доезжало до
    /// коллег вовсе: у них под ним лежали версии, обмен удаление пропускал, их снимок возвращал
    /// подтип живым — и так по кругу («всё ещё не удаляется НГР 2.0»). Разбор — в
    /// Database.HierarchyTombstones.
    ///
    /// Nullable без значения по умолчанию, как у списков выше: снимок, написанный прежней версией
    /// программы, ключа не содержит вовсе, и это не то же самое, что «удалений не было».</summary>
    [JsonPropertyName("hierarchy_tombstones")] public List<ExportedTombstone>? HierarchyTombstones { get; set; }

    /// <summary>Снимать ли удалённые подтипы У КОЛЛЕГ ВМЕСТЕ С ИХ ДАННЫМИ (прошивки, параметры,
    /// паспорта, резервации) — решение того, кто отправляет эталонный снимок.
    ///
    /// Просьба Ильи 21.10.2026: «при эталонной пусть будет мб опрос того что затрётся у коллег и
    /// чтобы это можно было настроить». Решение принимает человек перед отправкой и видит список;
    /// получателям оно приезжает флагом, потому что выполняют его именно они.
    ///
    /// null — снимок прежней версии, в котором поля не было. Тогда считаем «да»: такой снимок
    /// писала 1.75.5.0, где снос вместе с данными был единственным поведением, и менять смысл уже
    /// отправленного снимка задним числом нельзя.</summary>
    [JsonPropertyName("authoritative_wipe_data")] public bool? AuthoritativeWipeData { get; set; }

    /// <summary>true — снимок писало приложение, которое уже умеет sync_id/тумбстоуны у файлов
    /// параметров, т.е. список param_files выше ПОЛНЫЙ (включая архивные) и каждая строка адресуема.
    /// Отдельный явный флаг, а не «посмотрим, есть ли хоть у одной строки sync_id»: эталонная
    /// синхронизация архивирует у получателей всё, чего в снимке нет, и снимок со старой версии
    /// приложения (где param_files выгружались без sync_id и без архивных) не должен даже случайно
    /// быть принят за полный — иначе одна синхронизация со старого клиента вычистила бы у всех
    /// остальных всю таблицу параметров. Старый экспорт ключа не содержит → false → прежнее
    /// поведение (только добавлять) сохраняется байт в байт.</summary>
    [JsonPropertyName("param_files_have_sync")] public bool ParamFilesHaveSync { get; set; }

    /// <summary>Шаблоны паспортов шкафов — полный список, вместе с архивными (они и есть тумбстоуны).
    /// Nullable без дефолта: экспорт со старой версии приложения ключа не содержит вовсе, и импорт
    /// тогда паспорта просто не трогает (у получателя они остаются как были), а не считает, что
    /// «у отправителя их ноль».</summary>
    [JsonPropertyName("passports")] public List<ExportedPassport>? Passports { get; set; }
    // Always present with a default empty list (unlike Tags/AllowedExtensions/ParamManufacturers
    // above) — an export from an older app version without this feature simply carries zero users,
    // which correctly means "nothing to add/update", never "delete everyone" (app_users is
    // additive + last-writer-wins-on-role only, see Database.ConfigExchange — nobody is ever
    // removed from the roster via sync).
    [JsonPropertyName("app_users")] public List<ExportedAppUser> AppUsers { get; set; } = new();
    /// <summary>Статистика выборов прошивки со всех известных машин (Database.FwUsage.cs). Nullable
    /// без дефолта по той же причине, что Tags/AllowedExtensions: экспорт со старой версии приложения
    /// ключа не содержит вовсе, и это «источник о ней не знает», а не «у источника её ноль».</summary>
    [JsonPropertyName("fw_usage")] public List<ExportedFwUsage>? FwUsage { get; set; }

    /// <summary>Явные переписывания hw модификаций контроллеров (см. ExportedHwRewrite) — журнал
    /// последних операций, чтобы каждая машина проиграла у себя ещё не применённые (по отметке
    /// времени) и переименовала свои строки/папки прошивок, а не завела дубли. Nullable без дефолта:
    /// экспорт со старой версии приложения ключа не содержит, и приём тогда просто ничего не
    /// проигрывает (fw_versions едут как раньше).</summary>
    [JsonPropertyName("hw_rewrites")] public List<ExportedHwRewrite>? HwRewrites { get; set; }

    /// <summary>Решения модерации, принятые на ЛЮБОЙ машине (см. ExportedModerationDecision). Едут
    /// отдельной секцией, потому что fw_versions в снимке — это состояние базы машины-экспортёра, а
    /// полный снимок выгружает только администратор: без этой секции решение наладчика или
    /// программиста не имело физической возможности доехать до остальных. Nullable без дефолта по той
    /// же причине, что Tags/HwRewrites: экспорт со старой версии приложения ключа не содержит вовсе, и
    /// импорт тогда просто ничего не применяет — прежнее поведение один в один.</summary>
    [JsonPropertyName("moderation_decisions")] public List<ExportedModerationDecision>? ModerationDecisions { get; set; }

    /// <summary>Переносы версий прошивок на другую модель контроллера (см. ExportedCtrlReassign) —
    /// журнал последних операций, чтобы приёмник проиграл ещё не применённое как ПЕРЕНОС (запись +
    /// папка на диске), а не получил фантом под старым контроллером и дубль под новым. Nullable без
    /// дефолта — как и hw_rewrites рядом.</summary>
    [JsonPropertyName("ctrl_reassignments")] public List<ExportedCtrlReassign>? CtrlReassignments { get; set; }

    /// <summary>Доп. материалы версий прошивок (см. ExportedFwAttachment) — полный список, вместе со
    /// снятыми (они и есть тумбстоуны). Nullable без дефолта по той же причине, что Tags/FwUsage:
    /// снимок со старой версии приложения ключа не содержит вовсе, и это «отправитель о секции не
    /// знает», а не «у отправителя вложений ноль». Разница здесь не косметическая: пустой список
    /// от машины, которая про доп. материалы ЗНАЕТ, — это законное «у меня их нет», а null — сигнал
    /// вообще не трогать чужие вложения.</summary>
    [JsonPropertyName("fw_attachments")] public List<ExportedFwAttachment>? FwAttachments { get; set; }

    /// <summary>Справочник видов доп. материалов — такой же плоский список, как Tags/AllowedExtensions
    /// выше, с теми же отметками удаления/возврата в FlatListState и той же nullable-без-дефолта
    /// логикой для снимков со старой версии приложения.</summary>
    [JsonPropertyName("fw_attachment_kinds")] public List<string>? FwAttachmentKinds { get; set; }

    /// <summary>Слова-исключения поиска (см. Database.SearchWords.cs). Справочник общий: правило
    /// «не показывать, пока не спросили» должно работать одинаково у всех, иначе один ищет и
    /// находит, а другой по тому же запросу нет.</summary>
    [JsonPropertyName("search_on_demand_words")] public List<string>? SearchOnDemandWords { get; set; }

    /// <summary>Правила дублирования уведомлений на почту — строки вида «категория|адрес»
    /// (см. Database.EmailRules.cs). Общая настройка конторы: заводит администратор один раз, действует у всех.</summary>
    [JsonPropertyName("email_rules")] public List<string>? EmailRules { get; set; }

    /// <summary>Справочник исполнений (см. Database.Executions.cs). Общий: исполнение — это граница
    /// линейки, и заведённое на одной машине должно предлагаться на всех, иначе вторая машина
    /// наберёт его руками в другом написании и заведёт третью линейку.</summary>
    [JsonPropertyName("fw_executions")] public List<string>? FwExecutions { get; set; }

    /// <summary>Исполнения ШКАФОВ — новая модель, где исполнение это папка внутри версии, а не
    /// отдельная прошивка (см. Database.SubtypeExecutions.cs). Строка — ключ
    /// «&lt;группа&gt;/&lt;подтип&gt;|&lt;исполнение&gt;»: id подтипа на каждой машине свой, и отдать его
    /// значило бы раздать исполнения чужим шкафам. Исполнение шкафа, которого у получателя нет,
    /// молча пропускается.</summary>
    [JsonPropertyName("fw_subtype_executions")] public List<string>? FwSubtypeExecutions { get; set; }

    /// <summary>Таблицы параметров ПЧ/УПП (см. ExportedParamTable) — полный список, вместе со
    /// снятыми (они и есть тумбстоуны), с вложенными ревизиями и их строками. Nullable без дефолта
    /// по той же причине, что FwAttachments рядом: снимок со старой версии приложения ключа не
    /// содержит вовсе, и это «отправитель о секции не знает», а не «у отправителя таблиц ноль».</summary>
    [JsonPropertyName("param_tables")] public List<ExportedParamTable>? ParamTables { get; set; }

    /// <summary>Справочник групп параметров — такой же плоский список, как fw_attachment_kinds
    /// выше, с теми же отметками удаления/возврата в FlatListState и той же nullable-без-дефолта
    /// логикой для снимков со старой версии приложения. Порядок групп едет вместе с именами: он и
    /// есть главное содержимое этого справочника (см. ParamGroupCatalog).</summary>
    [JsonPropertyName("param_groups")] public List<ExportedManufacturer>? ParamGroups { get; set; }

    /// <summary>Отметки времени удаления/возврата для трёх плоских списков выше (производители,
    /// теги, расширения) — см. Database.FlatLists.cs. Nullable по той же причине: экспорт со старой
    /// версии приложения ключа не содержит, и импорт тогда откатывается на прежнее чисто additive
    /// поведение вместо того, чтобы считать «раз отметок нет, значит ничего никогда не удаляли».</summary>
    [JsonPropertyName("flat_list_state")] public List<ExportedFlatListState>? FlatListState { get; set; }
}

/// <summary>Удаление или явное восстановление сида по естественному ключу.</summary>
public class ExportedHierarchySeedState
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("parent_name")] public string ParentName { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("deleted_at")] public string DeletedAt { get; set; } = "";
    [JsonPropertyName("revived_at")] public string RevivedAt { get; set; } = "";
    [JsonIgnore] public bool IsDeleted => string.CompareOrdinal(DeletedAt, RevivedAt) > 0;
    [JsonIgnore] public string LastEventAt => IsDeleted ? DeletedAt : RevivedAt;
}

/// <summary>Одна строка flat_list_state в выгрузке. Живым элемент считается, когда RevivedAt не
/// меньше DeletedAt — сравнение строковое, отметки в ISO-формате (см. Database.NowIso).</summary>
public class ExportedFlatListState
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("deleted_at")] public string DeletedAt { get; set; } = "";
    [JsonPropertyName("revived_at")] public string RevivedAt { get; set; } = "";
}

/// <summary>Per-category added/updated counts — drives both the "Экспортировано/Импортировано"
/// summary dialogs and the config-update banner's "Подробно" breakdown.</summary>
public class ImportCounts
{
    /// <summary>Снимок не применялся целиком: его собрала машина с версией ниже минимальной
    /// (см. ConfigService.MinAppVersion и VersionGate). Строка — версия отправителя, чтобы
    /// сообщение называло причину, а не просто «изменений нет».</summary>
    public string? QuarantinedSender { get; set; }

    public int GroupsAdded { get; set; }
    public int GroupsUpdated { get; set; }
    /// <summary>Тип шкафа, удалённый на выгружавшей машине — зеркалится так же, как подтипы и
    /// контроллеры (см. ImportHierarchyDataCore). Без этого удалённый мусорный тип возвращался с
    /// любой машины/старого JSON, которые о его удалении ещё не знали.</summary>
    public int GroupsRemoved { get; set; }
    public int GroupsSkippedDelete { get; set; }
    public int SubtypesAdded { get; set; }
    public int SubtypesUpdated { get; set; }
    public int SubtypesRemoved { get; set; }
    public int SubtypesSkippedDelete { get; set; }

    /// <summary>Сколько входящих подтипов НЕ стали заводить обратно, потому что они удалены (и
    /// удалены позже своей последней правки). Отдельный счётчик, а не молчание: человек, который
    /// третий раз удаляет «НГР 2.0», должен видеть в отчёте, что возврат прекращён, — иначе он
    /// по-прежнему не знает, сработало или нет.</summary>
    public int SubtypesSkippedResurrect { get; set; }

    /// <summary>Сколько подтипов эталонная синхронизация удалила ВМЕСТЕ С ИХ ДАННЫМИ (версии,
    /// параметры, паспорта, резервации). Отдельный счётчик, потому что это единственное место, где
    /// обмен справочником трогает данные: в отчёте такое обязано быть видно отдельной строкой, а не
    /// теряться среди «подтипов удалено».</summary>
    public int SubtypesRemovedWithData { get; set; }
    public int ControllersAdded { get; set; }
    public int ControllersUpdated { get; set; }
    public int ControllersRemoved { get; set; }
    public int ControllersSkippedDelete { get; set; }
    public int ModificationsAdded { get; set; }
    public int ModificationsUpdated { get; set; }
    /// <summary>Модификация контроллера, удалённая на выгружавшей машине — зеркалится только
    /// эталонной синхронизацией (authoritative=true), см. ImportHierarchyDataCore. В обычной
    /// синхронизации модификации остаются upsert-only, как и всегда.</summary>
    public int ModificationsRemoved { get; set; }
    /// <summary>Модификация, которую эталонный снимок хотел бы удалить, но под тем же контроллером
    /// с тем же hw_version на этой машине ещё жива локальная прошивка/резерв — оставлена (мягкий
    /// FK-предохранитель, см. ImportHierarchyDataCore).</summary>
    public int ModificationsSkippedDelete { get; set; }
    public int ManufacturersAdded { get; set; }
    public int ManufacturersRemoved { get; set; }
    /// <summary>Производитель, которого эталонный снимок хотел бы удалить, но им ещё помечен
    /// локальный файл параметров — оставлен (см. MirrorFlatListDeletions/CollectUsedManufacturers).</summary>
    public int ManufacturersSkippedDelete { get; set; }
    public int TagsAdded { get; set; }
    public int TagsRemoved { get; set; }
    /// <summary>Тег, которого эталонный снимок хотел бы удалить, но им ещё помечена локальная
    /// прошивка/файл параметров — оставлен (см. MirrorFlatListDeletions/CollectUsedTagWords).</summary>
    public int TagsSkippedDelete { get; set; }
    public int ExtensionsAdded { get; set; }
    public int ExtensionsRemoved { get; set; }
    public int ExtensionsSkippedDelete { get; set; }
    /// <summary>Тот же счётчик, что ExtensionsAdded/Removed выше, но для независимого списка
    /// расширений HMI-проектов (allowed_extensions_hmi).</summary>
    public int ExtensionsHmiAdded { get; set; }
    public int ExtensionsHmiRemoved { get; set; }
    public int ExtensionsHmiSkippedDelete { get; set; }
    /// <summary>Тот же счётчик, что ExtensionsAdded/Removed выше, но для третьего независимого
    /// списка — расширений поиска схем (allowed_extensions_schematic).</summary>
    public int ExtensionsSchematicAdded { get; set; }
    public int ExtensionsSchematicRemoved { get; set; }
    public int ExtensionsSchematicSkippedDelete { get; set; }
    public int ReservationsAdded { get; set; }
    public int ReservationsUpdated { get; set; }
    public int FwVersions { get; set; }
    /// <summary>fw_versions rows tombstone-deleted here because the incoming snapshot already had
    /// them marked deleted_at (see TombstoneFwVersion/ImportHierarchyDataCore) — mirrors
    /// SubtypesRemoved/ControllersRemoved above, just for a table that can't use plain absence to
    /// mean "deleted" (fw_versions is additive-only otherwise).</summary>
    public int FwVersionsRemoved { get; set; }
    /// <summary>Строки fw_versions, ВЕРНУВШИЕСЯ из корзины по приехавшему снимку
    /// (docs/firmware-trash.md). Отдельный счётчик, а не «минус один к удалённым»: возврат —
    /// единственное событие, которое отменяет удаление, и в отчёте синхронизации его видно
    /// отдельной строкой не зря — человек должен понимать, что на его машине прошивка снова
    /// появилась, и почему.</summary>
    public int FwVersionsRestored { get; set; }
    /// <summary>Строки fw_versions, опознанные по sync_id, у которых разошёлся натуральный ключ, —
    /// то есть версию на машине-источнике переименовали (переписали hw) или переназначили другому
    /// контроллеру, и мы применили это НА МЕСТЕ вместо того, чтобы завести рядом дубликат (см.
    /// ImportHierarchyDataCore). Отдельно от FwVersions: это правка тождества строки, а не её
    /// содержимого, и в отчёте синхронизации её полезно видеть отдельно.</summary>
    public int FwVersionsRenamed { get; set; }
    public int ParamFiles { get; set; }
    /// <summary>Записи файлов параметров, снятые (архивированные) здесь по входящему тумбстоуну либо
    /// вычищенные эталонной синхронизацией как отсутствующие в полном снимке отправителя. Полный
    /// аналог FwVersionsRemoved — до появления sync_id у param_files удаление между машинами не
    /// разъезжалось вовсе.</summary>
    public int ParamFilesRemoved { get; set; }
    /// <summary>Файлы параметров, у которых входящий снимок обновил дату загрузки/описание/теги —
    /// раньше уже совпавшая строка не обновлялась никогда (импорт был строго «только добавлять»).</summary>
    public int ParamFilesUpdated { get; set; }
    /// <summary>Шаблоны паспортов шкафов: заведённые здесь по входящему снимку / снятые по входящему
    /// тумбстоуну (или эталонной синхронизацией) / обновлённые (дата, описание, теги). Полные аналоги
    /// трёх счётчиков ParamFiles* выше — таблица устроена так же.</summary>
    public int Passports { get; set; }
    public int PassportsRemoved { get; set; }
    public int PassportsUpdated { get; set; }
    public int AppUsersAdded { get; set; }
    public int AppUsersUpdated { get; set; }

    /// <summary>Доп. материалы прошивок: заведённые здесь по входящему снимку / снятые по входящему
    /// тумбстоуну / обновлённые (вид, комментарий). Полные аналоги трёх счётчиков ParamFiles* выше —
    /// секция устроена так же (аддитивно + тумбстоун).</summary>
    public int FwAttachmentsAdded { get; set; }
    public int FwAttachmentsRemoved { get; set; }
    public int FwAttachmentsUpdated { get; set; }
    /// <summary>Виды доп. материалов, добавленные/убранные в справочнике входящим снимком — тот же
    /// LWW-механизм, что у тегов и производителей (ImportFlatList).</summary>
    public int ExecutionsAdded { get; set; }
    public int ExecutionsRemoved { get; set; }

    /// <summary>Исполнения шкафов (новая модель) — тот же LWW-механизм по ключу
    /// «группа/подтип|исполнение».</summary>
    public int SubtypeExecutionsAdded { get; set; }
    public int SubtypeExecutionsRemoved { get; set; }

    public int OnDemandWordsAdded { get; set; }
    public int OnDemandWordsRemoved { get; set; }

    public int EmailRulesAdded { get; set; }
    public int EmailRulesRemoved { get; set; }

    public int AttachmentKindsAdded { get; set; }
    public int AttachmentKindsRemoved { get; set; }
    /// <summary>Вид, который эталонный снимок хотел бы убрать, но им ещё помечено локальное вложение —
    /// оставлен (мягкий предохранитель, см. MirrorFlatListDeletions).</summary>
    public int AttachmentKindsSkippedDelete { get; set; }

    /// <summary>Таблицы параметров ПЧ/УПП: заведённые здесь по входящему снимку / снятые по входящему
    /// тумбстоуну / обновлённые (название, производитель). Полные аналоги трёх счётчиков
    /// FwAttachments* выше — секция устроена так же.</summary>
    public int ParamTablesAdded { get; set; }
    public int ParamTablesRemoved { get; set; }
    public int ParamTablesUpdated { get; set; }

    /// <summary>Ревизии таблиц параметров, приехавшие с чужой машины. Считаются ОТДЕЛЬНО от самих
    /// таблиц: обычный случай синхронизации — «документ у всех давно есть, приехала его новая
    /// редакция», и молчать о нём в сводке значит не сказать ничего о самом частом изменении.</summary>
    public int ParamTableRevisionsAdded { get; set; }
    public int ParamTableRevisionsRemoved { get; set; }

    /// <summary>Группы параметров, добавленные/убранные в справочнике входящим снимком — тот же
    /// LWW-механизм, что у тегов, производителей и видов доп. материалов.</summary>
    public int ParamGroupsAdded { get; set; }
    public int ParamGroupsRemoved { get; set; }
    /// <summary>Группа, которую эталонный снимок хотел бы убрать, но ею ещё помечена локальная
    /// строка таблицы параметров — оставлена (тот же мягкий предохранитель, что у видов).</summary>
    public int ParamGroupsSkippedDelete { get; set; }

    /// <summary>Строк fw_versions, которые продвинуло вперёд приехавшее РЕШЕНИЕ МОДЕРАЦИИ с другой
    /// машины (см. ExportedModerationDecision / Database.ApplyModerationDecisions). Считается отдельно
    /// от FwVersions/FwVersionsRemoved: те отражают дифф самих строк снимка, а это — узкий канал
    /// доставки решений, который работает даже когда снимок целиком собран не той машиной, что
    /// приняла решение. Входит в TotalChanges — иначе плашка «Поступили изменения» промолчала бы, и
    /// решение так и не применилось бы (Analyze выходит раньше, когда применять «нечего»).</summary>
    public int ModerationApplied { get; set; }

    /// <summary>Hierarchy rows where BOTH the local copy and the incoming one were edited since they
    /// last agreed — held back, NOT applied, NOT counted in TotalChanges (nothing was actually
    /// changed). See Database.ConflictResolution.cs — the caller checks
    /// Database.PendingHierarchyConflictCount()/GetPendingHierarchyConflicts() after a real Apply()
    /// to find out what's waiting on the operator.</summary>
    /// <summary>Прошивки, которые приём МОЛЧА не взял. Два случая, и оба раньше не оставляли
    /// вообще никакого следа: у коллеги прошивки просто не было, а сказать об этом было нечему.
    ///
    /// <see cref="FwVersionsSkippedNoParent"/> — не нашёлся подтип или контроллер, к которым запись
    /// привязана. <see cref="FwVersionsSkippedTombstone"/> — на этой машине лежит надгробие с тем же
    /// натуральным ключом (подтип+контроллер+номер), и правило «удалённое не воскрешать» отбрасывало
    /// запись, даже если это СОВСЕМ ДРУГАЯ прошивка, просто с тем же номером версии.</summary>
    public int FwVersionsSkippedNoParent { get; set; }

    /// <summary>Резервы номеров, которым не нашлось подтипа/контроллера. Отдельно от прошивок:
    /// смешивать их в одном счётчике значит врать в сводке.</summary>
    public int ReservationsSkippedNoParent { get; set; }

    /// <summary>Сколько путей переписано после переименования подтипа, приехавшего с другой
    /// машины. Ноль при обычном обмене; ненулевое значит, что здесь чинились привязки.</summary>
    public int PathsRemappedAfterRename { get; set; }

    public int FwVersionsSkippedTombstone { get; set; }

    /// <summary>Подтипы, которым приём проставил sync_id отправителя — «знакомство» двух баз.
    ///
    /// Считается отдельно и входит в TotalChanges намеренно. До этого две машины с одинаковым
    /// справочником, но своими sync_id (так бывает у всех: идентификаторы появились миграцией уже
    /// после установки) выглядели друг для друга как «у тебя пропали все подтипы, и появились
    /// какие-то новые» — приём удалял и заводил их заново. Диff получался жирным, зато машины
    /// случайно знакомились. Теперь подтипы опознаются по имени и не пересоздаются, и если
    /// знакомство не считать изменением, то Analyze решит «применять нечего», приём не запустится,
    /// sync_id так и не сойдутся — а от их совпадения зависит и перенос переименований, и
    /// зеркалирование удалений.</summary>
    public int SubtypeSyncIdsCorrelated { get; set; }

    public int ConflictsFound { get; set; }

    public int TotalChanges =>
        SeedHierarchyStatesChanged +
        GroupsAdded + GroupsUpdated + GroupsRemoved + SubtypesAdded + SubtypesUpdated + SubtypesRemoved + ControllersAdded + ControllersUpdated + ControllersRemoved +
        ModificationsAdded + ModificationsUpdated + ModificationsRemoved + ManufacturersAdded + ManufacturersRemoved + TagsAdded + TagsRemoved +
        ExtensionsAdded + ExtensionsRemoved + ExtensionsHmiAdded + ExtensionsHmiRemoved +
        ExtensionsSchematicAdded + ExtensionsSchematicRemoved +
        ReservationsAdded + ReservationsUpdated + FwVersions + FwVersionsRemoved + FwVersionsRenamed +
        SubtypeSyncIdsCorrelated +
        ParamFiles + ParamFilesRemoved + ParamFilesUpdated +
        Passports + PassportsRemoved + PassportsUpdated +
        FwAttachmentsAdded + FwAttachmentsRemoved + FwAttachmentsUpdated +
        AttachmentKindsAdded + AttachmentKindsRemoved +
        OnDemandWordsAdded + OnDemandWordsRemoved +
        EmailRulesAdded + EmailRulesRemoved +
        ExecutionsAdded + ExecutionsRemoved +
        SubtypeExecutionsAdded + SubtypeExecutionsRemoved +
        ParamTablesAdded + ParamTablesRemoved + ParamTablesUpdated +
        ParamTableRevisionsAdded + ParamTableRevisionsRemoved +
        ParamGroupsAdded + ParamGroupsRemoved +
        AppUsersAdded + AppUsersUpdated + ModerationApplied;

    public int SeedHierarchyStatesChanged { get; set; }
}
