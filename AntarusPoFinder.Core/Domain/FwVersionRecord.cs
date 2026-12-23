using System.Collections.Generic;

namespace AntarusPoFinder.Core.Domain;

/// <summary>A row of the fw_versions table — one uploaded firmware version.</summary>
public class FwVersionRecord
{
    public int? Id { get; set; }
    public int SubtypeId { get; set; }
    public int ControllerId { get; set; }
    public int EqPrefix { get; set; }
    public int SubPrefix { get; set; }
    public int HwVersion { get; set; }
    public int SwVersion { get; set; }
    public string DtStr { get; set; } = "";
    public string VersionRaw { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayVersion => FirmwareNaming.CopyableVersionName(VersionRaw, IsOpc, RequestNum, CabinetSn);
    public string Filename { get; set; } = "";

    /// <summary>Имя файла, каким его принесли на загрузку (столбец fw_versions.source_name). На диск
    /// файл ложится переименованным в номер версии, поэтому исходное название больше взять неоткуда —
    /// а именно по нему прошивку опознаёт тот, кто её собрал. Пусто у версий, загруженных до
    /// появления столбца.</summary>
    public string SourceName { get; set; } = "";

    /// <summary>Полный путь к исходному файлу прошивки в старой раскладке диска
    /// (столбец fw_versions.source_path). Нужен, чтобы от карточки можно было одним переходом
    /// попасть туда, где прошивка лежит у своего автора, — по одному имени её пришлось бы искать
    /// по сетевой папке руками. Пусто — исходник не найден или его и не было.</summary>
    public string SourcePath { get; set; } = "";

    /// <summary>Когда последний раз правили «откуда прошивка» — исходное название или автора.
    /// По ней обмен решает, чьё значение свежее (см. Database.cs, origin_changed_at).</summary>
    public string OriginChangedAt { get; set; } = "";

    /// <summary>Когда файл прошивки переименовали на диске (fw_versions.filename_changed_at). По ней
    /// обмен решает, чьё имя свежее: файл лежит в общей папке версии, а переименовывает его
    /// операция над диском на одной машине. Пусто — имя не меняли, и тогда обмен его не трогает.</summary>
    public string FilenameChangedAt { get; set; } = "";
    public string DiskPath { get; set; } = "";
    public string LocalPath { get; set; } = "";
    public string Description { get; set; } = "";
    public string Changelog { get; set; } = "";
    public List<string> LaunchTypes { get; set; } = new();
    public string IoMapPath { get; set; } = "";
    public string InstructionsPath { get; set; } = "";
    /// <summary>Optional Modbus register map — same shallow-copy/optional-attachment pattern as
    /// IoMapPath, kept as an independent slot for the same reason (browsed/cleared separately).</summary>
    public string ModbusMapPath { get; set; } = "";
    /// <summary>Optional second project — some controllers (e.g. Segnetics) ship a PLC file
    /// (.psl/.lfs, the main Filename/DiskPath above) plus a separate HMI project (.fsprj) with its
    /// own resources; kept as an independent optional slot rather than folded into DiskPath so the
    /// two can be uploaded, browsed and cleared separately (mirrors IoMapPath/InstructionsPath).</summary>
    public string HmiPath { get; set; } = "";
    /// <summary>When the main upload is a folder without a recognizable firmware extension inside
    /// (drivers/support files alongside the real executable), the operator picks which file in the
    /// folder is the one to actually run — recorded here purely for display, never used for copying
    /// (the whole folder is always copied, see UploadView.Upload_Click).</summary>
    public string ExecutableHint { get; set; } = "";
    /// <summary>Same as ExecutableHint but for HmiPath when it's a folder.</summary>
    public string HmiExecutableHint { get; set; } = "";
    public bool IsOpc { get; set; }
    public string RequestNum { get; set; } = "";
    /// <summary>Заводской SN шкафа — отдельно от RequestNum, т.к. для нестандартных (ОПЦ) прошивок
    /// одни наладчики идентифицируют экземпляр по SN шкафа, другие по номеру заявки; оба поля
    /// необязательны и независимы (см. переписку "Предложение по актуализации наименования прошивок").</summary>
    public string CabinetSn { get; set; } = "";
    public bool Archived { get; set; }
    public string UploadDate { get; set; } = "";
    public string Tags { get; set; } = "";
    public int? AuthorId { get; set; }

    /// <summary>Имя того, кто загрузил прошивку (столбец fw_versions.author_name). Дублирует
    /// AuthorId строкой намеренно: таблица users локальна для машины, и по id у коллеги автора не
    /// найти — та же причина, по которой журнал модерации возит автора текстом. Пусто у версий,
    /// заведённых до появления столбца.</summary>
    public string AuthorName { get; set; } = "";
    public string Status { get; set; } = "active";
    public bool Released { get; set; }
    /// <summary>Оператор вручную закрепил эту версию «текущей» в её hw-группе (подтип+контроллер+hw),
    /// в обход обычного правила «текущая = версия с максимальным sw_version» — см. FwHistoryStatus.
    /// Database.SetFwVersionManualCurrent гарантирует, что в одной hw-группе отмечена не более чем
    /// одна версия.</summary>
    public bool ManualCurrent { get; set; }

    /// <summary>Переносимый идентификатор строки для синхронизации между машинами (см. столбец
    /// fw_versions.sync_id в Database.cs). Пустой при обычном заведении версии — его подставляет сама
    /// Database.AddFwVersion; заполняется снаружи только импортом общего конфига, чтобы одна и та же
    /// прошивка осталась одной строкой на всех машинах.</summary>
    public string SyncId { get; set; } = "";

    /// <summary>sync_id ИСХОДНОЙ версии, если эта запись — её копия под другой подтип шкафа
    /// (столбец fw_versions.copy_of). Пусто у обычной загрузки.
    ///
    /// Копия — самостоятельная версия: своя папка, свои файлы, свой номер с префиксом своего подтипа
    /// (см. FirmwareSubtypeLinkService). Общего disk_path, по которому копии опознавались во времена
    /// ярлыков, у неё нет, а знать «это та же самая сборка» нужно: чтобы не предлагать скопировать
    /// туда же второй раз и чтобы решение модерации выпускало всю родню разом. Ссылка идёт на
    /// sync_id, а не на id, потому что переживает синхронизацию: у коллеги id другой.</summary>
    public string CopyOf { get; set; } = "";

    /// <summary>Имя КОНФИГУРАЦИИ шкафа (столбец fw_versions.config_name). Пусто — обычная запись
    /// прошивки; непусто — заранее заготовленный вариант той же самой прошивки под конкретную
    /// комплектацию шкафа: файлы на диске те же (общий disk_path и version_raw), отличается только
    /// набор тегов, то есть названия шкафов, по которым эта конфигурация находится поиском. См.
    /// FirmwareConfigService.</summary>
    public string ConfigName { get; set; } = "";

    /// <summary>ИСПОЛНЕНИЕ прошивки (столбец fw_versions.execution): '' — обычная прошивка, непустое —
    /// одна из нескольких ОДНОВРЕМЕННО актуальных прошивок этого же шкафа, отличающихся комплектацией
    /// («3 насоса», «ПЧ Danfoss»). В отличие от ConfigName это САМОСТОЯТЕЛЬНАЯ прошивка — свои файлы,
    /// своя папка, свой номер; версии разных исполнений друг друга не заменяют и в выдаче стоят рядом.
    /// См. FwExecution.</summary>
    public string Execution { get; set; } = "";

    // Populated by joins for display purposes (not stored on this table).
    /// <summary>Принадлежность реальной очереди модерации, вычисленная запросом очереди при чтении
    /// поискового снимка. Не равна !Released: заменённые версии и конфигурации не стоят в очереди.
    /// Не хранится в БД и не передаётся обменом.</summary>
    public bool IsOnModeration { get; set; }

    /// <summary>Тип шкафа, которому принадлежит подтип версии — нужен фильтру поиска по типу шкафа
    /// (Database.SearchFwVersionsByTokens): подтип у версии свой, а тип берётся через него.</summary>
    public int GroupId { get; set; }
    public string GroupName { get; set; } = "";
    public string SubtypeName { get; set; } = "";
    internal bool SubtypeHidden { get; set; }
    public string SubtypeFolder { get; set; } = "";
    public string CtrlName { get; set; } = "";

    /// <summary>Виды, комментарии и имена файлов доп. материалов этой версии, склеенные в одну строку
    /// для ПОИСКА (см. FwAttachment и Database.Search.cs). Заполняется только снимком поиска, как и
    /// названия выше: в самой таблице fw_versions этого поля нет — вложения живут отдельной таблицей.
    /// Без него «краткое руководство для наладчика», написанное человеком в комментарии к файлу,
    /// поиском бы не находилось, а ради этого комментарий и пишут.</summary>
    public string AttachmentsText { get; set; } = "";
}
