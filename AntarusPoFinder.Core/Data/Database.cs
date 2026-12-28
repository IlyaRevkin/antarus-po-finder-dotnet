using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Infrastructure;
using Microsoft.Data.Sqlite;

namespace AntarusPoFinder.Core.Data;

/// <summary>
/// SQLite-backed store for the hierarchy/firmware data model. Reuses the same po_finder.db
/// file and table names as the original Python app — only the legacy rules/versions/templates
/// tables (unused by any live feature) are left untouched, never created or migrated here.
/// </summary>
public partial class Database : IDisposable
{
    private readonly SqliteConnection _conn;
    public string DataSourcePath => _conn.DataSource;

    // Для пакетной модерации нужна уже подготовленная база. Обычное открытие создало бы
    // пустую базу при опечатке в пути и запустило бы миграции ещё до показа плана.
    public static Database OpenExisting(string dbPath, bool readOnly = true) =>
        new Database(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(dbPath),
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            ForeignKeys = true,
            Pooling = false
        });

    // Снимок учитывает и подтверждённые записи в WAL. Копирование одного файла .db
    // их потеряло бы, а для предварительного просмотра не нужен временный файл.
    public static Database OpenMemorySnapshot(string dbPath)
    {
        using var source = OpenExisting(dbPath);
        var copy = new Database(new SqliteConnectionStringBuilder { DataSource = ":memory:", Pooling = false });
        try
        {
            source._conn.BackupDatabase(copy._conn);
            // МИГРАЦИИ НА СНИМКЕ ОБЯЗАТЕЛЬНЫ. Снимок повторяет схему файла как есть, а читают его
            // инструменты, собранные из СЕГОДНЯШНЕГО кода: они ждут сегодняшних колонок. База,
            // которую последний раз открывала прежняя версия программы (чужой профиль, резервная
            // копия, --db на что угодно), колонки не имеет, и чтение падает с «внутренней ошибкой»
            // на каждом запросе — так агент каталога отказывал на базе рабочей 3.2.5. Снимок живёт
            // в памяти, файл на диске миграция не трогает.
            copy.Migrate();
            return copy;
        }
        catch
        {
            copy.Dispose();
            throw;
        }
    }

    private Database(SqliteConnectionStringBuilder settings)
    {
        _conn = new SqliteConnection(settings.ToString());
        try { _conn.Open(); }
        catch
        {
            _conn.Dispose();
            throw;
        }
    }

    public Database(string dbPath)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // ОТКРЫТИЕ БАЗЫ — в журнал, и удачное тоже. Первая строка каждого сеанса отвечает на
        // вопрос, который иначе выясняют по телефону: ТА ЛИ это база. Профилей у программы
        // бывает два (стабильная и бета ставятся рядом, см. AppIdentity), плюс изолированный
        // профиль прогонов, и «у меня не видно прошивок» не раз оказывалось «открыта не та».
        // Заодно видно время: база на сетевом диске открывается секундами, и это тоже диагноз.
        var started = DateTime.Now;
        try
        {
            _conn = new SqliteConnection($"Data Source={dbPath}");
            _conn.Open();

            using (var pragma = _conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON;";
                pragma.ExecuteNonQuery();
            }

            Migrate();
        }
        catch (Exception ex)
        {
            // Записать и бросить дальше: без базы программе делать нечего, и притворяться, что
            // всё в порядке, нельзя. Но падение «не открылась база» обязано попасть в журнал
            // здесь — выше его увидит только общий обработчик, которому уже не известно, ЧТО
            // именно открывали.
            Services.AppLog.Error(Services.AppLog.AreaDb, $"база {dbPath} не открылась", ex);
            throw;
        }

        Services.AppLog.Debug(Services.AppLog.AreaDb,
            $"база открыта: {dbPath}, {(int)(DateTime.Now - started).TotalMilliseconds} мс");
    }

    private void Migrate()
    {
        // Проверяем схему ДО CREATE TABLE: отсутствие пароля в рабочей базе не означает
        // первую установку. Даже пустой заранее созданный файл SQLite может быть новой базой.
        var isNewDatabase = ExecuteScalar(
            "SELECT 1 FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' LIMIT 1") is null;
        Exec("""
             CREATE TABLE IF NOT EXISTS equipment_groups (
                 id         INTEGER PRIMARY KEY AUTOINCREMENT,
                 name       TEXT    UNIQUE NOT NULL,
                 prefix     INTEGER NOT NULL DEFAULT 0,
                 sort_order INTEGER NOT NULL DEFAULT 0
             );

             CREATE TABLE IF NOT EXISTS equipment_subtypes (
                 id          INTEGER PRIMARY KEY AUTOINCREMENT,
                 group_id    INTEGER NOT NULL REFERENCES equipment_groups(id) ON DELETE CASCADE,
                 name        TEXT    NOT NULL,
                 prefix      INTEGER NOT NULL DEFAULT 0,
                 folder_name TEXT    NOT NULL,
                 sort_order  INTEGER NOT NULL DEFAULT 0,
                 UNIQUE(group_id, name)
             );

             CREATE TABLE IF NOT EXISTS controller_models (
                 id         INTEGER PRIMARY KEY AUTOINCREMENT,
                 name       TEXT    UNIQUE NOT NULL,
                 prefix     INTEGER NOT NULL DEFAULT 0,
                 sort_order INTEGER NOT NULL DEFAULT 0
             );

             CREATE TABLE IF NOT EXISTS controller_modifications (
                 id            INTEGER PRIMARY KEY AUTOINCREMENT,
                 controller_id INTEGER NOT NULL REFERENCES controller_models(id) ON DELETE CASCADE,
                 display_name  TEXT    NOT NULL,
                 hw_version    INTEGER NOT NULL,
                 sort_order    INTEGER NOT NULL DEFAULT 0,
                 description   TEXT    NOT NULL DEFAULT '',
                 UNIQUE(controller_id, display_name)
             );

             CREATE TABLE IF NOT EXISTS fw_versions (
                 id                INTEGER PRIMARY KEY AUTOINCREMENT,
                 subtype_id        INTEGER REFERENCES equipment_subtypes(id),
                 controller_id     INTEGER REFERENCES controller_models(id),
                 eq_prefix         INTEGER NOT NULL DEFAULT 0,
                 sub_prefix        INTEGER NOT NULL DEFAULT 0,
                 hw_version        INTEGER NOT NULL DEFAULT 0,
                 sw_version        INTEGER NOT NULL DEFAULT 0,
                 dt_str            TEXT    NOT NULL DEFAULT '',
                 version_raw       TEXT    NOT NULL DEFAULT '',
                 filename          TEXT    NOT NULL DEFAULT '',
                 disk_path         TEXT    NOT NULL DEFAULT '',
                 local_path        TEXT    NOT NULL DEFAULT '',
                 description       TEXT    NOT NULL DEFAULT '',
                 changelog         TEXT    NOT NULL DEFAULT '',
                 launch_types      TEXT    NOT NULL DEFAULT '[]',
                 io_map_path       TEXT    NOT NULL DEFAULT '',
                 instructions_path TEXT    NOT NULL DEFAULT '',
                 hmi_path              TEXT NOT NULL DEFAULT '',
                 executable_hint       TEXT NOT NULL DEFAULT '',
                 hmi_executable_hint   TEXT NOT NULL DEFAULT '',
                 modbus_map_path       TEXT NOT NULL DEFAULT '',
                 is_opc            INTEGER NOT NULL DEFAULT 0,
                 request_num       TEXT    NOT NULL DEFAULT '',
                 cabinet_sn        TEXT    NOT NULL DEFAULT '',
                 archived          INTEGER NOT NULL DEFAULT 0,
                 upload_date       TEXT    NOT NULL,
                 tags              TEXT    NOT NULL DEFAULT '',
                 author_id         INTEGER REFERENCES users(id),
                 status            TEXT    NOT NULL DEFAULT 'active',
                 released          INTEGER NOT NULL DEFAULT 0,
                 manual_current    INTEGER NOT NULL DEFAULT 0,
                 -- Переносимый идентификатор строки для синхронизации между машинами — см.
                 -- EnsureColumnsExist ниже (там же ALTER TABLE для уже существующих баз).
                 sync_id           TEXT    NOT NULL DEFAULT '',
                 -- Имя КОНФИГУРАЦИИ шкафа: '' — обычная запись прошивки, непустое — заранее
                 -- заготовленный вариант той же самой прошивки. См. EnsureColumnsExist ниже.
                 config_name       TEXT    NOT NULL DEFAULT '',
                 -- sync_id исходной версии, если эта запись — её копия под другой подтип шкафа.
                 -- '' у обычной загрузки. См. EnsureColumnsExist ниже.
                 copy_of           TEXT    NOT NULL DEFAULT '',
                 -- ИСПОЛНЕНИЕ прошивки: '' — обычная, непустое — одна из нескольких одновременно
                 -- актуальных прошивок одного шкафа. См. FwExecution и EnsureColumnsExist ниже.
                 execution         TEXT    NOT NULL DEFAULT '',
                 -- ИСХОДНОЕ имя файла, каким его принесли на загрузку. См. EnsureColumnsExist ниже.
                 source_name       TEXT    NOT NULL DEFAULT '',
                 -- ИМЯ АВТОРА прошивки строкой — переносимое, в отличие от author_id. См. ниже.
                 author_name       TEXT    NOT NULL DEFAULT ''
             );

             CREATE TABLE IF NOT EXISTS param_manufacturers (
                 id         INTEGER PRIMARY KEY AUTOINCREMENT,
                 name       TEXT UNIQUE NOT NULL,
                 sort_order INTEGER NOT NULL DEFAULT 0
             );

             CREATE TABLE IF NOT EXISTS param_files (
                 id           INTEGER PRIMARY KEY AUTOINCREMENT,
                 subtype_id   INTEGER REFERENCES equipment_subtypes(id),
                 manufacturer TEXT    NOT NULL DEFAULT '',
                 filename     TEXT    NOT NULL,
                 disk_path    TEXT    NOT NULL,
                 description  TEXT    NOT NULL DEFAULT '',
                 upload_date  TEXT    NOT NULL DEFAULT '',
                 archived     INTEGER NOT NULL DEFAULT 0,
                 tags         TEXT    NOT NULL DEFAULT '',
                 -- Стабильный GUID строки для синхронизации между машинами (см. EnsureColumnsExist).
                 sync_id      TEXT    NOT NULL DEFAULT ''
             );

             -- Шаблоны паспортов шкафов. Отдельная таблица, а не вложение прошивки: паспорт
             -- описывает ШКАФ, и у части шкафов прошивки нет вовсе — тогда паспорт единственная
             -- запись, по которой этот шкаф вообще находится поиском. Устройство дословно как у
             -- param_files выше (sync_id + archived-тумбстоун), см. Database.Passports.cs.
             CREATE TABLE IF NOT EXISTS passports (
                 id          INTEGER PRIMARY KEY AUTOINCREMENT,
                 subtype_id  INTEGER REFERENCES equipment_subtypes(id),
                 name        TEXT    NOT NULL DEFAULT '',
                 filename    TEXT    NOT NULL DEFAULT '',
                 disk_path   TEXT    NOT NULL DEFAULT '',
                 description TEXT    NOT NULL DEFAULT '',
                 upload_date TEXT    NOT NULL DEFAULT '',
                 archived    INTEGER NOT NULL DEFAULT 0,
                 tags        TEXT    NOT NULL DEFAULT '',
                 sync_id     TEXT    NOT NULL DEFAULT ''
             );

             -- Доп. материалы версии прошивки: краткое руководство для наладчика, специфика работы
             -- объекта, прошивка ПЛК от поставщика и всё прочее, что нужно рядом с программой. Список,
             -- а не три-четыре поля в fw_versions рядом с картами: набор таких файлов заранее не
             -- известен, и следующий по счёту вид не должен требовать нового релиза (см. FwAttachment).
             -- deleted_at — тумбстоун: таблица аддитивная (у каждой машины бывают свои вложения),
             -- поэтому «строки нет в снимке» никогда не значит «удалили», ровно как у fw_versions.
             -- ON DELETE CASCADE: явное жёсткое удаление строки прошивки (Database.DeleteFwVersion)
             -- не должно падать на FOREIGN KEY constraint — вложения уходят вместе с ней.
             CREATE TABLE IF NOT EXISTS fw_attachments (
                 id            INTEGER PRIMARY KEY AUTOINCREMENT,
                 fw_version_id INTEGER NOT NULL REFERENCES fw_versions(id) ON DELETE CASCADE,
                 filename      TEXT    NOT NULL DEFAULT '',
                 disk_path     TEXT    NOT NULL DEFAULT '',
                 kind          TEXT    NOT NULL DEFAULT '',
                 comment       TEXT    NOT NULL DEFAULT '',
                 added_by      TEXT    NOT NULL DEFAULT '',
                 added_at      TEXT    NOT NULL DEFAULT '',
                 deleted_at    TEXT    NOT NULL DEFAULT '',
                 sync_id       TEXT    NOT NULL DEFAULT '',
                 updated_at    TEXT    NOT NULL DEFAULT ''
             );

             -- Справочник видов доп. материалов — такой же плоский список, как param_manufacturers/
             -- tags выше, и синхронизируется тем же LWW-механизмом через flat_list_state. Стартовый
             -- набор заводит разовая миграция SeedFwAttachmentKindsOnce (сид «пока таблица пуста» до
             -- установленных копий не доезжает).
             -- Справочник исполнений: см. Database.Executions.cs. Ведётся отдельно от самих
             -- прошивок, чтобы исполнение можно было завести ДО первой загрузки.
             CREATE TABLE IF NOT EXISTS fw_executions (
                 name       TEXT PRIMARY KEY,
                 sort_order INTEGER NOT NULL DEFAULT 0,
                 -- Неактивное исполнение не предлагается при загрузке, но у уже загруженных
                 -- прошивок остаётся: это пометка линейки (см. EnsureColumnsExist).
                 active     INTEGER NOT NULL DEFAULT 1,
                 created_at TEXT NOT NULL DEFAULT ''
             );

             -- ИСПОЛНЕНИЯ ПОДТИПА ШКАФА — справочник «какие исполнения у этого шкафа бывают»
             -- (docs/firmware-executions.md, решение от 04.11.2026). Это НЕ то же самое, что
             -- fw_executions выше: тот справочник — общий список пометок на ОТДЕЛЬНЫХ прошивках
             -- (прежняя модель, где исполнение = своя версия со своим номером). Здесь же исполнение
             -- это папка внутри версии, номер один на всех, и список привязан к шкафу: у ПЖ бывает
             -- «3 насоса», а у КПЧ было и перестало.
             --
             -- Почему отдельная таблица, а не столбец/фильтр над fw_executions: прежние записи
             -- трогать нельзя (у них свои номера и свои файлы, машина не знает, какие из них на
             -- самом деле одна прошивка), а новая модель обязана работать рядом с ними.
             --
             -- Почему список ведётся, а не выводится из папок на диске: иначе «не успели
             -- пересобрать» и «больше так не выпускаем» выглядят одинаково, а это разные вещи —
             -- в первом случае надо выдать базовую сборку с пометкой, во втором не предлагать
             -- исполнение вовсе. Удаление здесь — явное действие человека.
             CREATE TABLE IF NOT EXISTS fw_subtype_executions (
                 subtype_id INTEGER NOT NULL REFERENCES equipment_subtypes(id) ON DELETE CASCADE,
                 name       TEXT    NOT NULL,
                 sort_order INTEGER NOT NULL DEFAULT 0,
                 created_at TEXT    NOT NULL DEFAULT '',
                 PRIMARY KEY (subtype_id, name)
             );

             -- Слова-исключения поиска: см. Database.SearchWords.cs.
             CREATE TABLE IF NOT EXISTS search_on_demand_words (
                 name       TEXT PRIMARY KEY,
                 sort_order INTEGER NOT NULL DEFAULT 0
             );

             -- Правила дублирования уведомлений на почту (бета). Строка — «категория|адрес»,
             -- пустая категория означает «всё подряд». Одним текстовым ключом, а не двумя столбцами,
             -- чтобы правила ездили между машинами тем же самым механизмом плоских списков, что и теги со
             -- словами-исключениями — вместе с надгробиями, то есть с разъезжающимися удалениями. Забытое
             -- правило, ожившее с чужой машины, — это письма тому, кто от них уже отписался.
             CREATE TABLE IF NOT EXISTS email_rules (
                 name       TEXT PRIMARY KEY,
                 sort_order INTEGER NOT NULL DEFAULT 0
             );

             CREATE TABLE IF NOT EXISTS fw_attachment_kinds (
                 name       TEXT PRIMARY KEY COLLATE NOCASE,
                 sort_order INTEGER NOT NULL DEFAULT 0
             );

             -- Справочник ГРУПП параметров ПЧ/УПП: «Основные настройки», «Двигатель», «Сброс до
             -- заводских». Устройство дословно как у fw_attachment_kinds выше, и порядок здесь —
             -- главное содержимое, а не украшение (см. ParamGroupCatalog). Стартовый набор кладёт
             -- разовая миграция SeedParamGroupsOnce.
             -- ⚠️ COLLATE NOCASE тут стоит для латиницы и только для неё: все группы кириллические,
             -- а NOCASE у SQLite кириллицу не сворачивает, поэтому регистр сводится в .NET
             -- (AddParamGroup/DeleteParamGroup) — см. CLAUDE.md.
             CREATE TABLE IF NOT EXISTS param_groups (
                 name       TEXT PRIMARY KEY COLLATE NOCASE,
                 sort_order INTEGER NOT NULL DEFAULT 0
             );

             -- ТАБЛИЦА ПАРАМЕТРОВ ПЧ/УПП — собственный документ программы вместо блокнота (см.
             -- Domain/ParamTable.cs). Привязан к ФАЙЛУ параметров на диске (disk_path + filename), а
             -- НЕ внешним ключом на param_files.id, и это принципиально: у одного файла в param_files
             -- по строке на каждый привязанный подтип шкафа (см. ParamFileLinkService), и ключ на id
             -- размножил бы документ по числу подтипов. Сравнение путей и имён — через FileKey.
             CREATE TABLE IF NOT EXISTS param_tables (
                 id           INTEGER PRIMARY KEY AUTOINCREMENT,
                 disk_path    TEXT NOT NULL DEFAULT '',
                 filename     TEXT NOT NULL DEFAULT '',
                 name         TEXT NOT NULL DEFAULT '',
                 manufacturer TEXT NOT NULL DEFAULT '',
                 created_at   TEXT NOT NULL DEFAULT '',
                 updated_at   TEXT NOT NULL DEFAULT '',
                 deleted_at   TEXT NOT NULL DEFAULT '',
                 sync_id      TEXT NOT NULL DEFAULT '',
                 -- Теги документа — ровно как param_files.tags и fw_versions.tags: строкой через
                 -- разделитель (TagString), а не отдельной таблицей связей. По ним документ
                 -- находится поиском, и ими же он отбирается в списке.
                 tags         TEXT NOT NULL DEFAULT '',
                 -- Подтипы шкафов СВОБОДНОЙ таблицы (у которой нет файла) — местные id через
                 -- запятую. У таблицы при файле привязка выводится из param_files и это поле пусто:
                 -- см. Domain/ParamTable.cs, ParamTableBinding.
                 subtype_ids  TEXT NOT NULL DEFAULT ''
             );

             -- Произвольные столбцы документа сверх обязательных семи. Отдельной таблицей, а не
             -- ALTER TABLE на каждый новый столбец: «столбцы должны добавляться» — требование
             -- владельца, и упереть его в выпуск новой версии программы значит его не выполнить.
             -- col_key: неизменяемый ключ столбца, им же помечено содержимое в param_table_rows.extra.
             -- Разведён с заголовком ради переименования: строки ревизии неизменяемы, и будь
             -- содержимое помечено заголовком, переименование опустошило бы столбец во всех прежних
             -- ревизиях (см. Domain/ParamTable.cs, ParamTableColumn.Key).
             CREATE TABLE IF NOT EXISTS param_table_columns (
                 id         INTEGER PRIMARY KEY AUTOINCREMENT,
                 table_id   INTEGER NOT NULL REFERENCES param_tables(id) ON DELETE CASCADE,
                 col_key    TEXT NOT NULL DEFAULT '',
                 title      TEXT NOT NULL DEFAULT '',
                 sort_order INTEGER NOT NULL DEFAULT 0,
                 updated_at TEXT NOT NULL DEFAULT '',
                 deleted_at TEXT NOT NULL DEFAULT ''
             );

             -- Ревизия документа — СНИМОК всей таблицы целиком, а не дельта: конфиг ездит между
             -- машинами с пропусками и не по порядку, и цепочка дельт у получателя не соберётся.
             -- summary считает программа (ParamTableDiff), reason пишет человек — см. ParamTableRevision.
             CREATE TABLE IF NOT EXISTS param_table_revisions (
                 id         INTEGER PRIMARY KEY AUTOINCREMENT,
                 table_id   INTEGER NOT NULL REFERENCES param_tables(id) ON DELETE CASCADE,
                 number     INTEGER NOT NULL DEFAULT 1,
                 reason     TEXT NOT NULL DEFAULT '',
                 summary    TEXT NOT NULL DEFAULT '',
                 author     TEXT NOT NULL DEFAULT '',
                 created_at TEXT NOT NULL DEFAULT '',
                 deleted_at TEXT NOT NULL DEFAULT '',
                 sync_id    TEXT NOT NULL DEFAULT '',
                 updated_at TEXT NOT NULL DEFAULT ''
             );

             -- Строки ревизии. Неизменяемые: правка заводит НОВУЮ ревизию со своим полным набором,
             -- иначе «переключение между версиями» показывало бы одно и то же.
             -- applies_when («Для ПЧ от 18,5 кВт») и applicability («Только для ПЧ №1») — РАЗНЫЕ
             -- вещи и оба свойства СТРОКИ: в исходном текстовом файле это подгруппа «-----» и блок
             -- «<<<…>>>», и свалив их в одно поле, наладчик выставит параметр не тому частотнику.
             -- Столбец назван applies_when, а не condition: последнее — зарезервированное слово в
             -- ряде диалектов SQL, и запрос к нему рано или поздно упрётся в это на ровном месте.
             CREATE TABLE IF NOT EXISTS param_table_rows (
                 id            INTEGER PRIMARY KEY AUTOINCREMENT,
                 revision_id   INTEGER NOT NULL REFERENCES param_table_revisions(id) ON DELETE CASCADE,
                 sort_order    INTEGER NOT NULL DEFAULT 0,
                 kind          TEXT NOT NULL DEFAULT 'param',
                 group_name    TEXT NOT NULL DEFAULT '',
                 code          TEXT NOT NULL DEFAULT '',
                 title         TEXT NOT NULL DEFAULT '',
                 value         TEXT NOT NULL DEFAULT '',
                 value_state   TEXT NOT NULL DEFAULT 'set',
                 factory       TEXT NOT NULL DEFAULT '',
                 unit          TEXT NOT NULL DEFAULT '',
                 description   TEXT NOT NULL DEFAULT '',
                 applicability TEXT NOT NULL DEFAULT '',
                 applies_when  TEXT NOT NULL DEFAULT '',
                 -- purpose: для чего строка нужна — «для наладки» (прогнать алгоритм) и/или «для
                 -- сервиса» (подогнать под установленный двигатель). Набор токенов через запятую,
                 -- пусто — не размечено; отбор неразмеченное НЕ прячет (см. ParamPurposes.Filter).
                 purpose       TEXT NOT NULL DEFAULT '',
                 extra         TEXT NOT NULL DEFAULT ''
             );

             CREATE TABLE IF NOT EXISTS users (
                 id            INTEGER PRIMARY KEY AUTOINCREMENT,
                 name          TEXT    NOT NULL,
                 windows_login TEXT    UNIQUE NOT NULL,
                 created_at    TEXT    NOT NULL
             );

             CREATE TABLE IF NOT EXISTS allowed_extensions (
                 ext TEXT PRIMARY KEY
             );

             -- Отдельный, независимый список разрешённых расширений для HMI-проектов (.fsprj и т.п.) —
             -- полный аналог allowed_extensions выше, но проверяется при загрузке HMI-вложения, а не
             -- основной прошивки ПЛК (см. FirmwareUploadService.Prepare).
             CREATE TABLE IF NOT EXISTS allowed_extensions_hmi (
                 ext TEXT PRIMARY KEY
             );

             -- Ещё один независимый список — расширения, которые поиск по схемам (SchematicService)
             -- считает схемой на втором диске. Раньше был захардкожен в коде (.pdf/.dwg/.dxf/.jpg/
             -- .jpeg/.png/.tif/.tiff/.bmp); теперь настраивается здесь же, в Настройки → Иерархия,
             -- тем же CRUD-механизмом, что allowed_extensions/allowed_extensions_hmi выше — так на
             -- второй диск можно завести и электронные таблицы (.xlsx/.xls), и вордовские файлы
             -- (.doc/.docx) и т.п.
             CREATE TABLE IF NOT EXISTS allowed_extensions_schematic (
                 ext TEXT PRIMARY KEY
             );

             CREATE TABLE IF NOT EXISTS settings (
                 key   TEXT PRIMARY KEY,
                 value TEXT NOT NULL DEFAULT ''
             );

             -- Когда ту или иную настройку последний раз правил ЧЕЛОВЕК на ЭТОЙ машине.
             -- Приём общего конфига (ConfigSyncService.ApplyToDatabase) писал чужое значение поверх
             -- любого своего, ничего не сравнивая, — и сохранённое оформление этикетки возвращалось
             -- к чужому в ближайшую же автоматическую подтяжку, то есть максимум через пять минут.
             -- Здесь лежит отметка времени, по которой приём отличает «моё, свежее» от «моё,
             -- устаревшее»: правка новее того экспорта, что приехал, — остаётся; старше —
             -- заменяется, как и раньше.
             --
             -- ОТДЕЛЬНОЙ ТАБЛИЦЕЙ, а не ключом в settings: settings целиком уезжает в общий конфиг
             -- (PrepareExport), и отметка «когда правили здесь» уехала бы вместе с ним, начав
             -- защищать чужие правки на чужих машинах. Таблицы синхронизация не трогает вовсе.
             CREATE TABLE IF NOT EXISTS settings_local_edits (
                 key       TEXT PRIMARY KEY,
                 edited_at TEXT NOT NULL DEFAULT ''
             );

             CREATE TABLE IF NOT EXISTS tags (
                 id   INTEGER PRIMARY KEY AUTOINCREMENT,
                 name TEXT UNIQUE NOT NULL COLLATE NOCASE
             );

             -- Отметки времени удаления/возврата для плоских списков-справочников
             -- (производители ПЧ/УПП, теги, разрешённые расширения) — см. Database.FlatLists.cs
             -- о том, почему синхронизация «зеркалом» без них теряла добавленные записи.
             CREATE TABLE IF NOT EXISTS flat_list_state (
                 kind       TEXT NOT NULL,
                 name       TEXT NOT NULL COLLATE NOCASE,
                 deleted_at TEXT NOT NULL DEFAULT '',
                 revived_at TEXT NOT NULL DEFAULT '',
                 PRIMARY KEY (kind, name)
             );

             -- Что мы в последний раз ВИДЕЛИ на хостинге — кэш наблюдений, а не источник правды
             -- (правда живёт в бакете, см. HostingSyncService). Нужен ровно для того, чтобы карточка
             -- прошивки могла показать «на хостинге ✓» мгновенно, не устраивая запрос к сети на
             -- каждую строку выдачи. Строго ЛОКАЛЬНАЯ таблица: между машинами не синхронизируется —
             -- это наблюдение конкретной машины в конкретный момент, а не решение, которое надо
             -- распространять. Ключ объекта уже латинский (TranslitMap) и в S3 регистрозависим,
             -- поэтому обычное двоичное сравнение здесь и правильное.
             -- `fingerprint` — размер и время правки файла, который мы ТУДА ОТПРАВИЛИ. Без него
             -- «догнать недостающее» решало по одному лишь факту присутствия: объект в бакете есть,
             -- значит пропускаем. Исправленная инструкция (ту же версию перезалили без ошибки) под
             -- это правило попадала целиком, и QR на наклейке продолжал открывать документ с
             -- ошибкой — ровно того и боялись.
             CREATE TABLE IF NOT EXISTS hosting_checks (
                 object_key  TEXT PRIMARY KEY,
                 present     INTEGER NOT NULL DEFAULT 0,
                 url         TEXT NOT NULL DEFAULT '',
                 checked_at  TEXT NOT NULL DEFAULT '',
                 fingerprint TEXT NOT NULL DEFAULT ''
             );

             CREATE TABLE IF NOT EXISTS fw_version_reservations (
                 id                      INTEGER PRIMARY KEY AUTOINCREMENT,
                 subtype_id              INTEGER NOT NULL REFERENCES equipment_subtypes(id),
                 controller_id           INTEGER NOT NULL REFERENCES controller_models(id),
                 hw_version              INTEGER NOT NULL DEFAULT 0,
                 version_raw             TEXT    NOT NULL DEFAULT '',
                 status                  TEXT    NOT NULL DEFAULT 'reserved',
                 reserved_by             TEXT    NOT NULL DEFAULT '',
                 reserved_at             TEXT    NOT NULL DEFAULT '',
                 fulfilled_fw_version_id INTEGER REFERENCES fw_versions(id),
                 expires_at              TEXT    NOT NULL DEFAULT ''
             );

             CREATE TABLE IF NOT EXISTS tickets (
                 id               TEXT    PRIMARY KEY,
                 ticket_type      TEXT    NOT NULL DEFAULT 'other',
                 text             TEXT    NOT NULL DEFAULT '',
                 status           TEXT    NOT NULL DEFAULT 'open',
                 created_by       TEXT    NOT NULL DEFAULT '',
                 created_by_role  TEXT    NOT NULL DEFAULT '',
                 created_at       TEXT    NOT NULL DEFAULT '',
                 updated_at       TEXT    NOT NULL DEFAULT '',
                 -- Критичность и ссылка на прошивку — только у багов прошивок, см. EnsureColumnsExist ниже.
                 severity         TEXT    NOT NULL DEFAULT '',
                 fw_sync_id       TEXT    NOT NULL DEFAULT '',
                 fw_label         TEXT    NOT NULL DEFAULT '',
                 rustdesk_id      TEXT    NOT NULL DEFAULT '',
                 machine_name     TEXT    NOT NULL DEFAULT ''
             );

             -- Переписка по тикету. Реплики только добавляются: править и удалять их нельзя, и
             -- поэтому здесь нет ни updated_at, ни надгробий — слияние между машинами сводится к
             -- объединению по id (см. TicketStorageSync).
             CREATE TABLE IF NOT EXISTS ticket_comments (
                 id           TEXT    PRIMARY KEY,
                 ticket_id    TEXT    NOT NULL,
                 author       TEXT    NOT NULL DEFAULT '',
                 author_role  TEXT    NOT NULL DEFAULT '',
                 text         TEXT    NOT NULL DEFAULT '',
                 created_at   TEXT    NOT NULL DEFAULT ''
             );

             CREATE INDEX IF NOT EXISTS idx_ticket_comments_ticket ON ticket_comments(ticket_id);

             CREATE TABLE IF NOT EXISTS ticket_sync_applied (
                 filename TEXT PRIMARY KEY
             );

             CREATE TABLE IF NOT EXISTS ticket_outbox (
                 filename TEXT PRIMARY KEY,
                 payload  TEXT NOT NULL
             );

             -- Что эта машина в последний раз видела в хранилище на хостинге по каждому тикету
             -- (см. TicketStorageSync). Машинная таблица, в общий конфиг не едет и ехать не должна:
             -- она описывает не тикеты, а состояние ОБМЕНА этой конкретной машины с бакетом.
             --   obj_key           — ключ объекта БЕЗ префикса предприятия («tickets/state/<id>.json»);
             --   remote_updated_at — updated_at тикета в том виде, в каком он лежал в бакете. По нему
             --                       решается, надо ли выкладывать своё: наше новее — выкладываем;
             --   remote_tag        — отпечаток тела (ETag, иначе время+размер). По нему решается,
             --                       надо ли СКАЧИВАТЬ: совпал — содержимое то же, что разбирали.
             -- Потеря этой таблицы не теряет данные: пустая означает «перечитать и переложить всё»,
             -- а обе операции идемпотентны.
             CREATE TABLE IF NOT EXISTS ticket_storage_seen (
                 obj_key           TEXT PRIMARY KEY,
                 ticket_id         TEXT NOT NULL DEFAULT '',
                 remote_updated_at TEXT NOT NULL DEFAULT '',
                 remote_tag        TEXT NOT NULL DEFAULT ''
             );
             CREATE TABLE IF NOT EXISTS ticket_remote_revocations (
                 object_key TEXT PRIMARY KEY NOT NULL
             );

             CREATE TABLE IF NOT EXISTS app_users (
                 id              INTEGER PRIMARY KEY AUTOINCREMENT,
                 ad_login        TEXT    UNIQUE NOT NULL COLLATE NOCASE,
                 role            TEXT    NOT NULL DEFAULT 'naladchik',
                 first_login_at  TEXT    NOT NULL DEFAULT '',
                 last_login_at   TEXT    NOT NULL DEFAULT '',
                 role_updated_at TEXT    NOT NULL DEFAULT '',
                 sync_id         TEXT    NOT NULL DEFAULT '',
                 -- Откуда роль и когда её последний раз сверяли с составом AD-групп — см.
                 -- Domain/AppUserRoleSource.cs и EnsureColumnsExist ниже (там же ALTER TABLE
                 -- для уже установленных баз: сид применяется только к НОВОЙ).
                 role_source       TEXT    NOT NULL DEFAULT '',
                 domain_checked_at TEXT    NOT NULL DEFAULT '',
                 domain_found      INTEGER NOT NULL DEFAULT 0,
                 -- Из какого домена человек входил в последний раз и когда (Domain/AppUser.cs).
                 -- Фиксация, а не настройка: это единственный способ ответить на «а другие к какому
                 -- домену относятся» про тех, чей компьютер мы спросить не можем.
                 logon_domain      TEXT    NOT NULL DEFAULT '',
                 logon_domain_at   TEXT    NOT NULL DEFAULT ''
             );

             -- Журнал явных переписываний hw модификаций контроллеров (напр. PIXEL2 044 → 1321),
             -- сделанных оператором на рабочем месте. Едет в общий конфиг как операция-переименование,
             -- чтобы каждая машина проиграла её у себя (переименовала строки/папки прошивок), а не
             -- получила дубликат из-за смены version_raw (см. Database.HwRewriteLog.cs,
             -- ExportedHwRewrite, ConfigSyncService.ReplayHwRewrites). ts — точная отметка времени
             -- (см. Database.HwRewriteLog.cs), по ней получатель применяет только ещё не проигранное.
             CREATE TABLE IF NOT EXISTS hw_rewrite_log (
                 id                 INTEGER PRIMARY KEY AUTOINCREMENT,
                 controller_sync_id TEXT    NOT NULL DEFAULT '',
                 controller_name    TEXT    NOT NULL DEFAULT '',
                 old_hw             INTEGER NOT NULL DEFAULT 0,
                 new_hw             INTEGER NOT NULL DEFAULT 0,
                 ts                 TEXT    NOT NULL DEFAULT '',
                 author             TEXT    NOT NULL DEFAULT ''
             );

             -- Журнал решений модерации, принятых на ЭТОЙ машине (вывод из модерации, архивирование,
             -- откат, удаление). Существует ради одной вещи: полный снимок на общий диск выгружает
             -- только машина администратора, поэтому решение, принятое наладчиком, физически не могло
             -- уехать к остальным. Журнал едет отдельной секцией общего конфига (moderation_decisions,
             -- см. ExportedModerationDecision) и дописывается туда узким каналом
             -- ConfigSyncService.PushFirmwareAndModerationOnly с ЛЮБОЙ машины, не трогая остальной конфиг.
             -- Прошивка адресуется переносимо (sync_id подтипа и модели контроллера + version_raw) —
             -- локальные id на машинах разные. Признаки монотонные («только вперёд»), поэтому
             -- проигрывание идемпотентно, а порядок применения решений не важен.
             CREATE TABLE IF NOT EXISTS moderation_log (
                 id                 INTEGER PRIMARY KEY AUTOINCREMENT,
                 subtype_sync_id    TEXT    NOT NULL DEFAULT '',
                 subtype_name       TEXT    NOT NULL DEFAULT '',
                 group_name         TEXT    NOT NULL DEFAULT '',
                 controller_sync_id TEXT    NOT NULL DEFAULT '',
                 controller_name    TEXT    NOT NULL DEFAULT '',
                 version_raw        TEXT    NOT NULL DEFAULT '',
                 released           INTEGER NOT NULL DEFAULT 0,
                 archived           INTEGER NOT NULL DEFAULT 0,
                 status             TEXT    NOT NULL DEFAULT '',
                 deleted_at         TEXT    NOT NULL DEFAULT '',
                 ts                 TEXT    NOT NULL DEFAULT '',
                 author             TEXT    NOT NULL DEFAULT ''
             );

             -- Журнал переносов версии прошивки на другую модель контроллера (Настройки истории →
             -- «Сменить контроллер»). Тот же смысл, что у hw_rewrite_log выше: контроллер входит в
             -- натуральный ключ синхронизации (подтип+контроллер+version_raw) И в путь папки на диске,
             -- поэтому правка только в БД у коллег выглядела бы как «удалили + завели заново» — старая
             -- строка осталась бы фантомом, новая приехала бы дублем. Событие проигрывается каждой
             -- машиной как перенос (см. ConfigSyncService.ReplayCtrlReassigns).
             CREATE TABLE IF NOT EXISTS ctrl_reassign_log (
                 id                     INTEGER PRIMARY KEY AUTOINCREMENT,
                 subtype_sync_id        TEXT NOT NULL DEFAULT '',
                 subtype_name           TEXT NOT NULL DEFAULT '',
                 group_name             TEXT NOT NULL DEFAULT '',
                 old_controller_sync_id TEXT NOT NULL DEFAULT '',
                 old_controller_name    TEXT NOT NULL DEFAULT '',
                 new_controller_sync_id TEXT NOT NULL DEFAULT '',
                 new_controller_name    TEXT NOT NULL DEFAULT '',
                 version_raw            TEXT NOT NULL DEFAULT '',
                 ts                     TEXT NOT NULL DEFAULT '',
                 author                 TEXT NOT NULL DEFAULT ''
             );

             CREATE TABLE IF NOT EXISTS layout_fallback_feedback (
                 query_key  TEXT    PRIMARY KEY,
                 yes_count  INTEGER NOT NULL DEFAULT 0,
                 no_count   INTEGER NOT NULL DEFAULT 0,
                 decision   TEXT    NOT NULL DEFAULT ''
             );

             CREATE TABLE IF NOT EXISTS ad_login_sessions (
                 ad_login    TEXT    PRIMARY KEY NOT NULL COLLATE NOCASE,
                 mode        TEXT    NOT NULL DEFAULT 'default',
                 custom_days INTEGER NOT NULL DEFAULT 0,
                 valid_until TEXT    NOT NULL DEFAULT ''
             );

             -- Per-hierarchy-row "last time this specific entity round-tripped through a successful
             -- (non-conflicting) config sync on this machine" — see Database.ConflictResolution.cs.
             -- Deliberately separate from equipment_groups.updated_at/etc: updated_at tracks the row's
             -- own last edit, this tracks the last point both sides were known to agree, which is what
             -- the conflict detector actually needs (was THIS row edited on BOTH sides since they last
             -- agreed, not just "is updated_at recent").
             CREATE TABLE IF NOT EXISTS hierarchy_sync_watermarks (
                 sync_id                  TEXT PRIMARY KEY,
                 last_synced_at           TEXT NOT NULL DEFAULT '',
                 -- Set only by Database.ResolveHierarchyConflict — the incoming.updated_at value that
                 -- was actually part of the conflict the operator just ruled on. Lets a later sync of
                 -- that SAME still-unchanged incoming snapshot be recognized as "already decided"
                 -- unambiguously, without depending on how last_synced_at's own timestamp happens to
                 -- compare (NowIso() has 1-second resolution, and a resolution can legitimately land
                 -- in the same wall-clock second as an earlier, unrelated reconcile of this row).
                 last_resolved_incoming_at TEXT NOT NULL DEFAULT ''
             );

             -- A hierarchy row held back by ImportHierarchyDataCore because both the local copy and the
             -- incoming one were edited since their last agreed watermark — see Database.
             -- ConflictResolution.cs. Survives app restarts (same reasoning as ticket_outbox) so an
             -- operator who closes the app before resolving still sees it next launch. One row per
             -- sync_id — a second detection of the same still-unresolved conflict just replaces it
             -- (INSERT OR REPLACE), it doesn't pile up duplicates.
             -- «По такому запросу обычно ставят вот эту версию» — см. Database.FwUsage.cs.
             -- Вклад ЭТОЙ машины: пишется здесь, по локальным id прошивок, и отсюда же уезжает в
             -- общий конфиг, переведённый в переносимые ключи (fw_usage_shared ниже).
             CREATE TABLE IF NOT EXISTS fw_search_usage (
                 query_key     TEXT    NOT NULL,
                 fw_version_id INTEGER NOT NULL,
                 uses          INTEGER NOT NULL DEFAULT 0,
                 -- Ручной вес прошивки под этот запрос — ОТДЕЛЬНЫЙ от uses (авто-счётчика открытий):
                 -- оператор осознанно поднимает версию в выдаче, не дожидаясь, пока частота накопится
                 -- сама, и этот вес СКЛАДЫВАЕТСЯ со счётчиком открытий, а не перезатирает его (см.
                 -- Database.FwUsage.cs SetLocalFwWeight и Database.Search.cs Rank). До этого столбца
                 -- «ручной вес» и «счётчик» были одним числом (uses), и правка веса стирала статистику.
                 weight        INTEGER NOT NULL DEFAULT 0,
                 last_used_at  TEXT    NOT NULL DEFAULT '',
                 PRIMARY KEY (query_key, fw_version_id)
             );

             -- Вклад ДРУГИХ машин в ту же статистику, приехавший через общий конфиг. Отдельная
             -- таблица, а не суммирование в fw_search_usage: чужой вклад приходит снимком целиком
             -- («у машины X по этому запросу 7 выборов»), и складывать его в общий счётчик значило бы
             -- считать одно и то же заново на каждой синхронизации. Прошивка адресуется переносимой
             -- тройкой (подтип+модель контроллера по sync_id, version_raw) — локальные id прошивок на
             -- разных машинах разные. См. Database.FwUsage.cs.
             -- КТО РАБОТАЕТ С ОБЩИМ КОНФИГОМ И НА КАКОЙ ВЕРСИИ (см. Database.SyncParticipants.cs).
             -- Почти каждая живучая беда этого года приходила от машины со старой версией, и узнать,
             -- у кого она осталась, было неоткуда: общий конфиг безличен. Теперь каждая машина
             -- подписывает свой вклад, и список видно на экране «Подключения».
             CREATE TABLE IF NOT EXISTS sync_participants (
                 origin_id    TEXT PRIMARY KEY,
                 machine_name TEXT NOT NULL DEFAULT '',
                 user_name    TEXT NOT NULL DEFAULT '',
                 app_version  TEXT NOT NULL DEFAULT '',
                 channel      TEXT NOT NULL DEFAULT '',
                 last_seen_at TEXT NOT NULL DEFAULT '',
                 blocked      INTEGER NOT NULL DEFAULT 0
             );

             -- СЕАНСЫ РАБОТЫ ПРОГРАММЫ (см. Database.AppSessions.cs, Core/Domain/AppSession.cs).
             -- Соседка таблицы выше и отвечает на другой вопрос: там строка на УСТАНОВКУ, здесь —
             -- на каждый ЗАПУСК. Нужна затем, что отключать надо не машину вообще, а конкретный
             -- работающий экземпляр: «так можно будет убивать старые версии или те кто мусор
             -- записывают».
             --
             -- ⚠️ ended_at — ПОЛЕ, А НЕ УДАЛЕНИЕ СТРОКИ. Синхронизация конфига удаления не
             -- переносит (см. CLAUDE.md), поэтому «завершить сеанс» оформлено как дописанное
             -- значение: так просьба доезжает до чужой машины обычным обменом.
             CREATE TABLE IF NOT EXISTS app_sessions (
                 session_id   TEXT PRIMARY KEY,
                 origin_id    TEXT NOT NULL DEFAULT '',
                 machine_name TEXT NOT NULL DEFAULT '',
                 user_login   TEXT NOT NULL DEFAULT '',
                 app_version  TEXT NOT NULL DEFAULT '',
                 channel      TEXT NOT NULL DEFAULT '',
                 started_at   TEXT NOT NULL DEFAULT '',
                 heartbeat_at TEXT NOT NULL DEFAULT '',
                 ended_at     TEXT NOT NULL DEFAULT '',
                 ended_by     TEXT NOT NULL DEFAULT '',
                 closed_at    TEXT NOT NULL DEFAULT ''
             );

             CREATE TABLE IF NOT EXISTS fw_usage_shared (
                 origin             TEXT    NOT NULL,
                 query_key          TEXT    NOT NULL,
                 subtype_sync_id    TEXT    NOT NULL,
                 controller_sync_id TEXT    NOT NULL,
                 version_raw        TEXT    NOT NULL,
                 uses               INTEGER NOT NULL DEFAULT 0,
                 -- Ручной вес чужой машины (см. weight в fw_search_usage). Приезжает только если та
                 -- машина включила «делиться ручным весом» (ConfigService.FwWeightShared) — иначе в
                 -- снимке приходит 0. Складывается с местным весом при чтении (GetFwUsageForQuery).
                 weight             INTEGER NOT NULL DEFAULT 0,
                 last_used_at       TEXT    NOT NULL DEFAULT '',
                 PRIMARY KEY (origin, query_key, subtype_sync_id, controller_sync_id, version_raw)
             );

             -- Обучение вопроса «это та прошивка, которую вы искали?» — ровно один ряд, ключ всегда 1.
             -- В отличие от раскладки клавиатуры решение здесь одно на всю программу, а не на каждый
             -- запрос: запрос каждый раз новый, а привычка отвечать — общая. См. Database.FwUsage.cs.
             CREATE TABLE IF NOT EXISTS fw_usage_confirm_feedback (
                 id        INTEGER PRIMARY KEY CHECK (id = 1),
                 yes_count INTEGER NOT NULL DEFAULT 0,
                 no_count  INTEGER NOT NULL DEFAULT 0,
                 decision  TEXT    NOT NULL DEFAULT ''
             );

             CREATE TABLE IF NOT EXISTS hierarchy_pending_conflicts (
                 sync_id       TEXT PRIMARY KEY,
                 entity_type   TEXT NOT NULL,
                 local_id      INTEGER NOT NULL,
                 display_label TEXT NOT NULL DEFAULT '',
                 local_json    TEXT NOT NULL,
                 incoming_json TEXT NOT NULL,
                 created_at    TEXT NOT NULL DEFAULT ''
             );

             -- Изменения справочника, накопленные этой машиной и ещё не отправленные на общий диск —
             -- см. Database.SyncPending.cs и плашку «Изменений готово к отправке» в MainWindowViewModel.
             -- Machine-local: никогда не входит в общий конфиг, не приезжает с других машин.
             CREATE TABLE IF NOT EXISTS sync_pending_changes (
                 id          INTEGER PRIMARY KEY AUTOINCREMENT,
                 ts          TEXT NOT NULL DEFAULT '',
                 author      TEXT NOT NULL DEFAULT '',
                 change_type TEXT NOT NULL DEFAULT '',
                 description TEXT NOT NULL DEFAULT ''
             );

             -- НАДГРОБИЯ ИЕРАРХИИ: что оператор удалил из справочника и когда.
             --
             -- Зачем. Удаление подтипа у других машин ПРОПУСКАЕТСЯ, если под ним там ещё лежат
             -- версии или параметры (см. Database.ConfigExchange — SubtypesSkippedDelete: стирать
             -- чужие записи по чужому снимку нельзя). Дальше та машина выгружает свой конфиг, где
             -- подтип ЖИВОЙ, и он возвращается к тому, кто его удалил. Жалоба Ильи, повторенная
             -- трижды: «всё ещё не удаляется НГР 2.0, которую заменили НГР КПЧ».
             --
             -- Надгробие разрывает этот круг: запись о факте удаления ездит в общем конфиге вместе
             -- со справочником, и входящий «живой» подтип, удалённый ПОЗЖЕ своей последней правки,
             -- обратно не заводится. Заведённый заново подтип с тем же именем получает НОВЫЙ
             -- sync_id, поэтому старое надгробие ему не мешает.
             CREATE TABLE IF NOT EXISTS hierarchy_tombstones (
                 kind       TEXT NOT NULL,            -- group | subtype
                 sync_id    TEXT NOT NULL,
                 label      TEXT NOT NULL DEFAULT '', -- для журнала и отчёта обмена, не для поиска
                 deleted_at TEXT NOT NULL DEFAULT '',
                 PRIMARY KEY (kind, sync_id)
             );

             -- Добавляющая идемпотентная миграция и для уже установленных баз.
             -- Пустой deleted_at означает снятое надгробие; дата восстановления сохраняется,
             -- чтобы старый общий конфиг не отменял ручное повторное добавление.
             CREATE TABLE IF NOT EXISTS hierarchy_seed_state (
                 kind        TEXT NOT NULL,
                 parent_name TEXT NOT NULL DEFAULT '',
                 name        TEXT NOT NULL,
                 deleted_at  TEXT NOT NULL DEFAULT '',
                 revived_at  TEXT NOT NULL DEFAULT '',
                 PRIMARY KEY (kind, parent_name, name)
             );

             -- История уведомлений (колокольчик в строке состояния) — см. Database.Notifications.cs.
             -- Раньше жила только в памяти и умирала вместе с процессом; тикет требует её сохранять.
             -- Machine-local: в общий конфиг не уезжает и с других машин не приезжает — уведомление
             -- описывает то, что случилось на ЭТОМ компьютере.
             CREATE TABLE IF NOT EXISTS notifications (
                 id         INTEGER PRIMARY KEY AUTOINCREMENT,
                 text       TEXT    NOT NULL,
                 category   TEXT    NOT NULL DEFAULT 'General',
                 created_at TEXT    NOT NULL DEFAULT '',
                 repeats    INTEGER NOT NULL DEFAULT 1,
                 is_read    INTEGER NOT NULL DEFAULT 0,
                 action     TEXT
             );

             -- QR-коды прошивок: по строке на версию, чтобы наклейку можно было показать и
             -- напечатать, когда сетевого диска под рукой нет (см. FirmwareQrCodes и
             -- Database.FwQrCodes.cs — там же разобрано, ПОЧЕМУ хранится ссылка с отпечатком, а не
             -- готовая картинка).
             --
             -- Ключ — id записи прошивки, и связь с ON DELETE CASCADE здесь не украшение: удалили
             -- версию — её QR обязан исчезнуть вместе с ней, и полагаться на то, что каждое место
             -- удаления про это вспомнит, нельзя (PRAGMA foreign_keys=ON стоит в конструкторе).
             -- sync_id рядом — только для журналов и разбора «а что это была за версия»: сам по себе
             -- ключом он быть не может, у старых записей он пустой.
             CREATE TABLE IF NOT EXISTS fw_qr_codes (
                 fw_version_id INTEGER PRIMARY KEY REFERENCES fw_versions(id) ON DELETE CASCADE,
                 sync_id       TEXT NOT NULL DEFAULT '',
                 payload       TEXT NOT NULL DEFAULT '',
                 kind          TEXT NOT NULL DEFAULT '',
                 hole          TEXT NOT NULL DEFAULT '',
                 -- Путь к документу, ИЗ КОТОРОГО собрана ссылка. Он не всегда равен
                 -- instructions_path версии: открытое окно наклейки видит живой диск и строит ссылку
                 -- на настоящий файл (папка «Инструкция» → конкретный .pdf), а фоновый проход диска
                 -- не трогает и берёт то, что записано у версии. Без этой колонки проход затирал бы
                 -- точную ссылку своей приблизительной на каждом тике.
                 source_path   TEXT NOT NULL DEFAULT '',
                 fingerprint   TEXT NOT NULL DEFAULT '',
                 built_at      TEXT NOT NULL DEFAULT ''
             );
             """);

        // Порядок важен: EnsureColumnsExist сначала — индексы строятся по колонкам, которых на старой
        // базе может ещё не быть (idx_fw_versions_sync_id по свежедобавленному fw_versions.sync_id;
        // раньше все индексируемые колонки существовали в CREATE TABLE выше с самого начала, и порядок
        // роли не играл).
        EnsureColumnsExist();
        EnsureIndexes();
        SeedHierarchyDefaults();
        SeedAllowedExtensionsDefaults();
        SeedAllowedExtensionsHmiDefaults();
        SeedAllowedExtensionsSchematicDefaults();
        SeedTagsFromExistingFwVersions();
        RunDataMigrations(isNewDatabase);
        EnsureDefaultEquipmentGroups();
        EnsureDefaultEquipmentSubtypes();
        EnsureEveryGroupHasSubtype();
        EnsureDefaultControllers();
        EnsureDefaultModifications();
        // Must run LAST: every seeding step above inserts rows with no sync_id of their own
        // (they're plain INSERTs, not the sync_id-aware Upsert* methods), so backfilling here —
        // after all seeding — is what actually gives fresh installs a sync_id on every row.
        BackfillSyncIds();
        // Same reasoning, same "run after every seeding step" placement — backfills updated_at on
        // rows the seeding above inserted with plain INSERTs (never through the Upsert*/Rename*/Add*
        // methods, which are the only places that stamp it going forward).
        BackfillHierarchyUpdatedAt();
    }

    /// <summary>Индексы по колонкам, по которым реально ищут. Без них каждая проверка «какие версии
    /// уже есть у этой пары подтип/контроллер» (а их на одну синхронизацию с диском — по числу
    /// папок контроллеров) была полным перебором таблицы; на базе наладчика с сотнями версий это
    /// та самая пауза, во время которой окно «висит». Отдельно от CREATE TABLE выше: базы у всех
    /// давно созданы, IF NOT EXISTS в CREATE TABLE их бы не тронул.</summary>
    private void EnsureIndexes() => Exec("""
        CREATE INDEX IF NOT EXISTS idx_fw_versions_subtype_ctrl ON fw_versions(subtype_id, controller_id);
        CREATE INDEX IF NOT EXISTS idx_fw_versions_version_raw  ON fw_versions(version_raw);
        CREATE INDEX IF NOT EXISTS idx_fw_versions_sync_id      ON fw_versions(sync_id);
        -- Папка версии на диске. По ней спрашивают «кто ещё ссылается на эти файлы» — на КАЖДУЮ
        -- удаляемую запись при приёме конфига (IsDiskPathSharedByOtherVersions) и на КАЖДЫЙ
        -- переименованный файл при перестройке/чистке диска (RenameFirmwareFileRecords, два UPDATE
        -- на операцию). Без индекса каждый такой вопрос — полный перебор fw_versions, а операций в
        -- этих циклах столько же, сколько версий: получается перебор в квадрате.
        CREATE INDEX IF NOT EXISTS idx_fw_versions_disk_path    ON fw_versions(disk_path);
        -- Пара «контроллер + версия железа»: по ней проверяют, можно ли удалить контроллер или его
        -- модификацию, приехавшую отсутствующей в чужом снимке (Database.ConfigExchange.cs), и
        -- ищут версии конкретной модификации. Композитный индекс работает и на один controller_id.
        CREATE INDEX IF NOT EXISTS idx_fw_versions_ctrl_hw      ON fw_versions(controller_id, hw_version);
        CREATE INDEX IF NOT EXISTS idx_param_files_subtype      ON param_files(subtype_id);
        CREATE INDEX IF NOT EXISTS idx_passports_subtype        ON passports(subtype_id);
        CREATE INDEX IF NOT EXISTS idx_fw_reservations_lookup   ON fw_version_reservations(subtype_id, controller_id, hw_version);
        CREATE INDEX IF NOT EXISTS idx_fw_search_usage_version  ON fw_search_usage(fw_version_id);
        CREATE INDEX IF NOT EXISTS idx_fw_attachments_version   ON fw_attachments(fw_version_id);
        CREATE INDEX IF NOT EXISTS idx_fw_attachments_sync_id   ON fw_attachments(sync_id);
        CREATE INDEX IF NOT EXISTS idx_fw_usage_shared_query    ON fw_usage_shared(query_key);
        -- Таблицы параметров: сами документы ищутся по sync_id (импорт конфига — по строке на
        -- каждый входящий документ), а ревизии и их строки — всегда «все, что принадлежат
        -- родителю». Без индекса на revision_id открытие документа с полусотней ревизий читало бы
        -- param_table_rows полным перебором по разу на ревизию.
        CREATE INDEX IF NOT EXISTS idx_param_tables_sync_id     ON param_tables(sync_id);
        CREATE INDEX IF NOT EXISTS idx_param_table_revs_table   ON param_table_revisions(table_id);
        CREATE INDEX IF NOT EXISTS idx_param_table_revs_sync_id ON param_table_revisions(sync_id);
        CREATE INDEX IF NOT EXISTS idx_param_table_rows_rev     ON param_table_rows(revision_id);
        CREATE INDEX IF NOT EXISTS idx_param_table_cols_table   ON param_table_columns(table_id);
        """);

    /// <summary>Gives every pre-existing hierarchy row (both genuinely old databases picking up the
    /// ALTER TABLE column for the first time, AND rows this very Migrate() call just seeded above) a
    /// real updated_at instead of the schema's '' default — an empty updated_at would otherwise look
    /// "infinitely old" to the config-sync conflict detector (Database.ConflictResolution.cs), making
    /// its very first real edit look like it raced an edit that never actually happened.</summary>
    private void BackfillHierarchyUpdatedAt()
    {
        var now = NowIso();
        foreach (var table in new[] { "equipment_groups", "equipment_subtypes", "controller_models", "controller_modifications" })
            ExecuteNonQuery($"UPDATE {table} SET updated_at=@n WHERE updated_at IS NULL OR updated_at = ''",
                cmd => cmd.Parameters.AddWithValue("@n", now));
    }

    /// <summary>Backfills the tags table from words already used in fw_versions.tags, so tags typed
    /// before this table existed still show up for autocomplete/CRUD instead of disappearing.</summary>
    private void SeedTagsFromExistingFwVersions()
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var reader = ExecuteReader("SELECT tags FROM fw_versions WHERE tags IS NOT NULL AND tags != ''"))
        {
            while (reader.Read())
                foreach (var w in Services.TagString.Parse(reader.GetString(0)))
                    words.Add(w);
        }
        foreach (var w in words)
            ExecuteNonQuery("INSERT OR IGNORE INTO tags (name) VALUES (@n)", cmd => cmd.Parameters.AddWithValue("@n", w));
    }

    /// <summary>
    /// The po_finder.db file is reused across app versions (and originally came from the Python
    /// prototype), so CREATE TABLE IF NOT EXISTS above is a no-op on an existing table even when
    /// its column set has grown since — e.g. status/author_id/tags were added to fw_versions
    /// after some databases were already created. ALTER TABLE ADD COLUMN backfills those so old
    /// databases don't throw "no such column" on columns the current code expects.
    /// </summary>
    private void EnsureColumnsExist()
    {
        AddColumnsIfMissing("notifications", ("action", "TEXT"));
        // DEFAULT 0 сохраняет обычный выход старых сеансов; повторное открытие базы безопасно.
        AddColumnsIfMissing("app_sessions", ("end_immediately", "INTEGER NOT NULL DEFAULT 0"));
        AddColumnsIfMissing("equipment_groups", ("prefix", "INTEGER NOT NULL DEFAULT 0"), ("sort_order", "INTEGER NOT NULL DEFAULT 0"), ("sync_id", "TEXT NOT NULL DEFAULT ''"), ("updated_at", "TEXT NOT NULL DEFAULT ''"));
        // no_instruction — «на этот шкаф инструкции не будет вовсе» (рациональные шкафы, см.
        // EquipmentSubType.NoInstruction и StubKind.NotPlanned). Добавляется явной миграцией, а не
        // через сид: сид применяется только к НОВОЙ базе, а признак нужен на уже установленных
        // копиях — там-то эти шкафы и заведены. Умолчание 0 («инструкция будет») сохраняет прежнее
        // поведение для всего, что уже лежит: ни одна папка не поменяется, пока человек сам не
        // отметит подтип в справочнике.
        AddColumnsIfMissing("equipment_subtypes", ("prefix", "INTEGER NOT NULL DEFAULT 0"), ("folder_name", "TEXT NOT NULL DEFAULT ''"), ("sort_order", "INTEGER NOT NULL DEFAULT 0"), ("sync_id", "TEXT NOT NULL DEFAULT ''"), ("updated_at", "TEXT NOT NULL DEFAULT ''"), ("no_instruction", "INTEGER NOT NULL DEFAULT 0"),
            ("hidden", "INTEGER NOT NULL DEFAULT 0"),
            // Прежнее имя подтипа — чтобы переименование доехало до машины, где sync_id ещё не
            // согласован. Без него приём искал подтип по НОВОМУ имени, не находил и заводил
            // второй: у коллег оставался старый «2.0» рядом с новым «КПЧ», прошивки висели на
            // старом, поиск разъезжался. Хранится до первого успешного опознания и не растёт:
            // это одно предыдущее имя, а не история.
            ("prev_name", "TEXT NOT NULL DEFAULT ''"));
        AddColumnsIfMissing("controller_models", ("prefix", "INTEGER NOT NULL DEFAULT 0"), ("sort_order", "INTEGER NOT NULL DEFAULT 0"), ("sync_id", "TEXT NOT NULL DEFAULT ''"), ("updated_at", "TEXT NOT NULL DEFAULT ''"));
        AddColumnsIfMissing("controller_modifications", ("hw_version", "INTEGER NOT NULL DEFAULT 0"), ("sort_order", "INTEGER NOT NULL DEFAULT 0"), ("description", "TEXT NOT NULL DEFAULT ''"), ("sync_id", "TEXT NOT NULL DEFAULT ''"), ("updated_at", "TEXT NOT NULL DEFAULT ''"));
        // deleted_at: fw_versions' own tombstone marker (Задача 3) — '' means "not deleted". Unlike
        // equipment_subtypes/controller_models above, fw_versions can't mirror deletion by mere
        // absence from an incoming sync snapshot (it's additive-only: each machine may have uploads
        // no other machine has ever seen, see ImportHierarchyDataCore's class doc), so deletion needs
        // an explicit, positively-propagated marker instead — set by Database.TombstoneFwVersion,
        // read by every fw_versions SELECT below (kept out of every normal listing/search) and by
        // ExportHierarchyData/ImportHierarchyDataCore (kept IN the sync payload so the deletion itself
        // reaches every other machine, not just this one).
        // Ростер «Пользователи»: откуда у строки роль и когда её сверяли с доменом. Обязательно
        // миграцией, а не только в CREATE TABLE выше — беду видит администратор на УЖЕ
        // установленной копии, где таблица давно создана и CREATE TABLE IF NOT EXISTS ничего не
        // добавит. Умолчания ('' / 0) означают ровно «неизвестно» и «не сверялась»: ни одна
        // существующая роль от миграции не меняется, меняется только то, что о ней можно
        // рассказать. См. Domain/AppUserRoleSource.cs и Services/AdRosterSync.cs.
        AddColumnsIfMissing("app_users",
            ("role_source", "TEXT NOT NULL DEFAULT ''"),
            ("domain_checked_at", "TEXT NOT NULL DEFAULT ''"),
            ("domain_found", "INTEGER NOT NULL DEFAULT 0"),
            // Домен последнего входа: у установленных баз столбцов нет, а сид применяется только к
            // НОВОЙ базе — без этих двух строк правка доехала бы только до свежих установок.
            ("logon_domain", "TEXT NOT NULL DEFAULT ''"),
            ("logon_domain_at", "TEXT NOT NULL DEFAULT ''"),
            // JSON не ограничивает длину списка и сохраняет кириллицу; старая база означает
            // «ещё не снимали», а не «у пользователя нет групп».
            ("ad_groups_json", "TEXT NOT NULL DEFAULT '[]'"),
            ("ad_groups_captured_at", "TEXT NOT NULL DEFAULT ''"),
            ("ad_groups_domain", "TEXT NOT NULL DEFAULT ''"),
            ("ad_groups_attempted_at", "TEXT NOT NULL DEFAULT ''"),
            ("ad_groups_status", "TEXT NOT NULL DEFAULT ''"));

        AddColumnsIfMissing("fw_versions", ("deleted_at", "TEXT NOT NULL DEFAULT ''"));

        // Корзина: удаление перестало быть мгновенным (docs/firmware-trash.md). Прошивка уходит в
        // корзину на срок, из неё её можно вернуть как было, и только после срока она стирается
        // совсем. Повод — живой случай: наладчик удалил рабочую версию, папка ушла с сетевого диска,
        // надгробие разъехалось по машинам, возвращать оказалось нечего и нечем.
        //
        // deleted_at остаётся ровно тем, чем был: «из всех выдач вон». Корзина добирает к нему срок
        // и ОБРАТИМОСТЬ. Последнее важнее всего: правило приёма «удалённое здесь не воскрешаем
        // никогда» (ImportHierarchyDataCore, Rule 1) теперь действует не безусловно, а пока у
        // строки нет более позднего restored_at — тот же приём «кто позже решил, тот и прав», что
        // давно работает у плоских списков (ImportFlatList сравнивает RevivedAt с DeletedAt).
        //
        // Пустые умолчания = прежнее поведение, и это не формальность: у ВСЕХ уже удалённых строк
        // purge_after пуст, значит их надгробия остаются вечными, как и были. То же состояние
        // возвращает purged_at после окончательного стирания — иначе машина, не включавшаяся дольше
        // срока хранения, воскресила бы стёртое своим устаревшим снимком.
        AddColumnsIfMissing("fw_versions",
            // Когда стирать совсем. Пусто — старое надгробие, до корзины: такие не стираются и не
            // воскресают.
            ("purge_after", "TEXT NOT NULL DEFAULT ''"),
            // Когда вернули из корзины. Сравнивается с deleted_at строкой: ISO-время сортируется
            // лексикографически, поэтому «что позже» — обычное сравнение, без разбора дат.
            ("restored_at", "TEXT NOT NULL DEFAULT ''"),
            // Когда стёрли окончательно. Непусто — надгробие снова вечное.
            ("purged_at", "TEXT NOT NULL DEFAULT ''"),
            // Куда уехали файлы. Папка версии ПЕРЕНОСИТСЯ в корзину, а не остаётся на месте: имя
            // папки версии освобождается, иначе залитая заново прошивка с тем же номером
            // подмешалась бы к удалённым файлам (самый вероятный сценарий возврата — залили
            // заново из того же исходника).
            ("trash_path", "TEXT NOT NULL DEFAULT ''"),
            // Кто удалил — для списка в корзине.
            ("deleted_by", "TEXT NOT NULL DEFAULT ''"),
            // Стояла ли отметка «текущая» в момент удаления. Сама отметка при удалении
            // освобождается (иначе группа остаётся без текущей на всю неделю), а при возврате
            // возвращается ТОЛЬКО если за это время её не отдали другой версии: отметка в группе
            // может быть одна, и перебивать чужое недельной давности решение молча нельзя.
            ("manual_current_was", "INTEGER NOT NULL DEFAULT 0"));

        // sync_id: переносимый идентификатор строки прошивки — ровно тот же приём, что у
        // equipment_groups/equipment_subtypes/controller_models выше, и по той же причине. До него
        // синхронизация опознавала прошивку ТОЛЬКО натуральным ключом (подтип + контроллер +
        // version_raw), а он не вечен: «переназначить версию другому контроллеру»
        // (ReassignFwVersionController) меняет controller_id, переписывание hw — version_raw. После
        // такой правки строка на машине-авторе и её копия у коллеги переставали быть «одной и той же»
        // строкой: приехавшее удаление/вывод из модерации не находили, куда примениться, у коллеги
        // вставлялся дубликат, а его исходная запись навсегда оставалась висеть в очереди модерации
        // (жалоба «у коллеги старые удалённые прошивки висят на модерации»). sync_id переживает любую
        // такую правку, поэтому состояние модерации и надгробие теперь доезжают до ТОЙ ЖЕ строки.
        //
        // Пустое значение = поведение ровно как раньше: и экспорт, и импорт откатываются на прежний
        // натуральный ключ (снимок со старой версии приложения ключа не содержит вовсе). Заполняется
        // BackfillSyncIds ниже — как и всем остальным таблицам.
        AddColumnsIfMissing("fw_versions", ("sync_id", "TEXT NOT NULL DEFAULT ''"));

        // config_name: КОНФИГУРАЦИЯ шкафа — заранее заготовленный вариант одной и той же прошивки.
        // Одна прошивка обслуживает шкафы, различающиеся только комплектацией (два насоса; два насоса
        // плюс жокей и задвижка; без задвижек вовсе) — программа внутри одна, а вот название шкафа, по
        // которому её ищет наладчик, у каждого варианта своё. Вариант — это ОТДЕЛЬНАЯ СТРОКА
        // fw_versions с тем же disk_path и version_raw (файлы на диске одни, второй копии не заводится
        // — шара WebDAV и медленная, а вариантов у прошивки бывает десяток) и СВОИМ набором тегов;
        // имя варианта лежит здесь. См. FirmwareConfigService.
        //
        // Пустое значение = обычная запись прошивки, поведение ровно как раньше. Столбец входит в
        // натуральный ключ синхронизации (подтип+контроллер+version_raw+config_name) — без этого все
        // конфигурации одной прошивки выглядели бы для приёмника ОДНОЙ И ТОЙ ЖЕ строкой и схлопывались
        // в неё с объединением тегов (см. FindFwVersionRow в Database.ConfigExchange.cs).
        AddColumnsIfMissing("fw_versions", ("config_name", "TEXT NOT NULL DEFAULT ''"));

        // copy_of: sync_id ИСХОДНОЙ версии у копии под другой подтип шкафа. Пусто у обычной загрузки.
        //
        // Появился вместе с отказом от ярлыков: раньше копия делила с оригиналом disk_path и
        // version_raw, и по ним же опознавалась («те же файлы — та же прошивка»). Теперь у копии своя
        // папка, свои файлы и свой номер, общего не осталось ничего — а знать про родство по-прежнему
        // надо: иначе модерация предложит скопировать прошивку в подтип, где она уже есть, а вывод из
        // модерации выпустит только одну запись из семьи. Ссылка на sync_id, а не на id: id у коллеги
        // другой, а sync_id — тот же самый.
        AddColumnsIfMissing("fw_versions", ("copy_of", "TEXT NOT NULL DEFAULT ''"));

        // execution: ИСПОЛНЕНИЕ прошивки — короткая пометка вида «3 насоса» или «ПЧ Danfoss».
        //
        // У одного шкафа (тип + подтип + контроллер) бывает несколько прошивок, актуальных
        // ОДНОВРЕМЕННО: они отличаются не возрастом, а исполнением — в одной по умолчанию выбран один
        // тип частотников, в другой другое количество насосов. Пока такого признака не было, вторая
        // прошивка считалась просто более свежей версией первой: выдача схлопывала их в одну строку,
        // а NotSuperseded выкидывал предыдущую из «актуального» и из модерации.
        //
        // Пустое значение = обычная прошивка, поведение ровно как раньше: и схлопывание выдачи, и
        // «эту версию уже сменила более свежая», и метка «Текущая» для пустого исполнения работают в
        // точности как до появления столбца. Поэтому миграции данных здесь не нужно — ALTER TABLE с
        // DEFAULT '' проставляет уже существующим строкам ровно то значение, которое и означает
        // «обычная прошивка». См. FwExecution.
        AddColumnsIfMissing("fw_versions", ("execution", "TEXT NOT NULL DEFAULT ''"));

        // source_name: ИМЯ ФАЙЛА, КАКИМ ЕГО ПРИНЕСЛИ НА ЗАГРУЗКУ.
        //
        // На диск файл ложится под номером версии (FirmwareNaming.BuildFirmwareFilename), и прежнее
        // название — «КПЧ_SMH5_v3.42.2_Pass.lfs», то самое, под которым прошивку знает её автор и
        // под которым она лежит у него в проекте, — исчезало бесследно. Отсюда тикет: по номеру
        // версии не опознать, та ли это сборка, что лежит на рабочем столе у программиста.
        //
        // Пусто = загружено до появления столбца; показывать тогда нечего, и всё работает как
        // раньше. Задним числом не восстанавливаем: имя на диске уже заменено номером.
        AddColumnsIfMissing("fw_versions", ("source_name", "TEXT NOT NULL DEFAULT ''"));

        // source_path: ГДЕ ЛЕЖИТ ИСХОДНАЯ ПРОШИВКА В СТАРОЙ РАСКЛАДКЕ ДИСКА.
        //
        // Имени мало. Узнав, что прошивка называлась «ВЗУ_SMH4_v11.6.3.psl», человек идёт искать её
        // руками по корню «Software» — а там старая раскладка по типам («1. ПЖ», «2. КПЧ», «3. ТГР»)
        // с архивами внутри, и поиск по сетевой папке занимает минуты. Путь превращает это в один
        // переход: рядом с исходным названием появляется возможность открыть ту самую папку.
        //
        // Хранится полный путь к ФАЙЛУ, а не к папке: папку из него всегда можно получить, а вот
        // какой именно файл в ней исходный — нет, в архивных папках их лежит по нескольку.
        //
        // Пусто = исходник не найден либо прошивка загружена уже после перехода на новую раскладку,
        // и никакого «исходника на стороне» у неё нет. Это штатное состояние, а не пробел в данных.
        AddColumnsIfMissing("fw_versions", ("source_path", "TEXT NOT NULL DEFAULT ''"));

        // author_name: КТО ЗАГРУЗИЛ ПРОШИВКУ — именем, а не ссылкой.
        //
        // Столбец author_id был и раньше, но пользы от него за пределами одной машины нет: users —
        // локальная таблица, её строки не ездят в общем конфиге, и у коллеги тот же id означает
        // другого человека или не означает никого. Поэтому имя дублируется строкой — ровно так же,
        // как в журнале решений модерации (moderation_log.author), который по той же причине возит
        // автора текстом.
        //
        // Пусто = загружено до появления столбца или приехало со старой программы; карточка тогда
        // строку с автором просто не показывает.
        AddColumnsIfMissing("fw_versions", ("author_name", "TEXT NOT NULL DEFAULT ''"));

        // СПРАВОЧНИК ИСПОЛНЕНИЙ: активность и дата заведения.
        //
        // Просьба Ильи: «добавь возможность редактировать исполнения, также делать из активными или
        // нет дату создания исполнения и та и отображение таблицей уже удобней будет».
        //
        // active = 0 — исполнение больше НЕ ПРЕДЛАГАЕТСЯ при загрузке, но у уже загруженных прошивок
        // остаётся: это пометка линейки, и стереть её задним числом значило бы слить две линейки в
        // одну (ровно та же причина, по которой удаление из справочника не трогает прошивки, см.
        // DeleteExecutionFromCatalog). Именно поэтому «неактивно» и нужно отдельно от удаления:
        // линейку закрыли, но история по ней читается.
        //
        // created_at пустая у всех, кто заведён до этой миграции — выдумывать им дату нельзя, в
        // таблице такая строка честно показывается прочерком.
        AddColumnsIfMissing("fw_executions",
            ("active", "INTEGER NOT NULL DEFAULT 1"),
            ("created_at", "TEXT NOT NULL DEFAULT ''"));

        // Баги ПРОШИВОК: критичность и ссылка на ту самую прошивку.
        //
        // fw_sync_id — именно sync_id, а НЕ id: тикеты ездят между машинами, а id — локальный
        // автоинкремент, и у коллеги под тем же числом лежит другая прошивка. Жалоба молча указывала
        // бы на чужую версию — той же породы ошибка, что и призрак подтипа.
        //
        // fw_label дублирует ссылку человеческим текстом: прошивки с таким sync_id на этой машине
        // может ещё не быть, и без подписи осталась бы жалоба неизвестно на что.
        //
        // Пустые значения — штатное состояние для всех прежних тикетов, поэтому миграция данных не нужна.
        // hints_changed_at: когда человек последний раз правил подсказки «какой файл открывать»
        // (executable_hint для ПЛК и hmi_executable_hint для панели).
        //
        // Без отметки времени эти поля приезжали по правилу «заполняем только пустое», и исправление
        // не доходило до того, у кого в поле уже лежало неверное значение, подобранное автоопределением.
        // Жалоба дословно: «у меня нормально работает, а у некоторых коллег то DPJ теряется». У KINCO
        // это и вылезает: в папке версии несколько .dpj, автоопределение выбирает не тот.
        //
        // Почему здесь нужна отметка, а не простое «непустое входящее побеждает»: две машины с разными
        // значениями перекидывали бы их туда-сюда каждый обмен. Тот же приём, что у status_changed_at.
        AddColumnsIfMissing("fw_versions", ("hints_changed_at", "TEXT NOT NULL DEFAULT ''"));

        AddColumnsIfMissing("tickets",
            ("severity", "TEXT NOT NULL DEFAULT ''"),
            ("fw_sync_id", "TEXT NOT NULL DEFAULT ''"),
            ("fw_label", "TEXT NOT NULL DEFAULT ''"),
            ("remote_access_password", "TEXT NOT NULL DEFAULT ''"),
            ("remote_access_expires_at", "TEXT NOT NULL DEFAULT ''"),
            ("remote_access_updated_at", "TEXT NOT NULL DEFAULT ''"),
            ("manual_request_id", "TEXT NOT NULL DEFAULT ''"),
            ("rustdesk_id", "TEXT NOT NULL DEFAULT ''"),
            ("machine_name", "TEXT NOT NULL DEFAULT ''"));

        // status_changed_at: КОГДА в последний раз меняли состояние версии (откат или его отмена).
        // Без отметки времени перенос состояния между машинами был односторонним: откат уезжал ко
        // всем, а отмена отката — нет, потому что правило звучало «активная может стать откатанной,
        // обратно никогда». Получалась дверь в одну сторону: вернул версию в строй, отправил
        // изменения — и первый же снимок машины, которая об отмене ещё не знает, откатывал её снова.
        // Ровно жалоба: «делаю актуальной новую, она откатывается сама».
        //
        // Пустое значение — снимок со старой версии программы: тогда поведение прежнее, монотонное.
        AddColumnsIfMissing("fw_versions", ("status_changed_at", "TEXT NOT NULL DEFAULT ''"));


        // Задел (Задача 7): «сохранить у себя, не выгружать» — строка с is_local_only=1 просто
        // пропускается ExportHierarchyData (см. Database.ConfigExchange.cs), т.е. никогда не попадёт
        // в общий конфиг и не уедет к коллегам. UI-переключателя пока нет (минимум по задаче) —
        // только схема и фильтр экспорта, готовые для будущей галочки в UploadView.
        AddColumnsIfMissing("fw_versions", ("is_local_only", "INTEGER NOT NULL DEFAULT 0"));

        // Backfilling `released` from existing tags is only correct the ONE TIME this column is
        // introduced on an old database — after that, release status must come solely from the
        // explicit moderation confirmation (see Database.FwVersions.cs), never re-inferred from
        // tags again, or a "No" answer would flip back to released on the next app start.
        var hadReleasedColumn = ColumnExists("fw_versions", "released");

        AddColumnsIfMissing("fw_versions",
            ("eq_prefix", "INTEGER NOT NULL DEFAULT 0"),
            ("sub_prefix", "INTEGER NOT NULL DEFAULT 0"),
            ("dt_str", "TEXT NOT NULL DEFAULT ''"),
            ("version_raw", "TEXT NOT NULL DEFAULT ''"),
            ("description", "TEXT NOT NULL DEFAULT ''"),
            ("changelog", "TEXT NOT NULL DEFAULT ''"),
            ("launch_types", "TEXT NOT NULL DEFAULT '[]'"),
            ("io_map_path", "TEXT NOT NULL DEFAULT ''"),
            ("instructions_path", "TEXT NOT NULL DEFAULT ''"),
            ("hmi_path", "TEXT NOT NULL DEFAULT ''"),
            ("executable_hint", "TEXT NOT NULL DEFAULT ''"),
            ("hmi_executable_hint", "TEXT NOT NULL DEFAULT ''"),
            ("modbus_map_path", "TEXT NOT NULL DEFAULT ''"),
            ("is_opc", "INTEGER NOT NULL DEFAULT 0"),
            ("request_num", "TEXT NOT NULL DEFAULT ''"),
            ("cabinet_sn", "TEXT NOT NULL DEFAULT ''"),
            ("archived", "INTEGER NOT NULL DEFAULT 0"),
            ("tags", "TEXT NOT NULL DEFAULT ''"),
            ("author_id", "INTEGER"),
            ("status", "TEXT NOT NULL DEFAULT 'active'"),
            ("released", "INTEGER NOT NULL DEFAULT 0"));

        // manual_current: оператор вручную закрепил ЭТУ версию текущей для её hw-группы (подтип+
        // контроллер+hw), в обход обычного правила «текущая = версия с максимальным sw_version» —
        // см. Database.SetFwVersionManualCurrent и FwHistoryStatus.Labels. Отдельная колонка, а не
        // переиспользование status: status остаётся строго active/rolled_back, эта отметка — ортогональна
        // ему и не мешает существующим WHERE (status IS NULL OR status='active') фильтрам.
        AddColumnsIfMissing("fw_versions", ("manual_current", "INTEGER NOT NULL DEFAULT 0"));

        // Когда последний раз правили «откуда эта прошивка» — исходное название и автора.
        //
        // ⚠️ Без этой отметки правка НЕ ДОЕЗЖАЛА до коллег вовсе: обмен обновлял существующую
        // запись узким списком полей, и source_name с author_name в него не входили. Заполнялись они
        // только при первичной вставке, поэтому у всех, у кого прошивка уже была, имя оставалось
        // пустым навсегда — ровно жалоба «исходное название будто бы не синхронизируется».
        //
        // Отметка нужна именно времени, а не флага «непусто»: имя правят через модерацию, и
        // исправление опечатки обязано побеждать прежнее значение, а не отбиваться им.
        AddColumnsIfMissing("fw_versions", ("origin_changed_at", "TEXT NOT NULL DEFAULT ''"));

        // Когда файл прошивки переименовали на диске.
        //
        // ⚠️ Без отметки переименование НЕ ДОЕЗЖАЛО до коллег: обмен обновлял существующую запись
        // узким списком полей, и filename в него не входил — он писался только при первичной
        // вставке. «Перестроить структуру диска» и чистильщик переименовывают файл на ОБЩЕМ диске,
        // то есть у всех сразу, а имя в базе менялось только у того, кто запустил операцию: у
        // остальных в карточке и в поиске оставалось прежнее, уже не существующее имя.
        //
        // Отметка нужна именно времени, а не правила «непустое заполняет пустое»: filename непуст
        // всегда, и заполнять там нечего — решать можно только по тому, чья правка свежее. Пусто у
        // снимка со старой версии программы и у всех записей, которых переименование не касалось;
        // тогда имя не трогается вовсе, как и раньше.
        AddColumnsIfMissing("fw_versions", ("filename_changed_at", "TEXT NOT NULL DEFAULT ''"));

        // Отпечаток выложенного файла (см. CREATE TABLE выше): у установленных копий таблица уже
        // есть, и CREATE TABLE IF NOT EXISTS её не трогает.
        AddColumnsIfMissing("hosting_checks", ("fingerprint", "TEXT NOT NULL DEFAULT ''"));

        if (!hadReleasedColumn)
            Exec("UPDATE fw_versions SET released = CASE WHEN TRIM(tags) <> '' THEN 1 ELSE 0 END");

        // sync_id у файлов параметров — ровно тот же приём, что у справочников выше, и по той же
        // причине, только позже: до этого param_files соотносились между машинами ИСКЛЮЧИТЕЛЬНО по
        // тройке (подтип + производитель + имя файла), а импорт был строго «только добавлять». Из-за
        // этого (а) удаление/архивация записи никуда не уезжали — у коллеги оставались давно снятые
        // строки, (б) перезаливка заводила новую строку вместо обновления старой, и таблицы на двух
        // машинах расходились («у меня 2 записи, у коллеги 4, и все не те»). Со стабильным GUID
        // строка узнаётся у соседа независимо от того, как её потом переименовали/перезалили, а
        // архивация уезжает как тумбстоун (см. Database.ConfigExchange.cs).
        // Пустое значение = поведение ровно как раньше: импорт откатывается на матч по натуральному
        // ключу и «усыновляет» чужой sync_id при первом контакте.
        AddColumnsIfMissing("param_files",
            ("manufacturer", "TEXT NOT NULL DEFAULT ''"),
            ("description", "TEXT NOT NULL DEFAULT ''"),
            ("upload_date", "TEXT NOT NULL DEFAULT ''"),
            ("archived", "INTEGER NOT NULL DEFAULT 0"),
            ("tags", "TEXT NOT NULL DEFAULT ''"),
            ("sync_id", "TEXT NOT NULL DEFAULT ''"));

        // Таблицы параметров ПЧ/УПП. Таблицы новые, CREATE TABLE выше заводит их целиком — эти три
        // вызова нужны не сегодня, а завтра: следующий столбец здесь придётся добавлять именно так
        // (CREATE TABLE IF NOT EXISTS уже существующую таблицу не трогает), и место для него должно
        // быть очевидным, а не выдуманным заново под давлением бага у пользователя.
        AddColumnsIfMissing("param_tables",
            ("manufacturer", "TEXT NOT NULL DEFAULT ''"),
            // Теги документа появились позже самой таблицы — тот самый «следующий столбец», ради
            // которого этот вызов и стоял здесь заранее.
            ("tags", "TEXT NOT NULL DEFAULT ''"),
            ("deleted_at", "TEXT NOT NULL DEFAULT ''"),
            ("sync_id", "TEXT NOT NULL DEFAULT ''"),
            ("updated_at", "TEXT NOT NULL DEFAULT ''"),
            // Подтипы шкафов свободной таблицы. Без этой строки поле не доехало бы ни до одной уже
            // работающей базы: CREATE TABLE IF NOT EXISTS выше существующую таблицу не трогает, а
            // свободные таблицы в бете заводятся именно в таких базах.
            ("subtype_ids", "TEXT NOT NULL DEFAULT ''"));
        AddColumnsIfMissing("param_table_revisions",
            ("summary", "TEXT NOT NULL DEFAULT ''"),
            ("deleted_at", "TEXT NOT NULL DEFAULT ''"),
            ("sync_id", "TEXT NOT NULL DEFAULT ''"),
            ("updated_at", "TEXT NOT NULL DEFAULT ''"));
        AddColumnsIfMissing("param_table_rows",
            ("factory", "TEXT NOT NULL DEFAULT ''"),
            ("unit", "TEXT NOT NULL DEFAULT ''"),
            ("applicability", "TEXT NOT NULL DEFAULT ''"),
            ("applies_when", "TEXT NOT NULL DEFAULT ''"),
            // Назначение строки (наладка/сервис) завелось позже самой таблицы: у установленных
            // копий CREATE TABLE IF NOT EXISTS выше существующую таблицу не трогает, и без этой
            // строки разметка молча не доехала бы ни до одной уже работающей базы.
            ("purpose", "TEXT NOT NULL DEFAULT ''"),
            ("extra", "TEXT NOT NULL DEFAULT ''"));

        // Свои столбцы документа завелись в 1.74.2 парой «заголовок + порядок»; окна для них не
        // было, поэтому в базах 1.74.2 они могли появиться только приёмом чужого конфига. Ключ,
        // отметка правки и тумбстоун добавляются здесь — не в CREATE TABLE выше: у установленной
        // копии CREATE TABLE IF NOT EXISTS уже существующую таблицу не трогает.
        AddColumnsIfMissing("param_table_columns",
            ("col_key", "TEXT NOT NULL DEFAULT ''"),
            ("updated_at", "TEXT NOT NULL DEFAULT ''"),
            ("deleted_at", "TEXT NOT NULL DEFAULT ''"));

        // Ключом уже заведённому столбцу становится его собственный заголовок — ровно то, чем
        // помечено содержимое в extra у ревизий, сохранённых до этой правки.
        Exec("UPDATE param_table_columns SET col_key = title WHERE col_key = ''");

        AddColumnsIfMissing("fw_version_reservations",
            ("expires_at", "TEXT NOT NULL DEFAULT ''"));
        AddColumnsIfMissing("moderation_log", ("fw_sync_id", "TEXT NOT NULL DEFAULT ''"));

        AddColumnsIfMissing("hierarchy_sync_watermarks",
            ("last_resolved_incoming_at", "TEXT NOT NULL DEFAULT ''"));

        // Ручной вес выдачи, отделённый от авто-счётчика открытий (см. weight в CREATE TABLE выше и
        // Database.FwUsage.cs). На старых базах столбца ещё нет — добавляем со значением 0, чтобы
        // существующая накопленная статистика (uses) осталась ровно как была, а ранжирование до
        // первой ручной правки веса вело себя в точности как прежде.
        AddColumnsIfMissing("fw_search_usage", ("weight", "INTEGER NOT NULL DEFAULT 0"));
        AddColumnsIfMissing("fw_usage_shared", ("weight", "INTEGER NOT NULL DEFAULT 0"));

        // subject: к какому объекту относится накопленная правка (для правок прошивки — её FwVersionId),
        // чтобы карточка выдачи могла показать «правки этой прошивки ещё не на диске» точечно, а не
        // угадывая по тексту описания. '' — правка без привязки к конкретной прошивке (тип/подтип/
        // контроллер и т.п.), она и не должна подсвечивать никакую карточку. См. Database.SyncPending.cs.
        AddColumnsIfMissing("sync_pending_changes", ("subject", "TEXT NOT NULL DEFAULT ''"));
    }

    /// <summary>Assigns a stable GUID to any row left with an empty sync_id — either a brand-new
    /// ALTER TABLE column on an existing database, or a row inserted by code that predates sync_id.
    /// Config export/import matches rows by this id instead of by Name, so renames sync correctly
    /// instead of looking like a delete+insert.</summary>
    private void BackfillSyncIds()
    {
        // fw_versions и param_files здесь наравне со справочниками: у уже загруженных прошивок и
        // файлов параметров sync_id ещё нет, а без него импорт продолжал бы опознавать их только
        // натуральным ключом — то есть удаление не разъезжалось бы, а правка ключа (перенос версии
        // к другому контроллеру, переписывание hw) плодила бы дубликаты. Разойтись машины при этом
        // не могут: на первой же синхронизации строки совпадают по натуральному ключу, и получатель
        // перенимает sync_id отправителя (см. ImportHierarchyDataCore) — дальше они связаны уже им.
        // param_tables/param_table_revisions здесь по той же причине, что и остальные: строку без
        // sync_id получатель не соотнесёт ни с чем — ни обновить, ни снять тумбстоуном.
        foreach (var table in new[] { "equipment_groups", "equipment_subtypes", "controller_models", "controller_modifications", "fw_versions", "param_files", "passports", "param_tables", "param_table_revisions" })
        {
            var ids = QueryInts($"SELECT id FROM {table} WHERE sync_id IS NULL OR sync_id = ''");
            foreach (var id in ids)
                ExecuteNonQuery($"UPDATE {table} SET sync_id=@s WHERE id=@id", cmd =>
                {
                    cmd.Parameters.AddWithValue("@s", Guid.NewGuid().ToString());
                    cmd.Parameters.AddWithValue("@id", id);
                });
        }
    }

    private bool ColumnExists(string table, string column)
    {
        using var reader = ExecuteReader($"PRAGMA table_info({table})");
        while (reader.Read())
            if (string.Equals(GetString(reader, "name"), column, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private void AddColumnsIfMissing(string table, params (string Name, string Ddl)[] columns)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var reader = ExecuteReader($"PRAGMA table_info({table})"))
            while (reader.Read())
                existing.Add(GetString(reader, "name"));

        foreach (var (name, ddl) in columns)
            if (!existing.Contains(name))
                Exec($"ALTER TABLE {table} ADD COLUMN {name} {ddl}");
    }

    private void RunDataMigrations(bool isNewDatabase)
    {
        BackfillWhatsNewNotificationActions();
        DedupeParamFiles();
        ResetAppStartMinimizedDefaultOnce();
        if (isNewDatabase)
        {
            SeedDefaultAdminPasswordHash();
            SeedDefaultSuperAdminPasswordHash();
        }
        MigratePlaintextPasswordsToHashesOnce();
        AddNewDefaultManufacturersOnce();
        SeedFwAttachmentKindsOnce();
        SeedParamGroupsOnce();
        SeedHostingAddressesOnce();
        RenameLabelInstructionTextsOnce();
        ApplyLabelDesignDefaultsOnce();

        CleanupEmptyPlaceholderSubtypes();
    }

    private void BackfillWhatsNewNotificationActions()
    {
        // Только известный старый текст в категориях обновления. Пустая метка заполняется,
        // существующая (в том числе незнакомая этой версии приложения) остаётся нетронутой.
        var candidates = new List<(long Id, string Tag)>();
        using (var reader = ExecuteReader("""
            SELECT id, text FROM notifications
            WHERE category IN ('AppUpdates', 'AppUpdateStatus') AND (action IS NULL OR trim(action) = '')
            """))
        {
            while (reader.Read())
            {
                var match = Regex.Match(reader.GetString(1),
                    @"\AОбновление до версии (?<version>[0-9]+(?:\.[0-9]+){1,3})\.(?:\s|$)");
                if (match.Success)
                    candidates.Add((reader.GetInt64(0), $"whatsnew:{match.Groups["version"].Value}"));
            }
        }
        foreach (var (id, tag) in candidates)
            ExecuteNonQuery("UPDATE notifications SET action=@a WHERE id=@id", cmd =>
            {
                cmd.Parameters.AddWithValue("@a", tag);
                cmd.Parameters.AddWithValue("@id", id);
            });
    }

    private void CleanupEmptyPlaceholderSubtypes()
    {
        // Соседство с именованным подтипом не доказывает, что «—» и его данные — мусор:
        // пользователь вправе хранить оба. Даже архивная запись запрещает уборку, а штатный
        // «—» из каталога защищён и пустым: пересоздание меняет id/sync_id и ломает связи и обмен.
        // Исполнения и резервирования тоже заданы пользователем, даже если файлов пока нет.
        var protectedGroups = HierarchyDefaultsData.SubTypes
            .Where(s => s.Name == "—")
            .Select(s => s.GroupName).Distinct().ToArray();

        using var transaction = _conn.BeginTransaction();
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            DELETE FROM equipment_subtypes
            WHERE name = '—'
              AND EXISTS (
                SELECT 1 FROM equipment_subtypes AS sibling
                WHERE sibling.group_id = equipment_subtypes.group_id AND sibling.name != '—'
              )
              AND NOT EXISTS (SELECT 1 FROM fw_versions WHERE subtype_id = equipment_subtypes.id)
              AND NOT EXISTS (SELECT 1 FROM param_files WHERE subtype_id = equipment_subtypes.id)
              AND NOT EXISTS (SELECT 1 FROM passports WHERE subtype_id = equipment_subtypes.id)
              AND NOT EXISTS (SELECT 1 FROM fw_subtype_executions WHERE subtype_id = equipment_subtypes.id)
              AND NOT EXISTS (SELECT 1 FROM fw_version_reservations WHERE subtype_id = equipment_subtypes.id)
            """;
        if (protectedGroups.Length > 0)
        {
            var parameters = protectedGroups.Select((_, i) => $"@group{i}");
            cmd.CommandText += $"""

                  AND group_id NOT IN (SELECT id FROM equipment_groups WHERE name IN ({string.Join(",", parameters)}))
                """;
            for (var i = 0; i < protectedGroups.Length; i++)
                cmd.Parameters.AddWithValue($"@group{i}", protectedGroups[i]);
        }

        cmd.ExecuteNonQuery();
        transaction.Commit();
        BumpDataRevisionIfNeeded(cmd.CommandText);
    }

    /// <summary>One-off cleanup for the config-sync duplication bug: param_files used to be matched
    /// by (subtype, manufacturer, filename, disk_path) on import, but disk_path is an absolute path
    /// baked in on the EXPORTING machine, which almost never matches the local root — so every sync
    /// round re-inserted the same file as a "new" row (repro: 178 rows for 2 real files after
    /// repeated syncs). The match key is fixed (see ImportHierarchyDataCore), this collapses the
    /// duplicates that already accumulated: keeps the oldest row per (subtype, manufacturer,
    /// filename), unions everyone's tags onto it, deletes the rest. Idempotent — a clean DB has
    /// nothing to group, runs in O(rows) every startup after that.
    ///
    /// Схлопывание идёт К САМОЙ СТАРОЙ строке (её id/sync_id уже могли разойтись по машинам), но
    /// НЕ к её содержимому: дата загрузки и описание берутся у самой свежей строки группы. Раньше
    /// брались у самой старой — и перезаливка, которая до этого фикса заводила новую строку вместо
    /// обновления старой (см. ParamFileUploadService), молча теряла и свежую дату, и всё, что
    /// человек написал в описании при перезаливке.</summary>
    private void DedupeParamFiles()
    {
        var groups = new Dictionary<(int SubtypeId, string Manufacturer, string Filename), List<(int Id, string Tags, string UploadDate, string Description)>>();
        using (var r = ExecuteReader("SELECT id, subtype_id, manufacturer, filename, tags, upload_date, description FROM param_files WHERE archived = 0 ORDER BY id"))
        {
            while (r.Read())
            {
                if (r.IsDBNull(1)) continue;
                // Ключ через FileKey, а не по сырым строкам: иначе «Chint XL.par» и «chint xl.par»
                // — один файл на диске — так и остаются двумя группами, и чистка их не сводит.
                var key = (r.GetInt32(1), FileKey(r.GetString(2)), FileKey(r.GetString(3)));
                if (!groups.TryGetValue(key, out var list)) groups[key] = list = new();
                list.Add((r.GetInt32(0), GetString(r, "tags"), GetString(r, "upload_date"), GetString(r, "description")));
            }
        }

        foreach (var list in groups.Values)
        {
            if (list.Count < 2) continue;

            var keepId = list[0].Id;
            var mergedTags = Services.TagString.Join(list.SelectMany(x => Services.TagString.Parse(x.Tags)));
            // Самая свежая по дате загрузки; при равных (или пустых) датах — последняя вставленная,
            // т.е. та, что физически лежит на диске сейчас.
            var freshest = list.OrderBy(x => x.UploadDate, StringComparer.Ordinal).ThenBy(x => x.Id).Last();
            var description = string.IsNullOrWhiteSpace(freshest.Description) ? list[0].Description : freshest.Description;
            ExecuteNonQuery("UPDATE param_files SET tags=@t, upload_date=@u, description=@d WHERE id=@id", cmd =>
            {
                cmd.Parameters.AddWithValue("@t", mergedTags);
                cmd.Parameters.AddWithValue("@u", freshest.UploadDate);
                cmd.Parameters.AddWithValue("@d", description);
                cmd.Parameters.AddWithValue("@id", keepId);
            });

            var dupIds = list.Skip(1).Select(x => x.Id).ToList();
            var ph = IntParamPlaceholders(dupIds);
            ExecWithIntParams($"DELETE FROM param_files WHERE id IN ({ph})", dupIds);
        }
    }

    /// <summary>One-off сброс: app_start_minimized раньше по умолчанию был "true" — приложение
    /// молча запускалось свёрнутым, и это раздражало пользователей, которые никогда сознательно
    /// эту галочку не ставили (см. ConfigService.Defaults, теперь дефолт "false"). Смена одного
    /// только дефолта не помогает базам, где значение уже физически сохранено в settings как
    /// "true" (например, любое сохранение через Настройки записывает все поля страницы, включая
    /// эту галочку, даже если пользователь её не трогал) — такие базы продолжили бы читать "true"
    /// из settings, а не новый дефолт. Здесь старый навязанный дефолт осознанно сбрасывается один
    /// раз, безусловно (не только когда значение равно "true" — важна не текущая величина, а сам
    /// факт, что раньше выбора не было), а флаг-маркер ниже гарантирует, что это разовое действие
    /// не повторится и не затрёт значение, которое пользователь позже выставит сам через Настройки.</summary>
    private void ResetAppStartMinimizedDefaultOnce()
    {
        const string doneFlag = "migration_app_start_minimized_reset_done";
        if (GetSetting(doneFlag) == "true") return;

        SetSetting("app_start_minimized", "false");
        SetSetting(doneFlag, "true");
    }

    /// <summary>Разово добавляет производителей ПЧ/УПП, появившихся в дефолтах позже (Innovert,
    /// Instart, Chint), в уже существующие БД — сид (SeedManufacturers) применяется только к НОВОЙ
    /// БД, поэтому для установленных копий нужен явный разовый проход. Через AddParamManufacturer,
    /// чтобы производитель попал и в flat_list_state как «живой» (обычное добавление, синхронизируется
    /// как если бы его добавил пользователь). Одноразовый флаг: если позже кто-то осознанно удалит
    /// такого производителя, миграция не воскресит его повторно.</summary>
    private void AddNewDefaultManufacturersOnce()
    {
        const string doneFlag = "migration_manufacturers_innovert_instart_chint_done";
        if (GetSetting(doneFlag) == "true") return;

        foreach (var m in new[] { "Innovert", "Instart", "Chint" })
            AddParamManufacturer(m);
        SetSetting(doneFlag, "true");
    }

    /// <summary>Разово записывает предустановленные адреса хранилища и диска инструкций
    /// (см. ConfigService.PresetKeys) в settings, если строки там нет или она пустая. Умолчание из
    /// кода читается правильно и без этого — но только на СВОЕЙ машине: в общий конфиг уезжает
    /// таблица settings (ConfigSyncService.PrepareExport), поэтому адрес, существующий лишь как
    /// подстановка в коде, до соседей не доезжает, а страница «Хранилище» на новой машине выглядит
    /// ненастроенной. Здесь он становится обычной строкой настройки и дальше живёт как все: правится
    /// руками, синхронизируется, показывается в диффе. Разовый флаг — как у миграций выше: если
    /// адрес потом осознанно сменят, повторный проход его не вернёт.</summary>
    private void SeedHostingAddressesOnce()
    {
        const string doneFlag = "migration_hosting_addresses_seeded";
        if (GetSetting(doneFlag) == "true") return;

        foreach (var (key, value) in Services.ConfigService.PresetDefaults)
            if (GetSetting(key) == "")
                SetSetting(key, value);
        SetSetting(doneFlag, "true");
    }

    /// <summary>Разово переписывает на наклейке «инструкцию» в «руководство по эксплуатации».
    /// Поправка: «кст текст не инструкция, а руководство по эксплуатации» — эту строку читает
    /// заказчик, и документ, который он по наклейке открывает, называется именно так.
    ///
    /// Меняется ТОЛЬКО нетронутое умолчание: если текст правили руками (а он для того и настраиваемый
    /// — у разных шкафов он разный), он остаётся как есть. Умолчания в коде мало: тексты, однажды
    /// сохранённые в окне «QR и этикетка», лежат в settings и подстановку из кода перекрывают.
    ///
    /// Внутренние имена при этом НЕ трогаются: папка «Инструкция» на диске, instructions_path,
    /// InstructionNaming — их читает не заказчик, а диск и синхронизация.</summary>
    private void RenameLabelInstructionTextsOnce()
    {
        const string doneFlag = "migration_label_manual_wording";
        if (GetSetting(doneFlag) == "true") return;

        foreach (var (key, legacy, fresh) in new[]
                 {
                     ("label_headline", Services.LabelLayout.LegacyHeadline, Services.LabelLayout.DefaultHeadline),
                     ("label_hole_text", Services.LabelLayout.LegacyHoleText, Services.LabelLayout.DefaultHoleText),
                 })
        {
            if (GetSetting(key) == legacy) SetSetting(key, fresh);
        }

        SetSetting(doneFlag, "true");
    }

    /// <summary>Разовое приведение ОФОРМЛЕНИЯ этикетки к новым умолчаниям — и защита местного
    /// оформления от чужого общего конфига.
    ///
    /// Просьба была такая: по умолчанию «Руководство по эксплуатации» полосой сверху, рамки нет,
    /// ссылки текстом нет, код справа, в центре кода AMPERUS (ложится в две строки: AMPE / RUS).
    /// Новые умолчания стоят в LabelLayout.Default, но их одних мало: на машине, которая эти
    /// настройки хоть раз сохраняла, в settings уже лежат прежние значения, и умолчание из кода до
    /// неё не доедет никогда. Поэтому здесь прежние умолчания переписываются новыми — и ТОЛЬКО
    /// прежние умолчания: то, что человек подобрал сам, не трогается.
    ///
    /// <b>И отдельно — отметка «правили здесь».</b> Она ставится на ВСЕ ключи оформления, включая
    /// те, что мы не переписывали. Без неё эта миграция бессмысленна: приём общего конфига идёт сам
    /// каждые несколько минут, и первый же приехавший снимок (снятый до всего этого, с прежним
    /// оформлением) вернул бы всё назад — ровно тот механизм, из-за которого «не сохраняются
    /// настройки дизайна» (см. ConfigSyncService.EditedHereLater). Общий конфиг это не отменяет:
    /// экспорт администратора, сделанный ПОСЛЕ обновления, свежее отметки и по-прежнему
    /// раскатывает единое оформление на всех.</summary>
    private void ApplyLabelDesignDefaultsOnce()
    {
        const string doneFlag = "migration_label_design_defaults";
        if (GetSetting(doneFlag) == "true") return;

        // (ключ, прежнее умолчание, новое умолчание). Пары читаются как «если тут до сих пор стоит
        // то, чего никто не выбирал, — поставить то, о чём попросили».
        foreach (var (key, was, now) in new[]
                 {
                     ("label_qr_place", "Auto", Services.QrPlacement.Right.ToString()),
                     ("label_headline_place", "Auto", Services.HeadlinePlacement.Top.ToString()),
                     ("label_show_frame", "true", "false"),
                     ("label_show_link", "true", "false"),
                     ("label_hole_text", Services.LabelLayout.LegacyHoleTextRe, Services.LabelLayout.DefaultHoleText),
                 })
        {
            if (HasSetting(key) && GetSetting(key) == was) SetSetting(key, now);
        }

        MarkSettingsEditedLocally(Services.LabelLayout.SyncedKeys, DateTime.Now);
        SetSetting(doneFlag, "true");
    }

    /// <summary>Начальный пароль нужен только новой установке. Вызывается исключительно при
    /// создании схемы: на обновлении пустой пароль должен оставлять парольный вход закрытым.</summary>
    private void SeedDefaultAdminPasswordHash()
    {
        if (GetSetting("admin_password") == "")
            SetSetting("admin_password", PasswordHasher.Hash("12345"));
    }

    /// <summary>Отдельный начальный пароль верхней роли — только для новой установки.
    /// Его отсутствие в существующей базе не даёт права завести общеизвестный секрет.</summary>
    private void SeedDefaultSuperAdminPasswordHash()
    {
        if (GetSetting("superadmin_password") == "")
            SetSetting("superadmin_password", PasswordHasher.Hash("12345"));
    }

    /// <summary>Разовая миграция: если admin_password/programmer_password в settings уже хранятся
    /// открытым текстом (кто-то менял пароль через Настройки ДО этого фикса — реальный кастомный
    /// пароль, не дефолт "12345" из SeedDefaultAdminPasswordHash выше, который уже сеет хеш), они
    /// перехешируются на месте. Пустой programmer_password — осознанное «пароль не задан», не
    /// трогается (см. ConfigService.SetProgrammerPassword/VerifyProgrammerPassword). Флаг-маркер —
    /// тот же приём, что и в ResetAppStartMinimizedDefaultOnce выше: гарантирует, что миграция
    /// реально одноразовая (хотя PasswordHasher.IsHashed и без флага делает повторный проход
    /// безопасным no-op'ом — флаг просто экономит эту проверку на каждом старте).</summary>
    private void MigratePlaintextPasswordsToHashesOnce()
    {
        const string doneFlag = "migration_password_hash_done";
        if (GetSetting(doneFlag) == "true") return;

        foreach (var key in new[] { "admin_password", "programmer_password" })
        {
            var value = GetSetting(key);
            if (!string.IsNullOrEmpty(value) && !PasswordHasher.IsHashed(value))
                SetSetting(key, PasswordHasher.Hash(value));
        }
        SetSetting(doneFlag, "true");
    }

    /// <summary>A cabinet type (group) must never exist without at least one subtype — "—" is the
    /// placeholder for "no real subtype division" (its folder sits directly under the group, see
    /// HierarchyService.PoCtrlFolder). Older databases (or the pre-fix Settings UI, which allowed
    /// creating a group with no subtype at all) could leave a group with zero subtype rows, which
    /// also silently broke SyncFwFromDisk for that group (it has nothing to iterate). Backfill here
    /// so every group is guaranteed at least one subtype row going forward.</summary>
    private void EnsureEveryGroupHasSubtype()
    {
        var groupIds = QueryInts("""
            SELECT id FROM equipment_groups WHERE id NOT IN (SELECT DISTINCT group_id FROM equipment_subtypes)
            """);
        foreach (var groupId in groupIds)
        {
            var name = ExecuteScalar("SELECT name FROM equipment_groups WHERE id=@g",
                cmd => cmd.Parameters.AddWithValue("@g", groupId)) as string ?? "";
            if (IsSeedDeleted(SeedSubtype, name, "—")) continue;
            ExecuteNonQuery(
                "INSERT INTO equipment_subtypes(group_id,name,prefix,folder_name,sort_order,sync_id) VALUES(@g,'—',0,@f,0,@sy)",
                cmd =>
                {
                    cmd.Parameters.AddWithValue("@g", groupId);
                    cmd.Parameters.AddWithValue("@f", name);
                    cmd.Parameters.AddWithValue("@sy", Guid.NewGuid().ToString());
                });
        }
    }

    /// <summary>Закрытие базы НЕ ИМЕЕТ ПРАВА УРОНИТЬ ПРОГРАММУ.
    ///
    /// Два автоматических отчёта о сбое (16 и 17.12.2026, у наладчика на рабочей машине):
    /// NullReferenceException из Microsoft.Data.Sqlite.SqliteConnection.Close(), вызванного отсюда
    /// при закрытии главного окна. Внутри драйвера это происходит, когда соединение уже закрыто
    /// или брошено не своим потоком — на выходе из программы, где рядом доживают фоновые задачи,
    /// случай обычный. Исправить драйвер мы не можем, да и чинить тут нечего: база в этот момент
    /// уже не нужна никому, а человек видит окно «программа аварийно завершилась» на ровном месте
    /// и заводит тикет.
    ///
    /// Поэтому исключение здесь глотается молча и ТОЛЬКО здесь: это не «на всякий случай», а
    /// последняя строчка жизни объекта, после которой делать всё равно нечего. Любая другая работа
    /// с базой по-прежнему падает громко.</summary>
    public void Dispose()
    {
        try
        {
            _conn.Dispose();
        }
        catch (Exception)
        {
            // Нечего делать и некому сообщать: программа закрывается.
        }
    }
}
