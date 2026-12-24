using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Infrastructure;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Services;

/// <summary>Прочитанный и разобранный общий конфиг с сетевого диска — результат дисковой фазы,
/// который дальше разбирают уже против локальной БД (см. ConfigSyncService.CheckForUpdateAsync).
/// Revision/Changes — то, что дал маркер Конфиг\revision.json (см. ISyncTransport); Revision=0 и
/// Changes=null означают «маркера на этом диске ещё нет», т.е. legacy-путь по exported_at.</summary>
public record SharedConfigSnapshot(string Path, JsonObject RootNode, HierarchyExportData Hierarchy, int Revision = 0, List<SyncChangeEntry>? Changes = null)
{
    public string ExportedAt => RootNode["exported_at"]?.GetValue<string>() ?? "";
    public string ExportedBy => RootNode["exported_by"]?.GetValue<string>() ?? "?";

    /// <summary>«Эталонная синхронизация» (см. NetworkSyncView — кнопка «Сделать это состояние
    /// эталонным для всех» и ConfigSyncService.PrepareExport) — true, когда снимок собран
    /// authoritative-экспортом администратора: тогда Apply/ApplyAsync передают этот флаг в
    /// Database.ImportHierarchyData, и для восьми справочных сущностей (типы шкафов, подтипы,
    /// контроллеры, модификации, производители, теги, оба списка расширений) применяется полная
    /// замена — локальное отсутствует во входящем снимке значит «удалить» (с FK-предохранителем),
    /// а не «просто ещё не видели». Читается как computed-свойство из RootNode, а не отдельное
    /// поле записи — так Apply(configPath) (у которого нет отдельно сконструированного снимка с
    /// Authoritative-полем) получает то же значение автоматически, без изменения сигнатуры.
    /// Строковое "true"/"false", как и schema_version ниже — экономит отдельный JsonValue-тип.</summary>
    public bool Authoritative => RootNode["authoritative"]?.GetValue<string>() == "true";
}

internal record SharedConfigRead(SharedConfigSnapshot? Snapshot, string? Error, bool ReadSucceeded = false);

/// <summary>Revision/Changes — см. SharedConfigSnapshot. CriticalSchemaMismatch — входящий
/// schema_version отличается от того, что понимает эта версия приложения (см.
/// ConfigSyncService.CurrentSchemaVersion): применяется всё равно (см. п.5 дизайна — «критическое
/// расхождение применяется принудительно с уведомлением»), это поле только чтобы
/// MainWindowViewModel мог отдельно, заметно об этом уведомить.</summary>
public record ConfigUpdateInfo(string ConfigPath, string ExportedAt, string ExportedBy, int SettingsChanged, ImportCounts Diff, int Revision = 0, List<SyncChangeEntry>? Changes = null, bool CriticalSchemaMismatch = false);
public record ConfigApplyResult(int SettingsApplied, ImportCounts Counts, string ExportedAt, string ExportedBy);
public record ConfigExportResult(string ExportedAt, string ExportedBy, HierarchyExportData Hierarchy);

/// <summary>Shared logic behind Настройки → Общие → «Импорт с диска» AND the startup config-update
/// banner — both must skip/apply the exact same keys, or the banner's preview would promise
/// something the manual button (or vice versa) doesn't actually do.</summary>
public static partial class ConfigSyncService
{
    /// <summary>Keys that are never copied from the shared config onto this machine: identity
    /// (passwords) and paths that describe THIS machine's own local layout rather than a shared
    /// fact about the equipment catalog. Everything else (equipment catalog data) is NOT read from
    /// this flat key/value map at all — it's read as structured hierarchy data instead and merged
    /// via Database.ImportHierarchyData below, unconditionally.</summary>
    private static readonly HashSet<string> SkipKeys = new()
    {
        "exported_at", "exported_by", "source_root_path", "equipment_groups", "equipment_subtypes",
        "controller_models", "controller_modifications", "param_manufacturers", "tags",
        "allowed_extensions", "allowed_extensions_hmi", "allowed_extensions_schematic", "fw_version_reservations", "fw_versions", "param_files", "app_users",
        "flat_list_state", "schema_version", "authoritative",
        // Подпись снимка и список подключений (см. Database.SyncParticipants): это служебные поля
        // конверта, а НЕ настройки. Забыть их здесь — значит, что каждая синхронизация считает
        // чужую версию «изменившейся настройкой»: баннер «поступили изменения» загорается на
        // пустом месте, а узкая отправка прошивки перестаёт быть узкой. Ровно это и поймали тесты.
        "sender_origin_id", "sender_version", "participants",
        // Список сеансов — тот же случай, что «participants» выше: это массив в конверте снимка, а
        // не настройка. Забыть его здесь — значит снова зажечь «поступили изменения» на каждом
        // чужом тике отметки живого сеанса.
        "sessions",
        // Признак «снимок умеет sync_id/тумбстоуны у файлов параметров» (см.
        // HierarchyExportData.ParamFilesHaveSync) — скалярный bool в корне файла, как authoritative
        // выше, поэтому проверки «это не массив/объект» мало и имя обязано быть здесь.
        "param_files_have_sync",
        // ⚠️ ЛИЧНАЯ РАССЫЛКА — настройка КОНКРЕТНОГО человека на КОНКРЕТНОЙ машине, и уезжать она не
        // должна ни при каких условиях: уехав, она применилась бы к коллегам, то есть ровно
        // наоборот тому, ради чего заводилась («наладчик не может настроить себе рассылку и опять
        // весь спам получает»). Обмен настроек идёт по ЧЁРНОМУ списку — всё, что не перечислено
        // здесь, едет на все машины; поймано тестом PersonalEmailTests, а не рассуждением.
        "my_email", "my_email_categories",
    };

    /// <summary>Версия формата общего конфига — сегодня меняется только вместе с реальной сменой
    /// схемы обмена (не с каждым мелким полем). Записывается в каждый экспорт (см. PrepareExport) и
    /// сверяется на приёме (см. Analyze) — расхождение считается «критическим уровнем» из п.5
    /// дизайна синхронизации: применяется принудительно (ничего не блокируем), но
    /// MainWindowViewModel обязан заметно уведомить об этом оператора через
    /// ConfigUpdateInfo.CriticalSchemaMismatch, а не проглотить молча.</summary>
    private const int CurrentSchemaVersion = 1;

    /// <summary>Сколько последних записей журнала изменений хранит маркер ревизии — см.
    /// SyncRevisionMarker.Changes и BumpRevisionMarkerCas.</summary>
    private const int MaxChangelogEntries = 50;

    /// <summary>Единственная точка, через которую ConfigSyncService обращается к каналу обмена —
    /// сегодня всегда файловая шара (см. FileShareTransport), но переключить канал на будущий
    /// HTTPS/WebDAV/обратный прокси — это заменить одну эту строку, без изменений во всей остальной
    /// логике ниже. Публичное поле (не readonly) — тесты могут подменить фабрику своей реализацией
    /// ISyncTransport, не трогая файловую систему вовсе.</summary>
    public static Func<string, ISyncTransport> TransportFactory { get; set; } = root => new FileShareDataSource(root).CreateConfigTransport();

    /// <summary>Настройка — это всегда скалярное значение; массивы и объекты в корне файла — это
    /// выгрузка иерархии, которая читается отдельно (см. SkipKeys выше). Список имён приходится
    /// дополнять руками при каждом новом разделе выгрузки, и забытое имя раньше означало не мягкий
    /// промах, а исключение GetValue&lt;string&gt;() на всю проверку обновлений («The node must be of
    /// type 'JsonValue'») — то есть баннер обновления молча ломался целиком. Проверка по типу узла
    /// закрывает этот класс ошибок независимо от полноты списка.</summary>
    /// Вторая половина той же страховки: настройка — это всегда СТРОКА (settings хранит строки), а
    /// служебные скаляры выгрузки (authoritative, param_files_have_sync) — bool. Проверка «строка ли
    /// это на самом деле» ловит забытое имя мягким промахом вместо того же исключения
    /// GetValue&lt;string&gt;() («An element of type 'True' cannot be converted to a 'System.String'»).
    private static bool IsSetting(KeyValuePair<string, JsonNode?> kv) =>
        (kv.Value is null || (kv.Value is JsonValue v && v.TryGetValue<string>(out _)))
        && !SkipKeys.Contains(kv.Key) && !IsPerMachineSetting(kv.Key);

    /// <summary>Настройка, которая никогда не уезжает в общий конфиг и никогда из него не читается:
    /// либо она перечислена в <see cref="SkipSettingsKeys"/>, либо это отметка о выполненной разовой
    /// миграции.
    ///
    /// <b>Про отметки миграций.</b> Каждая из них (Database.RunDataMigrations) означает «на ЭТОЙ
    /// базе разовая правка уже сделана» и обязана оставаться местной. Уехав в общий конфиг, такая
    /// отметка приезжает на машину, где миграция ещё НЕ выполнялась, и отменяет её навсегда: флаг
    /// стоит, работа не сделана, и повторить её нечем — миграции по построению одноразовые.
    /// Проверка по префиксу, а не списком: список пришлось бы дополнять руками при каждой новой
    /// миграции, а забытое имя — это молча пропущенная миграция на чужой машине, то есть ровно та
    /// поломка, которую заметят в последнюю очередь.</summary>
    private static bool IsPerMachineSetting(string key) =>
        ConfigService.IsLocalNotificationSetting(key) ||
        ConfigService.IsLocalEthernetProfileSetting(key) ||
        SkipSettingsKeys.Contains(key) || key.StartsWith(MigrationFlagPrefix, StringComparison.Ordinal)
        || key.StartsWith(DesignExperiments.KeyPrefix, StringComparison.Ordinal);

    /// <summary>Префикс отметок выполненных разовых миграций — см. <see cref="IsPerMachineSetting"/>
    /// и Database.RunDataMigrations, где они и заводятся.</summary>
    public const string MigrationFlagPrefix = "migration_";

    /// <summary>Настройки, которые НИКОГДА не уезжают в общий конфиг — то, что у каждой машины
    /// действительно своё: пароли/хеши, локальные пути и буквы дисков, выбор шнурка/адаптера у
    /// лоадера, per-machine watermark'и синхронизации, состояние окон. Всё, чего здесь НЕТ, —
    /// синхронизируется: и справочник оборудования (он идёт отдельным слиянием иерархии, мимо этого
    /// плоского списка вовсе), и часть настроек-политик из этого же плоского map'а.
    ///
    /// Политика единого входа СИНХРОНИЗИРУЕТСЯ намеренно (её здесь специально НЕТ): способ входа
    /// (ad_auth_mode), домен (ad_domain), адрес HTTP-проверки пароля (ad_http_url), сопоставление
    /// групп ролям (ad_group_*), параметры Keycloak/OIDC (oidc_authority/oidc_client_id/
    /// oidc_groups_claim). Это одинаковые для всех машин переносимые значения (ни путей, ни букв
    /// дисков), и администратор задаёт их ОДИН раз, после чего они доезжают до
    /// всех через тот же общий конфиг, а не настраиваются на каждой машине руками. Совместимость со
    /// старым клиентом сохраняется механикой IsSetting: клиент, у которого эти ключи ещё в его
    /// SkipSettingsKeys, просто не применит их из общего конфига (и не запишет в свой экспорт) —
    /// сломать его новый ключ не может. Пароли/хеши при этом не уезжают НИКОГДА (они здесь остаются).
    ///
    /// А вот саму реакцию на политику — включён ли гейт входа (ad_require_login) и когда сюда
    /// последний раз входили (ad_last_login) — держим локальными: это состояние КОНКРЕТНОЙ машины, а
    /// не общее правило (обязательность входа задаётся значением по умолчанию в ConfigService, а не
    /// синхронизацией). Транспорт обмена (sync_transport/server_url) тоже локальный: переключение на
    /// сервер отрезает машины со старой версией и потому решается на каждой машине отдельно.</summary>
    // Реестр дополняет исключения сам: новая личная проба не должна стать общей политикой.
    private static readonly HashSet<string> SkipSettingsKeys = new(DesignExperiments.All.Select(x => x.Key), StringComparer.Ordinal)
    {
        // Реквизиты будущего моста настраиваются локально: публикация пока не согласована.
        "bridge_address", "bridge_port", "bridge_tls", "bridge_user", "bridge_password",
        ConfigService.SharedDataActivityKey,
        // Своя версия и свой идентификатор установки — местные по определению: уехав в общий
        // конфиг, они сделали бы все машины одной (та же причина, что у fw_usage_origin_id).
        // Политика "min_app_version" здесь СОЗНАТЕЛЬНО отсутствует — она общая и должна доезжать
        // до всех, в этом её смысл.
        Core.Data.Database.OwnAppVersionKey,
        // Функция третьего диска убрана (инструкции теперь только на первом диске + хостинг), но его
        // ключи third_disk_path/third_disk_shortcuts/instruction_duplicate_on_first_disk остаются в
        // списке пропуска: если у кого-то на старом клиенте они ещё лежат в базе, пусть не уезжают в
        // общий конфиг и не будят их у других. Никто их больше не читает.
        "root_path", "second_disk_path", "third_disk_path", "third_disk_shortcuts",
        "instruction_duplicate_on_first_disk",
        // Ключи доступа к хранилищу на хостинге (s3_access_key/s3_secret_key) ЗДЕСЬ СОЗНАТЕЛЬНО
        // ОТСУТСТВУЮТ — они синхронизируются, ровно как политика единого входа выше. Администратор
        // вводит их ОДИН раз, после чего они доезжают до всех машин, которым положено выкладывать
        // инструкции на хостинг: иначе выложить инструкцию мог бы только тот, кто вписал ключ у
        // себя, а это никуда не годится. Доступ на запись в бакет предприятия — осознанное решение,
        // синхронизировать его МОЖНО (инструмент внутренний).
        //   • Secret Access Key едет в снимке ЗАШИФРОВАННЫМ (см. ConfigService.S3SecretKey — префикс
        //     "enc:" поверх ConfigFileCrypto): в БД он и так лежит шифротекстом, а GetAllSettings
        //     отдаёт значение как есть, поэтому в общий конфиг попадает та же строка "enc:…". Ключ
        //     шифрования единый для всех машин (ConfigFileCrypto, не DPAPI), так что любая машина
        //     расшифрует то, что зашифровала другая, — а сам общий конфиг вдобавок ещё раз шифруется
        //     целиком при записи на шару.
        //   • Access Key ID — не секрет (это лишь идентификатор пары), уезжает как обычная строка.
        //   • Совместимость со старым клиентом держится механикой IsSetting: у клиента, где эти ключи
        //     всё ещё в его SkipSettingsKeys, они просто не применятся из общего конфига и не попадут в
        //     его экспорт — сломать его новый ключ не может (тот же приём, что и у политики входа).
        // Пароли/хеши (admin/programmer) при этом не уезжают НИКОГДА — они остаются ниже.
        "inspection_folder", "admin_password", "superadmin_password", "programmer_password",
        // РЕЗЕРВНЫЕ КОПИИ: сюда попали ровно два ключа из четырёх, и граница проходит там же,
        // где и всегда (политика конторы едет, местное и секреты — нет).
        //   • "backup_folder" — ПУТЬ, то есть описание ЭТОЙ машины: у кого-то шара под Z:, у кого-то
        //     её нет вовсе и копии ложатся в профиль. Уехав, он увёл бы чужие копии в несуществующую
        //     папку — то есть выключил бы копирование ровно там, где никто этого не заметит.
        //   • "backup_password" — пароль, которым архив шифруется перед выкладкой в ПУБЛИЧНО
        //     ЧИТАЕМЫЙ бакет, и он не уезжает НИКОГДА. Отличие от s3_secret_key, который как раз
        //     едет, принципиальное: ключ S3 — пропуск на запись во внутренний инструмент, а этот
        //     пароль — единственное, что отделяет копию базы в открытом интернете от чтения кем
        //     угодно. Положить его в общий конфиг (который сам ложится в эту же копию) значило бы
        //     свести всю защиту к ключу, лежащему внутри exe.
        // А вот "backup_enabled", "backup_keep_days" и "backup_to_s3" здесь СОЗНАТЕЛЬНО отсутствуют:
        // это политика предприятия, администратор задаёт её один раз (см. ConfigService.BackupEnabled).
        // Обе отметки (удачи и попытки) — такие же местные watermark'и, как config_last_synced_at:
        // приехав с чужой машины, свежая отметка отменила бы копию там, где её не снимали ни разу.
        "backup_folder", "backup_password",
        Core.Services.ConfigService.BackupLastAtKey, "backup_last_try_at",
        // АВТОМАТИЧЕСКАЯ ДИАГНОСТИКА — та же граница: политика едет, отметки остаются.
        //
        // Сам выключатель ("disk_snapshot_auto") здесь СОЗНАТЕЛЬНО отсутствует: администратор
        // включает или выключает сбор один раз на всё предприятие, как backup_enabled выше.
        //
        // А три отметки местные, и каждая по своей причине:
        //   • "disk_snapshot_auto_at"/"disk_snapshot_auto_try_at" — обычные watermark'и: приехав
        //     с чужой машины, свежая отметка отменила бы слепок там, где его не снимали ни разу;
        //   • "disk_snapshot_auto_hash" — отпечаток ПОСЛЕДНЕГО ОТПРАВЛЕННОГО этой машиной слепка.
        //     Именно он гасит повторы («содержимое не изменилось — не шлю»), и уехав в общий
        //     конфиг, он заткнул бы отправку у всех разом: чужая машина решила бы, что этот диск
        //     уже описан, хотя сама не отправляла ничего. Дедупликация между машинами и так
        //     работает — отпечаток считается от содержимого описи, без имени машины и времени
        //     (см. DiskSnapshot.ContentFingerprint), — и ломать её местной подменой не надо.
        //   • "app_log_sent_at" — «когда ЭТА машина отправляла свой журнал». Журналы у машин
        //     разные по определению, и общая отметка оставила бы без журнала всех, кроме одной.
        //   • "disk_snapshot_last_at" — отметка СТАРОЙ выкладки слепка в бакет. Местная по той же
        //     причине, что и две первые; в списке её до сих пор не было — просто недосмотр,
        //     выяснившийся при заведении соседних ключей.
        "disk_snapshot_auto_at", "disk_snapshot_auto_try_at", "disk_snapshot_auto_hash",
        "disk_snapshot_last_at", Core.Services.ConfigService.AppLogSentAtKey,
        // УБОРКА ЛОКАЛЬНЫХ КОПИЙ ПРОШИВОК — ЦЕЛИКОМ ЛИЧНАЯ, все четыре ключа.
        //
        // Отметка «когда здесь последний раз чистился кэш» была здесь всегда: приехав с чужой
        // машины, свежая отметка отменила бы уборку там, где она не проходила ни разу, — и кэш
        // рос бы вечно.
        //
        // Сама политика (режим, дни, потолок в ГБ) раньше была ОБЩЕЙ, и это было следствием места:
        // ручка жила на администраторской вкладке «Чистка диска», наладчик её не видел вовсе, и
        // общей она хотя бы доезжала до всех. Теперь ручка в «Общих» и видна каждой роли, поэтому
        // настройка возвращается туда, где ей и место, — к оформлению и личным привычкам
        // ("theme", "accent", "glass_opacity", "search_show_all_versions" рядом).
        //
        // Граница между личным и политикой конторы здесь такая: ПОЛИТИКА описывает предприятие и
        // одинакова на любой машине (адреса дисков, способ входа, ключи хранилища, минимальная
        // версия) — её задают один раз, и она обязана доехать до всех. ЛИЧНОЕ описывает этот
        // компьютер и этого человека: тема, акцент, прозрачность стекла, режим показа версий — и
        // вот это, «сколько прошивок держать у себя на диске». Диск у каждого свой: у одного
        // ноутбук на 256 ГБ, с которым ездят на объекты без сети, у другого стационар, где места
        // не жалко. Уехав в общий конфиг, чужой потолок выметал бы кэш там, где его как раз
        // копили, — и выглядело бы это как «настройка не сохраняется» (ровно та же жалоба, что
        // была про акцентный цвет).
        "local_cleanup_last_run", "local_cleanup_mode", "local_cleanup_keep_days", "local_cleanup_max_gb",
        // "accent" рядом с "theme" не случайно: оформление — личное дело каждого. Тема была здесь
        // с самого начала, а акцентный цвет забыли, и получалось несогласованно — свой цвет уезжал
        // ко всем, чужой приезжал и затирал подобранный. Для человека это выглядело как «цвет не
        // сохраняется»: он сохранялся, просто ближайшая синхронизация возвращала чужой.
        // "glass_opacity" — ровно та же логика, что у "theme" и "accent": оформление личное. Уехав,
        // настройка увела бы чужое стекло туда, где человек её и не трогал.
        // "moderation_diag_sent_at" — отметка «эта машина уже отправляла снимок очереди модерации
        // сегодня». Уехав в общий конфиг, она заткнула бы отправку у ВСЕХ остальных, а снимок нужен
        // как раз с разных машин — в сравнении двух наборов и есть весь смысл (см.
        // App/Services/ModerationDiagnosticsReporter).
        // "hmi_miss_diag_sent" — ровно та же отметка, только про «у этой версии не нашлась панель»
        // (App/Services/HmiLookupDiagnosticsReporter): список версий, про которые эта машина сегодня
        // уже написала. Уехав в общий конфиг, она заткнула бы след у всех остальных — а случай нужен
        // как раз с той машины, где он виден.
        "current_role", "theme", "accent", "glass_opacity", "keep_archives", "image_server_port",
        // Вид кнопки QR экономит место на конкретном экране и не должен менять карточки коллег.
        "qr_instruction_icon_only",
        // Формат просмотра — личный выбор, как тема: чужой конфиг не должен отменять откат к PDF.
        "interactive_instructions",
        "moderation_diag_sent_at",
        // "label_print_auto_close" — привычка человека за этим компьютером, как тема и прозрачность
        // стекла. Уехав, она закрывала бы окно печати тому, кто об этом не просил.
        "label_print_auto_close", "hmi_miss_diag_sent",
        "sync_interval_min", "quick_apps",
        // Мобильный доступ — целиком про КОНКРЕТНЫЙ компьютер. Токен (он же пропуск в базу этой
        // машины) уехав, открыл бы чужие Finder'ы тому, кто узнал одну ссылку; «включён» уехав,
        // поднял бы слушающий сокет там, где об этом никто не просил; порт — такая же местная
        // настройка, как и порт приёма фото рядом.
        "mobile_access_token", "mobile_access_enabled", "mobile_server_port", FinderMobileServer.PathKey,
        // "search_show_all_versions" — РЕЖИМ ПРОСМОТРА, а не настройка конторы, и уезжать он не
        // должен по той же причине, что тема и акцент.
        //
        // Пока его здесь не было, галочку «Показывать все версии» стоило включить ОДНОМУ человеку —
        // и она приезжала ко всем: у остальных поиск начинал показывать каждую версию отдельной
        // строкой, включая заменённые более свежими. Выглядело это как поломка выдачи, причём
        // совершенно необъяснимая: «я никогда эту галочку не ставил» — и это чистая правда, её
        // поставил коллега. Ровно тот же случай, что был с акцентным цветом.
        "search_show_all_versions",
        // ВНИМАНИЕ: ad_domain, ad_auth_mode, ad_http_url, ad_group_* и oidc_authority/oidc_client_id/
        // oidc_groups_claim ЗДЕСЬ СОЗНАТЕЛЬНО ОТСУТСТВУЮТ — это политика единого входа, она
        // синхронизируется (см. doc-комментарий поля выше). Локальными остаются только транспорт
        // обмена и лоадер: свой шнурок/переходник в шкаф, свой экземпляр Loader, выбор fileshare/
        // сервер. Уехав в общий конфиг, любая из них ломала бы соседей.
        "sync_transport", "server_url", "server_key",
        "loader_exe_path", "loader_connection_mode", "loader_plc_ip", "loader_network_adapter",
        "loader_check_link", "loader_link_timeout_ms", "loader_format_default",
        "loader_update_kernel_default", "loader_last_target",
        // Профили переносим отдельными ключами, последний выбор принадлежит этой машине.
        ConfigService.LastEthernetProfileKey,
        "app_update_path", "app_auto_update", "fw_auto_update_dirs", "config_last_synced_at", "config_last_checked_at",
        // config_last_pushed_at — тот же per-machine watermark, что и два соседних выше, но раньше
        // (до этого фикса) сюда не был добавлен: FinishExport пишет его ПОСЛЕ того, как первый
        // экспорт уже ушёл на диск, поэтому в первый payload он не попадал, а во ВТОРОЙ — уже попадал
        // (GetAllSettings() к тому моменту его уже видит) и утекал как "чужая настройка изменилась" —
        // ложный SettingsChanged=1 на приёмнике при полностью пустом реальном дифе. Обнаружено этим
        // же раундом правок (Задача 2/3 — тест на "нечего применять после второго экспорта").
        "config_last_pushed_at",
        // Снимок (хеш) синхронизируемого содержимого на момент последней отправки/приёма — чисто
        // машинно-локальный watermark: по нему плашка «готово к отправке» понимает, что правки
        // вернули справочник ровно к тому состоянию, что уже на диске (добавил тип и удалил его,
        // переименовал и вернул имя, поменял и вернул префикс) — отправлять тогда нечего, накопитель
        // очищается. В общий конфиг уходить не должен — у каждой машины он свой.
        "config_last_pushed_sig",
        "config_last_synced_revision",
        "scan_resolution_dpi", "config_push_interval_min", "onboarding_shown",
        "notification_categories_disabled", "notification_categories_muted_unread", "close_action", "inspection_auto_cleanup_days",
        "inspection_auto_cleanup_minutes", "quick_apps_display_mode", "app_start_minimized",
        "layout_fallback_enabled", "layout_fallback_threshold", "fw_usage_threshold", "last_whatsnew_shown_version",
        // Журнал изменений приложения — per-machine, как и last_whatsnew_shown_version рядом: это
        // история обновлений именно ЭТОЙ установки (что и когда здесь обновлялось), а не общий
        // справочник; уехав в общий конфиг, он смешал бы журналы разных машин.
        "app_changelog_history",
        // ЭТИКЕТКА: железо и подгонка — своё у каждой машины, оформление и тексты — общие.
        // Настройки принтера и сохранение их для этикетки — совсем не синхронизируемые параметры:
        // для каждой машины они уникальны. Общими остаются только оформление и тексты.
        // Своим считается всё, что описывает конкретный принтер и конкретную наклейку в нём: имя
        // принтера, размер наклейки, поля по сторонам, сдвиг протяжки, поворот содержимого под
        // рулон — то есть ровно то, что подставляет кнопка «Считать с драйвера принтера»
        // (PrinterPageFit). Приехав с чужой машины, любая из этих величин описывает чужое железо и
        // печатает мимо наклейки.
        //   • Совместимость со старым клиентом держится тем же приёмом, что у политики единого входа
        //     выше (механика IsSetting): клиент прежней версии эти ключи по-прежнему экспортирует, а
        //     мы их на приёме просто не применяем и в свой экспорт не пишем. Обмен от этого не
        //     ломается — ни в одну, ни в другую сторону.
        //   • label_margin_mm — прежнее единое поле. Ключ мёртвый в том же смысле, что third_disk_path
        //     наверху: его ещё пишет LabelLayout.SaveTo для старых версий программы, но читается он
        //     только там, где нет полей по сторонам. Синхронизировать его тем более незачем.
        // Общими остаются оформление и тексты: вид и положение кода, кегли, подпись назначения с её
        // положением и выравниванием, своя строка, подпись в центре кода, рамка, печать ссылки.
        "label_printer",
        "instruction_label_format", // выбор формата для следующих наклеек на этой машине
        "label_width_mm", "label_height_mm",
        "label_margin_mm", "label_margin_left_mm", "label_margin_top_mm",
        "label_margin_right_mm", "label_margin_bottom_mm",
        "label_offset_x_mm", "label_offset_y_mm",
        "label_rotation",
        // Шаблон паспорта, выбранный в окне печати в прошлый раз — привычка конкретного наладчика, а
        // не политика. Сама папка шаблонов и метка подстановки, наоборот, синхронизируются: шаблоны
        // общие, и метка в них должна быть одна на всех.
        "passport_template_last",
        // Развёрнута ли секция бокового меню «ДЛЯ НАЛАДЧИКА» — состояние окна на конкретной машине,
        // ровно как theme/close_action рядом: у соседа своя привычка, и навязывать ей свою незачем.
        "sidebar_setup_expanded",
        ConfigService.SidebarMenuCollapsedKey,
        RosterPushErrorKey, SessionsPushErrorKey,
        "ad_require_login", "ad_require_login_default_days", "ad_last_login",
        // «Докуда эта машина уже видела тикеты» и «включён ли подробный режим синхронизации» — оба
        // чисто машинно-локальные (см. ConfigService.TicketsLastSeenAt/SyncVerbose): у каждого
        // компьютера свой момент последнего просмотра и своя настройка отладки, в общий конфиг им
        // уезжать нельзя.
        "tickets_last_seen_at", "sync_verbose",
        "search_auto_sync", "loader_exe_path", "loader_format_default", "loader_update_kernel_default",
        "loader_last_target", "unified_plc_hmi_zone",
        // Кто эта машина в общей статистике выборов и какой сброс она уже выполнила у себя (см.
        // Database.FwUsage.cs). Оба ключа обязаны остаться локальными: уехавший в общий конфиг
        // origin сделал бы все машины одним источником — их вклады затирали бы друг друга, а
        // уехавшая отметка «сброс применён» отменяла бы сам сброс на остальных машинах.
        // Сама отметка сброса (fw_usage_reset_at) — наоборот, синхронизируемая, её здесь нет.
        Core.Data.Database.UsageOriginSettingKey, "fw_usage_reset_applied_at",
        // Докуда эта машина проиграла чужие hw-переписывания (см. ConfigService.HwRewriteAppliedAt /
        // ReplayHwRewrites ниже) — локальный watermark ровно как fw_usage_reset_applied_at слева.
        // Уехав в общий конфиг, он навязал бы всем чужую отметку и часть машин пропустила бы
        // переименования (или проиграла их не в том порядке).
        "hw_rewrite_applied_at",
        // Докуда эта машина проиграла чужие переносы версий на другой контроллер — тот же локальный
        // watermark, что hw_rewrite_applied_at слева, и по той же причине не синхронизируемый.
        "ctrl_reassign_applied_at",
        // «Делиться ли своим ручным весом» — решение КАЖДОЙ машины за свой вес, поэтому per-machine
        // (см. ConfigService.FwWeightShared). Уехав в общий конфиг, оно навязало бы всем чужой выбор.
        // Заметь: fw_usage_multiplier здесь СОЗНАТЕЛЬНО НЕТ — множитель популярности синхронизируемый
        // (общая политика поиска), см. ConfigService.FwUsageMultiplier.
        "fw_weight_shared",
    };

    public static string ConfigPathFor(string root) => Path.Combine(root, "Конфиг", "po_finder_config.json");

    /// <summary>Returns null if there's nothing new to offer (no shared drive, no file, or this
    /// machine already applied that exact export) — that's the expected steady state, so it's
    /// silent. Never throws — but if the share IS reachable and something about the shared config
    /// itself is broken (malformed JSON, permission error), that's an actionable problem, not a
    /// "no update" state, so it comes back via <paramref name="error"/> instead of vanishing —
    /// the caller can surface it (e.g. status bar) without blocking the app on it.</summary>
    public static ConfigUpdateInfo? CheckForUpdate(AppServices services, out string? error)
    {
        var localRevision = LocalWatermarkRevision(services);
        var source = services.Cfg.SharedDataSource();
        DrainInboxAsync(services, source.RootPath, background: false).GetAwaiter().GetResult();
        var read = ReadShared(source.RootPath, localRevision);
        if (read.ReadSucceeded) services.Cfg.RecordSharedDataAccess(source, write: false);
        error = read.Error;
        if (read.Snapshot is null) return null;

        try { return Analyze(services, read.Snapshot); }
        catch (Exception e) { error = e.Message; return null; }
    }

    /// <summary>Та же проверка, но чтение файла с сетевого диска (единственная её медленная часть)
    /// уходит в фоновый поток, а разбор диффа против БД остаётся на вызывающем — то есть на потоке
    /// UI. Так фоновый тик синхронизации перестал вешать окно на всё время, пока диск отвечает
    /// (см. MainWindowViewModel.CheckForConfigUpdateAsync и комментарий про одно SQLite-соединение
    /// в HierarchyService).</summary>
    public static async Task<(ConfigUpdateInfo? Info, string? Error, SharedConfigSnapshot? Snapshot)> CheckForUpdateAsync(AppServices services)
    {
        var source = services.Cfg.SharedDataSource();
        var root = source.RootPath;
        var localRevision = LocalWatermarkRevision(services);
        await DrainInboxAsync(services, root, background: true);
        var read = await Task.Run(() => ReadShared(root, localRevision));
        // История распечатанных ссылок — добавочный журнал, независимый от ревизии общего конфига:
        // её необходимо забирать и при неизменившейся ревизии, иначе изменения коллег не доедут.
        var historyError = await InstructionHistorySync.SyncAsync(services, root);
        if (historyError is not null) AppLog.Warn(AppLog.AreaDb, historyError);
        if (read.ReadSucceeded) services.Cfg.RecordSharedDataAccess(source, write: false);
        if (read.Snapshot is null) return (null, read.Error, null);

        try { return (Analyze(services, read.Snapshot), null, read.Snapshot); }
        catch (Exception e) { return (null, e.Message, null); }
    }

    /// <summary>Дисковая фаза: прочитать и разобрать общий конфиг. В БД не ходит (кроме передаваемого
    /// снаружи <paramref name="localWatermarkRevision"/> — это уже прочитанное вызывающим значение
    /// настройки, а не отдельный поход в БД внутри этого метода).
    ///
    /// Задача 2/3: СНАЧАЛА читаем только маркер ревизии (крошечный, незашифрованный файл) — если его
    /// revision не превышает то, что эта машина уже применяла, до чтения и расшифровки самого
    /// (потенциально тяжёлого на медленной шаре) конфига дело не доходит вовсе. Отсутствие маркера
    /// (marker is null — общий диск ещё не знает о ревизиях, более старая версия приложения на
    /// машине-экспортёре, или маркер повреждён гонкой записи) — откатываемся на прежнюю схему:
    /// читаем конфиг целиком, Analyze сравнивает exported_at как раньше.</summary>
    private static SharedConfigRead ReadShared(string root, int localWatermarkRevision)
    {
        var readSucceeded = false;
        try
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return new SharedConfigRead(null, null);

            var transport = TransportFactory(root);
            SyncRevisionMarker? marker;
            try { marker = transport.ReadRevisionAsync().GetAwaiter().GetResult(); }
            catch { marker = null; }
            readSucceeded = marker is not null;

            if (marker is not null && marker.Revision <= localWatermarkRevision)
                return new SharedConfigRead(null, null, readSucceeded);

            var bytes = transport.ReadConfigAsync().GetAwaiter().GetResult();
            if (bytes is null) return new SharedConfigRead(null, null, readSucceeded);
            readSucceeded = true;

            var (rootNode, hierarchyData) = ConfigSnapshot.ParseBytes(bytes);
            var path = ConfigPathFor(root);
            return new SharedConfigRead(new SharedConfigSnapshot(path, rootNode, hierarchyData, marker?.Revision ?? 0, marker?.Changes), null, readSucceeded);
        }
        catch (Exception e)
        {
            return new SharedConfigRead(null, e.Message, readSucceeded);
        }
    }

    /// <summary>БД-фаза: есть ли в прочитанном снимке что-то новое для этой машины.</summary>
    private static ConfigUpdateInfo? Analyze(AppServices services, SharedConfigSnapshot snap)
    {
        services.Cfg.SetConfigLastCheckedAt(DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"));

        // Ревизия ещё не в ходу на этом общем диске (снимок пришёл по legacy-пути — см. ReadShared,
        // marker is null) — то же самое сравнение по exported_at, что было всегда, поведение не
        // меняется ни для старых общих дисков, ни для уже существующих тестов/сценариев.
        if (snap.Revision <= 0)
        {
            if (string.IsNullOrEmpty(snap.ExportedAt) || string.CompareOrdinal(snap.ExportedAt, services.Cfg.ConfigLastSyncedAt()) <= 0)
                return null;
        }
        // else: ReadShared уже отфильтровал случай «ревизия не выросла» — сюда попадают только
        // снимки строго новее последнего применённого этой машиной маркера.

        var settingsChanged = CountSettingsChanges(services, snap.RootNode, snap.ExportedAt);
        var diff = services.Db.PreviewImportHierarchyData(snap.Hierarchy, snap.Authoritative);

        var incomingSchema = ParseSchemaVersion(snap.RootNode);
        var criticalSchemaMismatch = incomingSchema > 0 && incomingSchema != CurrentSchemaVersion;

        if (settingsChanged == 0 && diff.TotalChanges == 0 && !criticalSchemaMismatch)
        {
            // Статистика выборов прошивки — единственное, что применяется даже когда «применять
            // нечего»: она нарочно не считается изменением (иначе плашка «Поступили изменения»
            // срабатывала бы от каждого чужого поиска), а значит без этой строки чужие выборы
            // доезжали бы только за компанию с какой-нибудь правкой справочника.
            ApplySharedUsage(services, snap);

            // Нечего применять, но эта ревизия уже «найдена» — запоминаем её как достигнутую, иначе
            // следующий тик снова читал и разбирал бы тот же самый неизменившийся конфиг целиком
            // вместо дешёвой проверки одного маркера (см. ReadShared).
            if (snap.Revision > 0) SetLocalWatermarkRevision(services, snap.Revision);
            return null;
        }

        return new ConfigUpdateInfo(snap.Path, snap.ExportedAt, snap.ExportedBy, settingsChanged, diff,
            snap.Revision, NewChangesOnly(snap.Changes, LocalWatermarkRevision(services)), criticalSchemaMismatch);
    }

    /// <summary>Из журнала маркера — только те записи, которых эта машина ещё не видела. Журнал хранит
    /// последние MaxChangelogEntries записей ЦЕЛИКОМ, поэтому без этого отсева плашка перечисляла бы
    /// весь журнал заново при каждом изменении конфига, сколько бы записей в нём ни лежало.
    ///
    /// Записи без ревизии (Revision = 0) пишет старая версия приложения — их возраст неизвестен, и
    /// показываются они только машине, которая ещё ни разу ничего отсюда не применяла (watermark = 0):
    /// иначе после обновления приложения оператор один раз получил бы весь накопленный старый журнал.</summary>
    private static List<SyncChangeEntry>? NewChangesOnly(List<SyncChangeEntry>? changes, int localRevision)
    {
        if (changes is null) return null;
        return changes.Where(c => c.Revision > localRevision || (c.Revision == 0 && localRevision == 0)).ToList();
    }

    private static int ParseSchemaVersion(JsonObject rootNode) =>
        int.TryParse(rootNode["schema_version"]?.GetValue<string>(), out var v) ? v : 0;

    /// <summary>Watermark ревизии — «последняя ревизия маркера, которую эта машина уже применила
    /// (или подтвердила, что применять нечего)», хранится как обычная настройка через
    /// ConfigService.Get/Set напрямую (config_last_synced_revision в SkipSettingsKeys выше — никогда
    /// не уезжает в общий конфиг, per-machine ровно как config_last_synced_at/config_last_checked_at
    /// рядом с ним).</summary>
    private static int LocalWatermarkRevision(AppServices services) =>
        int.TryParse(services.Cfg.Get("config_last_synced_revision"), out var v) ? v : 0;

    private static void SetLocalWatermarkRevision(AppServices services, int revision) =>
        services.Cfg.Set("config_last_synced_revision", revision.ToString());

    /// <summary>Applies the shared config for real — used by both the manual Import button and the
    /// banner's "Обновить сейчас". Records exported_at as this machine's new sync watermark so the
    /// banner doesn't nag again for the same export.</summary>
    public static ConfigApplyResult Apply(AppServices services, string configPath, string currentRoot)
    {
        var (rootNode, hierarchyData) = Parse(configPath);
        var snap = new SharedConfigSnapshot(configPath, rootNode, hierarchyData);

        var (settingsApplied, counts) = ApplyToDatabase(services, snap, currentRoot);
        services.Hierarchy.SyncFwFromDisk(currentRoot);

        var exportedAt = Watermark(snap);
        services.Cfg.SetConfigLastSyncedAt(exportedAt);
        // Этот overload принимает голый путь, а не уже прочитанный SharedConfigSnapshot — маркер
        // ревизии перечитываем отдельно (тот же общий диск, currentRoot), чтобы watermark ревизии
        // (см. LocalWatermarkRevision) продвинулся вместе с exported_at. Никогда не двигаем его
        // назад — маркер мог оказаться временно недоступен/повреждён (см. FileShareTransport.
        // ReadRevisionAsync), это best-effort довесок к основному применению, а не источник истины.
        var newRevision = ReadCurrentRevision(currentRoot);
        if (newRevision > LocalWatermarkRevision(services)) SetLocalWatermarkRevision(services, newRevision);

        // Локальное содержимое теперь равно тому, что на диске — переустанавливаем базовую сигнатуру,
        // чтобы плашка «готово к отправке» не считала только что применённое своими исходящими правками.
        RebaselineContentSignature(services);
        return new ConfigApplyResult(settingsApplied, counts, exportedAt, snap.ExportedBy);
    }

    /// <summary>Задача 1 (эталонная синхронизация) — дисковая фаза предпросмотра разницы ПЕРЕД
    /// отправкой: читает ТЕКУЩИЙ общий конфиг с диска целиком, специально НЕ через revision-гейт
    /// ReadShared (тому нужен только «выросла ли ревизия относительно того, что применила ЭТА
    /// машина» — здесь нужно ровно то, что на диске СЕЙЧАС, независимо от того, что эта машина уже
    /// видела). Пустой HierarchyExportData(), если общего конфига на диске ещё нет вовсе (самая первая
    /// синхронизация вообще) — тогда предпросмотр справедливо покажет «добавится всё, что есть
    /// локально, удалится ничего».</summary>
    public static async Task<(HierarchyExportData? OnDisk, string? Error)> ReadCurrentDiskHierarchyAsync(string root)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            return (null, "Сетевой диск недоступен.");

        try
        {
            return await Task.Run(() =>
            {
                var transport = TransportFactory(root);
                var bytes = transport.ReadConfigAsync().GetAwaiter().GetResult();
                if (bytes is null) return (new HierarchyExportData(), (string?)null);

                var (_, hierarchy) = ConfigSnapshot.ParseBytes(bytes);
                return (hierarchy, (string?)null);
            });
        }
        catch (Exception e)
        {
            return (null, e.Message);
        }
    }

    /// <summary>Задача 1 — полный предпросмотр эталонной синхронизации: свой экспорт (то, что уйдёт
    /// в эталон) против того, что СЕЙЧАС лежит в общем конфиге на диске (см.
    /// ReadCurrentDiskHierarchyAsync выше и Database.PreviewAuthoritativeDiff за тем, почему это
    /// сравнение — по именам и лучшее доступное приближение, а не точный список того, что удалится
    /// на КАЖДОЙ чужой машине). Показывается в AuthoritativeDiffDialog перед подтверждением в
    /// NetworkSyncView.PushAuthoritative_Click.</summary>
    public static async Task<(AuthoritativeSyncDiff? Diff, string? Error)> PreviewAuthoritativeSyncAsync(AppServices services, string root)
    {
        var (onDisk, error) = await ReadCurrentDiskHierarchyAsync(root);
        if (error is not null) return (null, error);

        var local = services.Db.ExportHierarchyData();
        return (Database.PreviewAuthoritativeDiff(local, onDisk!), null);
    }

    private static int ReadCurrentRevision(string root)
    {
        try { return TransportFactory(root).ReadRevisionAsync().GetAwaiter().GetResult()?.Revision ?? 0; }
        catch { return 0; }
    }

    /// <summary>То же применение, но досмотр диска (SyncFwFromDisk — обход всех папок версий на
    /// сетевом диске, самая долгая часть всей синхронизации) выполняется в фоновом потоке. Обе
    /// БД-части остаются на вызывающем потоке: одно SQLite-соединение на приложение, гонки с UI не
    /// нужны (см. HierarchyService, блок про двухфазные операции).</summary>
    public static async Task<ConfigApplyResult> ApplyAsync(AppServices services, SharedConfigSnapshot snap, string currentRoot)
    {
        var (settingsApplied, counts) = ApplyToDatabase(services, snap, currentRoot);

        var plan = services.Hierarchy.PlanFwSync(currentRoot);
        var scan = await Task.Run(() => HierarchyService.ScanFwDisk(plan));
        services.Hierarchy.ImportFwCandidates(scan);

        var exportedAt = Watermark(snap);
        services.Cfg.SetConfigLastSyncedAt(exportedAt);
        // snap уже несёт ревизию, вычитанную ReadShared вместе с самим конфигом — повторно маркер не
        // перечитываем (в отличие от Apply(configPath) выше, у которого снимка нет). Тот же
        // «никогда не назад» guard — снимок мог быть построен ДО более свежего экспорта, который
        // случился, пока applyAsync выполнялся.
        if (snap.Revision > LocalWatermarkRevision(services)) SetLocalWatermarkRevision(services, snap.Revision);

        // См. Apply(): после приёма локальное содержимое совпадает с диском — сбрасываем базовую сигнатуру.
        RebaselineContentSignature(services);
        return new ConfigApplyResult(settingsApplied, counts, exportedAt, snap.ExportedBy);
    }

    /// <summary>Отметка «до какого экспорта эта машина уже дотянулась». У файла без exported_at её
    /// нет — пишем "?", как и до разбиения на фазы, чтобы watermark не оказался пустой строкой,
    /// которая сравнивается «меньше всего на свете» и заставляла бы пересинхронизироваться вечно.</summary>
    private static string Watermark(SharedConfigSnapshot snap) =>
        string.IsNullOrEmpty(snap.ExportedAt) ? "?" : snap.ExportedAt;

    /// <summary>Читает уже разобранный снимок в локальную БД: настройки, справочники, переезд путей.
    /// Быстро (локальный SQLite) — на диск здесь не ходят вообще.</summary>
    private static (int SettingsApplied, ImportCounts Counts) ApplyToDatabase(AppServices services, SharedConfigSnapshot snap, string currentRoot)
    {
        var oldRoot = snap.RootNode["source_root_path"]?.GetValue<string>() ?? "";

        int settingsApplied = 0;
        var localEdits = services.Db.LocalSettingEdits();
        foreach (var kv in snap.RootNode)
        {
            if (!IsSetting(kv)) continue;
            var incoming = kv.Value?.GetValue<string>() ?? "";
            if (!ShouldApplySetting(services, kv.Key, incoming)) continue;
            if (EditedHereLater(localEdits, kv.Key, snap.ExportedAt)) continue;
            services.Cfg.Set(kv.Key, incoming);
            // Отметку снимаем: приехавший снимок новее правки и уже её перекрыл. Держать её дальше
            // значило бы сравнивать с заведомо устаревшим временем каждый следующий приём.
            if (localEdits.ContainsKey(kv.Key)) services.Db.ClearLocalSettingEdit(kv.Key);
            settingsApplied++;
        }

        // Сброс статистики выборов — до импорта, который несёт чужие вклады: сначала обнуляем всё,
        // что было до сброса, потом принимаем то, что накопилось после него.
        ApplyUsageResetMark(services);

        // Проигрываем чужие переписывания hw модификаций ДО импорта fw_versions — это ключевой момент.
        // Автор правки уже переименовал строку 044 → 1321 у себя и на общей шаре; здесь мы так же
        // переименовываем СВОЮ строку 044 → 1321 на месте, чтобы натуральный ключ совпал с тем, что
        // несёт снимок. Сделай это ПОСЛЕ ImportHierarchyData — снимок вставил бы новую строку 1321
        // (наша 044 ещё цела), и получился бы дубль + фантом «нет папки на диске» (ровно та жалоба).
        ReplayHwRewrites(services, snap.Hierarchy, currentRoot);

        // Ровно по той же причине и ровно так же ДО импорта: контроллер входит в натуральный ключ
        // синхронизации (подтип+контроллер+version_raw), поэтому перенос версии на другой контроллер,
        // не проигранный заранее, выглядел бы для импорта как «под старым контроллером строка
        // пропала, под новым появилась новая» — фантом плюс дубль.
        ReplayCtrlReassigns(services, snap.Hierarchy, currentRoot);

        var counts = services.Db.ImportHierarchyData(snap.Hierarchy, snap.Authoritative);

        // Must run AFTER ImportHierarchyData, not before: RemapFwPaths rewrites the oldRoot prefix on
        // EXISTING fw_versions/param_files rows via a plain UPDATE. Running it first (as an earlier
        // version of this fix did) is a no-op for any row this import is about to INSERT for the
        // first time — so on a machine's very first sync, freshly-imported rows kept the exporting
        // machine's raw disk path untouched, exactly the bug this whole mechanism exists to fix.
        // Safe to always run after: rows already remapped in a previous Apply() no longer have the
        // oldRoot prefix, so re-running this is a harmless no-op for them.
        if (!string.IsNullOrEmpty(oldRoot) && oldRoot != currentRoot)
            services.Db.RemapFwPaths(oldRoot, currentRoot);

        return (settingsApplied, counts);
    }

    /// <summary>Тихий приём одной только статистики выборов прошивки — для случая, когда применять
    /// больше нечего. Идемпотентен: вклад каждой машины приходит снимком и заменяется целиком (см.
    /// Database.ImportFwUsage), повторное применение того же конфига ничего не удваивает.</summary>
    private static void ApplySharedUsage(AppServices services, SharedConfigSnapshot snap)
    {
        try
        {
            ApplyUsageResetMark(services);
            if (snap.Hierarchy.FwUsage is null) return;
            services.Db.ImportFwUsage(snap.Hierarchy.FwUsage.Select(u => new SharedFwUsageRow(u.Origin, u.QueryKey,
                u.SubtypeSyncId, u.ControllerSyncId, u.VersionRaw, u.Uses, u.LastUsedAt, u.Weight)), services.Db.UsageOriginId());
        }
        catch { /* статистика — вспомогательная вещь, срывать из-за неё синхронизацию нельзя */ }
    }

    /// <summary>Проигрывает приехавшие в снимке переписывания hw модификаций (см. ExportedHwRewrite,
    /// HierarchyService.ReplayControllerHwRewrite) — по одному разу на машину. Применяет только события
    /// строго новее локального watermark (ConfigService.HwRewriteAppliedAt): у событий точная ISO-
    /// отметка времени, сравнение строковое (лексикографически = хронологически при фиксированной
    /// ширине), тот же приём, что у fw_usage_reset_at. Пустой watermark (первый запуск / только что
    /// обновлённое приложение — как раз момент выката этой фичи) означает «применить все недавние»:
    /// переигрывание идемпотентно и семантически корректно — hw есть свойство модификации контроллера,
    /// значит ВСЕ строки этого контроллера со старым hw и должны переехать на новый; строк со старым hw
    /// нет — пустая операция.
    ///
    /// Контроллер резолвится по sync_id; если он на этой машине ещё не заведён/не соотнесён (самый
    /// первый контакт — sync_id проставит ImportHierarchyData ниже) — событие пропускаем: fw_versions
    /// приедут корректными прямо из снимка, переигрывать нечего. Watermark всё равно продвигаем до
    /// самого свежего события в снимке (включая пропущенные) — их результат уже отражён в снимке.</summary>
    private static void ReplayHwRewrites(AppServices services, HierarchyExportData hierarchy, string currentRoot)
    {
        var incoming = hierarchy.HwRewrites;
        if (incoming is null || incoming.Count == 0) return;

        var watermark = services.Cfg.HwRewriteAppliedAt();

        var withTs = incoming.Where(e => !string.IsNullOrEmpty(e.Ts)).ToList();
        if (withTs.Count == 0) return;
        var maxTs = withTs.Select(e => e.Ts).Max(StringComparer.Ordinal)!;

        foreach (var e in withTs
                     .Where(e => string.CompareOrdinal(e.Ts, watermark) > 0)
                     .OrderBy(e => e.Ts, StringComparer.Ordinal))
        {
            // sync_id — основной ключ, имя — запасной: sync_id контроллера приёмник перенимает у
            // отправителя только ВНУТРИ ImportHierarchyData, а это проигрывание идёт РАНЬШЕ него (см.
            // ApplyToDatabase). На первой же синхронизации, где переименование и важно, по sync_id
            // контроллер ещё не находится — тогда матчим по имени (у всех машин оно одно и то же),
            // иначе строка навсегда осталась бы фантомом. См. Database.GetControllerIdByName.
            var ctrlId = services.Db.GetControllerIdBySyncId(e.ControllerSyncId)
                         ?? services.Db.GetControllerIdByName(e.ControllerName);
            if (ctrlId is null) continue;
            try { services.Hierarchy.ReplayControllerHwRewrite(currentRoot, ctrlId.Value, e.OldHw, e.NewHw); }
            catch { /* одно переигрывание не должно валить всю синхронизацию */ }
        }

        if (string.CompareOrdinal(maxTs, watermark) > 0)
            services.Cfg.SetHwRewriteAppliedAt(maxTs);
    }

    /// <summary>Проигрывает приехавшие в снимке переносы версий на другую модель контроллера (см.
    /// ExportedCtrlReassign, HierarchyService.ReassignFwVersionToController) — по одному разу на
    /// машину, по тому же watermark-принципу, что ReplayHwRewrites выше
    /// (ConfigService.CtrlReassignAppliedAt, строгое «строго новее», сравнение строковое по точной
    /// ISO-отметке). Пустой watermark (первый запуск / только что обновлённое приложение — момент
    /// выката этой функции) означает «применить все недавние»: проигрывание идемпотентно, а версии,
    /// которую уже перенесли, под старым контроллером просто нет — тогда это пустая операция.
    ///
    /// Подтип и КАЖДЫЙ из двух контроллеров резолвятся по sync_id с запасным резолвом по имени: sync_id
    /// приёмник перенимает у отправителя лишь ВНУТРИ ImportHierarchyData, который идёт ПОСЛЕ этого
    /// проигрывания (см. ReplayHwRewrites — там та же ловушка стоила фантомной строки навсегда).
    /// Не нашли строку под старым контроллером — событие уже применено или версия сюда ещё не
    /// доехала: в обоих случаях делать нечего, снимок принесёт корректную строку сам.</summary>
    private static void ReplayCtrlReassigns(AppServices services, HierarchyExportData hierarchy, string currentRoot)
    {
        var incoming = hierarchy.CtrlReassignments;
        if (incoming is null || incoming.Count == 0) return;

        var watermark = services.Cfg.CtrlReassignAppliedAt();
        var withTs = incoming.Where(e => !string.IsNullOrEmpty(e.Ts)).ToList();
        if (withTs.Count == 0) return;
        var maxTs = withTs.Select(e => e.Ts).Max(StringComparer.Ordinal)!;

        foreach (var e in withTs
                     .Where(e => string.CompareOrdinal(e.Ts, watermark) > 0)
                     .OrderBy(e => e.Ts, StringComparer.Ordinal))
        {
            var subId = services.Db.GetSubtypeIdBySyncIdOrName(e.SubtypeSyncId, e.GroupName, e.SubtypeName);
            var oldCtrlId = services.Db.GetControllerIdBySyncId(e.OldControllerSyncId)
                            ?? services.Db.GetControllerIdByName(e.OldControllerName);
            var newCtrlId = services.Db.GetControllerIdBySyncId(e.NewControllerSyncId)
                            ?? services.Db.GetControllerIdByName(e.NewControllerName);
            if (subId is null || oldCtrlId is null || newCtrlId is null) continue;

            var fwId = services.Db.FindFwVersionIdByNaturalKey(subId.Value, oldCtrlId.Value, e.VersionRaw, excludeId: -1);
            if (fwId is null) continue;

            try { services.Hierarchy.ReassignFwVersionToController(currentRoot, fwId.Value, newCtrlId.Value, replay: true); }
            catch { /* одно переигрывание не должно валить всю синхронизацию */ }
        }

        if (string.CompareOrdinal(maxTs, watermark) > 0)
            services.Cfg.SetCtrlReassignAppliedAt(maxTs);
    }

    /// <summary>Сброс статистики, сделанный на другой машине. Отметка времени сброса едет в общем
    /// конфиге как обычная настройка, а «какой сброс эта машина уже выполнила» — локальный ключ:
    /// без него чужой снимок с уже пустой статистикой не смог бы обнулить местные числа (пустой
    /// список ничего не удаляет — он означает «мне нечего добавить», а не «удалите всё»).</summary>
    private static void ApplyUsageResetMark(AppServices services)
    {
        var incoming = services.Cfg.FwUsageResetAt();
        if (string.IsNullOrEmpty(incoming)) return;
        if (string.CompareOrdinal(incoming, services.Cfg.FwUsageResetAppliedAt()) <= 0) return;

        services.Db.ResetAllFwUsage();
        services.Cfg.SetFwUsageResetAppliedAt(incoming);
    }

    /// <summary>Writes the shared config file — used by the manual "Отправить сейчас"/"Экспорт на
    /// диск" buttons and the administrator's periodic auto-push timer. Throws if the shared drive
    /// isn't reachable; callers decide how to surface that (message box vs. a swallowed background
    /// tick). <paramref name="changeDescriptions"/> — человекочитаемые описания того, что именно
    /// отправляется (см. Database.SyncPendingChange), которые лягут в журнал маркера ревизии (см.
    /// BumpRevisionMarkerCas) и покажутся в плашке «Поступили изменения» на принимающих машинах.
    /// Null (по умолчанию — все существующие вызовы) означает «обычный полный экспорт без списка
    /// конкретных изменений», журнал получает одну общую запись.
    ///
    /// <paramref name="authoritative"/> — «Эталонная синхронизация» (см. NetworkSyncView, кнопка
    /// «Сделать это состояние эталонным для всех»): false для всех существующих вызовов (обычная
    /// отправка «Отправить сейчас»/автоотправка), true только когда администратор явно подтвердил
    /// полную замену справочника у всех получателей — см. SharedConfigSnapshot.Authoritative и
    /// Database.ImportHierarchyData(authoritative) о том, что именно это меняет на приёме.</summary>
    public static ConfigExportResult Export(AppServices services, string root, string exportedBy, IEnumerable<string>? changeDescriptions = null, bool authoritative = false,
        AuthoritativeOptions? options = null)
    {
        var prepared = PrepareExport(services, root, exportedBy, authoritative, options);
        WriteExport(prepared);
        services.Cfg.RecordSharedDataAccess(new FileShareDataSource(root), write: true);
        BumpRevisionMarkerCas(prepared.Root, exportedBy, changeDescriptions, authoritative);
        FinishExport(services, prepared);
        return prepared.Result;
    }

    /// <summary>То же самое, но запись файла на сетевой диск (и обновление маркера ревизии) идёт в
    /// фоновом потоке — сбор данных из БД и отметка «отправлено» остаются на вызывающем потоке.</summary>
    public static async Task<ConfigExportResult> ExportAsync(AppServices services, string root, string exportedBy, IEnumerable<string>? changeDescriptions = null, bool authoritative = false,
        AuthoritativeOptions? options = null)
    {
        var prepared = PrepareExport(services, root, exportedBy, authoritative, options);
        await Task.Run(() =>
        {
            WriteExport(prepared);
            BumpRevisionMarkerCas(prepared.Root, exportedBy, changeDescriptions, authoritative);
        });
        services.Cfg.RecordSharedDataAccess(new FileShareDataSource(root), write: true);
        FinishExport(services, prepared);
        return prepared.Result;
    }

    /// <summary>Best-effort compare-and-swap маркера ревизии (Задача 6). Сам конфиг транспорт уже
    /// перезаписал (WriteExport выше) — эта функция только поднимает revision и склеивает журнал
    /// изменений. Читаем текущий маркер, пишем revision+1, перечитываем — если после записи маркер
    /// оказался не тем, что мы только что написали (кто-то вклинился между чтением и записью — на
    /// голой сетевой шаре это реальный сценарий при экспорте с двух машин почти одновременно),
    /// повторяем с уже новым базовым значением. НЕ претендует на строгую транзакцию (её на файловой
    /// шаре нет в принципе) — цель сузить окно потери чужой ревизии/записи журнала, а не закрыть его
    /// полностью. Если три попытки подряд расходятся с чужой записью — сдаёмся молча: сам конфиг уже
    /// корректно записан, revision может остаться на одну «отправку» позади реальности до следующего
    /// экспорта с этой же машины (следующий Export снова попытается поднять её).</summary>
    private static void BumpRevisionMarkerCas(string root, string exportedBy, IEnumerable<string>? changeDescriptions, bool authoritative = false)
    {
        var transport = TransportFactory(root);
        var now = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
        // Эталонная синхронизация получает свою узнаваемую запись в журнале маркера — оператор на
        // принимающей машине видит в плашке «Поступили изменения» явное предупреждение, что произошла
        // именно полная замена справочника.
        //
        // А вот обычный экспорт БЕЗ конкретных описаний не пишет в журнал ничего. Раньше на его месте
        // появлялась заглушка «Полная синхронизация справочника», и поскольку экспорт идёт ещё и по
        // таймеру автоотправки, журнал забивался десятками одинаковых строк ни о чём — ровно то, на
        // что жаловался оператор: «пишет просто полная синхронизация справочника, и там 5 раз, и потом
        // ещё 45; это ж явно не то, что было изменено, а если изменений нет — зачем мне уведомление».
        // Сам конфиг при этом, конечно, отправляется как и прежде: пустой журнал означает лишь «нечего
        // рассказать», а не «нечего отправлять».
        var descriptions = (changeDescriptions ?? Enumerable.Empty<string>()).ToList();
        if (authoritative) descriptions.Insert(0, $"Эталонная синхронизация от {exportedBy}");

        for (var attempt = 0; attempt < 3; attempt++)
        {
            SyncRevisionMarker? current;
            try { current = transport.ReadRevisionAsync().GetAwaiter().GetResult(); }
            catch { current = null; }

            var nextRevision = (current?.Revision ?? 0) + 1;
            var newEntries = descriptions.Select(d => new SyncChangeEntry
            {
                Ts = now, Author = exportedBy, Type = "catalog", Description = d, Revision = nextRevision,
            });
            var changes = newEntries.Concat(current?.Changes ?? new List<SyncChangeEntry>()).Take(MaxChangelogEntries).ToList();
            var marker = new SyncRevisionMarker { Revision = nextRevision, ExportedAt = now, ExportedBy = exportedBy, Changes = changes };

            try
            {
                transport.WriteRevisionAsync(marker).GetAwaiter().GetResult();
                var reread = transport.ReadRevisionAsync().GetAwaiter().GetResult();
                // Сравниваем не только revision, но и то, ЧТО именно там лежит (ExportedAt/ExportedBy) —
                // если бы сверяли только число, гонка «другая машина посчитала ТУ ЖЕ следующую
                // ревизию и переписала маркер сразу после нас» осталась бы незамеченной: числа
                // совпали бы, а наш журнал изменений оказался бы молча потерян под чужим. Полное
                // совпадение содержимого — единственный надёжный признак «это точно то, что мы сами
                // только что написали, никто не вклинился».
                if (reread is not null && reread.Revision == nextRevision && reread.ExportedAt == now && reread.ExportedBy == exportedBy)
                    return; // успех
            }
            catch
            {
                // Сетевой сбой посреди записи маркера — конфиг уже записан верно (WriteExport выше),
                // это best-effort довесок к нему, следующий Export с этой же машины поднимет ревизию
                // снова. Не бросаем — экспорт как целое не должен падать из-за маркера.
                return;
            }
        }
    }

    private record PreparedExport(string Root, string ExportPath, byte[] Bytes, ConfigExportResult Result);

    /// <summary>БД-фаза экспорта: собрать снимок и зашифровать его в память.</summary>
    /// <summary>ЧТО ИМЕННО СНИМАЕТ ЭТАЛОННЫЙ СНИМОК — решение человека, а не программы.
    ///
    /// Просьба Ильи: «при эталонной пусть будет опрос того, что затрётся у коллег, и чтобы это можно
    /// было настроить». Операция необратима на ЧУЖИХ машинах, поэтому её условия задаются один раз,
    /// перед отправкой, и едут вместе со снимком.</summary>
    /// <param name="WipeData">Снимать удалённые подтипы вместе с их прошивками, параметрами,
    /// паспортами и резервациями. Снято — подтип у коллеги с данными останется, как было до
    /// 1.75.5.0.</param>
    /// <param name="KeepTombstones">sync_id удалений, которые человек решил НЕ отправлять: он удалил
    /// подтип у себя, но навязывать это остальным не хочет. Надгробие остаётся локальным.</param>
    public sealed record AuthoritativeOptions(bool WipeData, IReadOnlySet<string> KeepTombstones)
    {
        public static AuthoritativeOptions Default => new(true, new HashSet<string>());
    }

    private static PreparedExport PrepareExport(AppServices services, string root, string exportedBy, bool authoritative = false,
        AuthoritativeOptions? options = null)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            throw new DirectoryNotFoundException("Сетевой диск недоступен.");

        services.Cfg.MigrateNotificationEventPreferences();
        var exportedAt = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
        var payload = new JsonObject
        {
            ["exported_at"] = exportedAt,
            ["exported_by"] = exportedBy,
            // Not a setting to apply on the importing machine (root_path stays per-machine, see
            // SkipSettingsKeys) — this is metadata about what root THIS machine's fw_versions/
            // param_files paths were written under, so Apply() can rewrite those absolute paths
            // onto the importing machine's own root (RemapFwPaths). Different machines can reach
            // the same physical share under different local paths (UNC vs. a mapped WebDAV drive
            // letter) — without this, imported paths point at a root that only resolves on the
            // exporting machine, and files "vanish" for everyone else.
            ["source_root_path"] = root,
            // Формат общего конфига (см. CurrentSchemaVersion) — сверяется на приёме (Analyze), не
            // блокирует применение, только даёт основание для «критического» уведомления (п.5).
            ["schema_version"] = CurrentSchemaVersion.ToString(),
            // Эталонная синхронизация (см. SharedConfigSnapshot.Authoritative выше) — строковое
            // "true"/"false" по тому же формату, что schema_version, а не JSON-булево значение: та же
            // экономия отдельного JsonValue-типа поля, читается через тот же GetValue<string>().
            ["authoritative"] = authoritative ? "true" : "false",
        };
        // SkipSettingsKeys is per-machine-only data (passwords, this machine's own disk paths,
        // AD-login-gate timers, inspection auto-cleanup schedule, etc. — see that field's doc).
        // Apply()/CheckForUpdate() already refuse to READ these back from a shared config, but
        // until now nothing stopped them from being WRITTEN into it in the first place — every
        // export silently leaked this machine's local settings (including admin/programmer
        // passwords in plaintext) onto the shared drive for every other machine to see.
        foreach (var kv in services.Db.GetAllSettings())
        {
            if (IsPerMachineSetting(kv.Key)) continue;
            payload[kv.Key] = kv.Value;
        }

        var hierarchy = services.Db.ExportHierarchyData();

        // Условия эталонного снимка. У обычной отправки их нет вовсе: она ничего не сносит, и флаг
        // в ней не значил бы ничего, кроме лишнего поля в файле.
        if (authoritative)
        {
            var chosen = options ?? AuthoritativeOptions.Default;
            hierarchy.AuthoritativeWipeData = chosen.WipeData;
            if (chosen.KeepTombstones.Count > 0 && hierarchy.HierarchyTombstones is { } marks)
            {
                // Исключённое человеком удаление сида не должно уехать обходным путём
                // через новое состояние сидирования, даже если его sync_id отфильтрован ниже.
                var kept = marks.Where(t => chosen.KeepTombstones.Contains(t.SyncId)).ToList();
                hierarchy.HierarchySeedState = hierarchy.HierarchySeedState?
                    .Where(s => !s.IsDeleted || !kept.Any(t => t.Kind == s.Kind &&
                        t.Label == (s.ParentName.Length == 0 ? s.Name : $"{s.ParentName} / {s.Name}"))).ToList();
                hierarchy.HierarchyTombstones = marks
                    .Where(t => !chosen.KeepTombstones.Contains(t.SyncId))
                    .ToList();
            }
        }

        var hierarchyNode = JsonSerializer.SerializeToNode(hierarchy)!.AsObject();
        foreach (var kv in hierarchyNode.ToList())
        {
            hierarchyNode.Remove(kv.Key);
            payload[kv.Key] = kv.Value;
        }

        var exportPath = ConfigPathFor(root);
        var bytes = ConfigFileCrypto.Encrypt(payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        return new PreparedExport(root, exportPath, bytes, new ConfigExportResult(exportedAt, exportedBy, hierarchy));
    }

    /// <summary>Дисковая фаза экспорта: записать готовые байты через транспорт (Задача 1 — раньше
    /// была прямая File.WriteAllBytes здесь). В БД не ходит.</summary>
    private static void WriteExport(PreparedExport prepared) =>
        TransportFactory(prepared.Root).WriteConfigAsync(prepared.Bytes).GetAwaiter().GetResult();

    /// <summary>We're by definition current with what we just wrote — otherwise this same machine's
    /// own pull check would immediately offer to "update" from the file it just exported.</summary>
    private static void FinishExport(AppServices services, PreparedExport prepared)
    {
        services.Cfg.SetConfigLastSyncedAt(prepared.Result.ExportedAt);
        services.Cfg.SetConfigLastPushedAt(prepared.Result.ExportedAt);
        // Полный экспорт по определению уносит на диск ВСЁ текущее состояние этой машины (Задача 4) —
        // значит и всё, что накопилось в sync_pending_changes, теперь отправлено.
        services.Db.ClearSyncPendingChanges();
        RebaselineContentSignature(services);
    }

    /// <summary>Настроечный ключ, куда пишется хеш синхронизируемого содержимого на момент, когда
    /// это содержимое заведомо совпадает с тем, что на общем диске (после отправки или приёма).</summary>
    public const string ContentSignatureKey = "config_last_pushed_sig";

    /// <summary>Хеш ВСЕГО, что реально синхронизируется между машинами: справочник
    /// (ExportHierarchyData — типы/подтипы/контроллеры/теги/прошивки/параметры) плюс не-локальные
    /// настройки (всё, кроме SkipSettingsKeys). Именно эта пара и уходит в общий конфиг (см.
    /// BuildExport), поэтому равенство сигнатур = «на диске уже ровно это, отправлять нечего».
    /// Волатильные поля (exported_at/exported_by/revision) в сигнатуру НЕ входят — они меняются при
    /// каждой отправке и к содержимому отношения не имеют.</summary>
    public static string ComputeContentSignature(AppServices services)
    {
        var sb = new StringBuilder();
        foreach (var kv in services.Db.GetAllSettings()
                     .Where(k => !IsPerMachineSetting(k.Key))
                     .OrderBy(k => k.Key, StringComparer.Ordinal))
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
        // ExportHierarchyData читает БД детерминированным порядком (ORDER BY), поэтому сериализация
        // одного и того же состояния байт в байт совпадает от вызова к вызову.
        sb.Append(JsonSerializer.Serialize(services.Db.ExportHierarchyData()));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }

    /// <summary>Запомнить текущее синхронизируемое содержимое как «совпадающее с диском» — вызывается
    /// после успешной отправки И после приёма чужого конфига, т.е. в обеих точках, где локальное
    /// состояние заведомо равно дисковому.</summary>
    public static void RebaselineContentSignature(AppServices services) =>
        services.Cfg.Set(ContentSignatureKey, ComputeContentSignature(services));

    /// <summary>Lets a non-administrator contribute their own AD-login roster entry to the shared
    /// config. Only the administrator gets the full Export() above (auto-push timer + manual button
    /// — see NetworkSyncView.PushSection/RefreshConfigSync) because it overwrites the WHOLE shared
    /// snapshot, and a random naladchik/programmer machine pushing its own possibly-stale local
    /// hierarchy could wipe tags/manufacturers other machines already have (see the "remove
    /// locally-extra" comments in Database.ImportHierarchyDataCore). That restriction had an
    /// unintended side effect: a first-time AD login on a naladchik/programmer machine created a new
    /// app_users row locally, but that row could never reach the shared file (nothing on that machine
    /// ever pushes), so no OTHER machine — including the administrator's — would ever see that
    /// colleague in Настройки → Пользователи. This reads the existing shared file (if any), merges
    /// ONLY app_users both ways (same last-writer-wins rule as a normal import), and writes back the
    /// merged roster leaving every other key exactly as read — no hierarchy/settings data from this
    /// machine is ever pushed.</summary>
    /// <summary>Ключ, под которым лежит причина последней НЕУДАЧНОЙ отправки списка пользователей.
    ///
    /// Жалоба Ильи 21.12.2026: «почему-то не отображается наладчик larionov.v, он только что
    /// авторизовался». Отправка своей строки в общий список — best-effort, и до сих пор её провал
    /// глотался полностью: на машине вошедшего всё хорошо, у администратора человека нет, и узнать,
    /// доехало ли, нельзя было ничем. Теперь причина сохраняется и показывается на вкладке
    /// «Пользователи» — там же, где её ищут.</summary>
    public const string RosterPushErrorKey = "app_users_push_error";

    /// <summary>Отправить свою строку в общий список, запомнив исход. Вход не отменяется ни при
    /// каком отказе: шара отваливается регулярно, и запретить из-за этого работу нельзя.</summary>
    public static void TryPushAppUsers(AppServices services, string root, string exportedBy, string? login = null)
    {
        try
        {
            PushAppUsersOnly(services, root, exportedBy, login);
            services.Cfg.Set(RosterPushErrorKey, "");
        }
        catch (Exception ex)
        {
            services.Cfg.Set(RosterPushErrorKey, $"{DateTime.Now:yyyy-MM-dd HH:mm} — {ex.Message}");
        }
    }

    public static void PushAppUsersOnly(AppServices services, string root, string exportedBy, string? login = null)
    {
        try
        {
            var disk = ReadRoster(root);
            var users = MergeRoster(services, disk.Users);
            WriteRoster(root, disk.Node, users, exportedBy, atomic: false);
        }
        catch (Exception ex) when (AccessDenied(ex))
        {
            // При входе CurrentAdLogin ещё может принадлежать предыдущему пользователю.
            var user = services.Db.FindAppUserByLogin(login ?? services.CurrentUserName);
            if (user is null) throw;
            Post(root, new InboxLetter(Environment.MachineName, user.AdLogin, services.Db.UsageOriginId(),
                ExportUser(user), null));
        }
    }

    private static (JsonObject Node, List<ExportedAppUser> Users) ReadRoster(string root)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            throw new DirectoryNotFoundException("Сетевой диск недоступен.");

        var path = ConfigPathFor(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // File.Exists возвращает false и при запрете чтения. В таком случае нельзя начинать
        // с пустого конфига: на диске может быть полноценный справочник.
        try
        {
            var (node, hierarchy) = Parse(path);
            return (node, hierarchy.AppUsers);
        }
        catch (FileNotFoundException) { return (new JsonObject(), new()); }
    }

    private static List<ExportedAppUser> MergeRoster(AppServices services, List<ExportedAppUser> users)
    {
        services.Db.MergeAppUsersOnly(users);
        return services.Db.GetAppUsers().Select(ExportUser).ToList();
    }

    private static ExportedAppUser ExportUser(Core.Domain.AppUser u) => new()
        {
            SyncId = u.SyncId, AdLogin = u.AdLogin, Role = u.Role,
            FirstLoginAt = u.FirstLoginAt, LastLoginAt = u.LastLoginAt, RoleUpdatedAt = u.RoleUpdatedAt,
            // Откуда роль и результат последней сверки с доменом — ровно как в полном экспорте
            // (Database.ConfigExchange): узкий канал обязан нести тот же факт, иначе сверка с
            // доменом, сделанная на машине администратора, до остальных бы не доехала.
            RoleSource = u.RoleSource, DomainCheckedAt = u.DomainCheckedAt, DomainFound = u.DomainFound,
            // Домен последнего входа — ровно та строка, ради которой узкий канал и существует:
            // отправляет её обычно НЕ администратор, а та машина, за которой человек только что
            // вошёл. Без неё «из какого домена входит коллега» знала бы только она одна.
            LogonDomain = u.LogonDomain, LogonDomainAt = u.LogonDomainAt,
            AdGroups = u.AdGroups, AdGroupsCapturedAt = u.AdGroupsCapturedAt,
            AdGroupsDomain = u.AdGroupsDomain, AdGroupsAttemptedAt = u.AdGroupsAttemptedAt,
            AdGroupsStatus = u.AdGroupsStatus,
        };

    private static void WriteRoster(string root, JsonObject rootNode, List<ExportedAppUser> mergedUsers, string exportedBy, bool atomic = true)
    {
        var path = ConfigPathFor(root);
        rootNode["app_users"] = JsonSerializer.SerializeToNode(mergedUsers);
        rootNode["exported_at"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
        rootNode["exported_by"] = exportedBy;

        // Прямому каналу достаточно права менять существующий файл: разрешения создавать
        // и переименовывать файлы рядом могут быть только у разбирающего почту администратора.
        if (atomic)
        {
            WriteSharedSnapshot(path, rootNode);
            return;
        }
        FileSystemHelpers.UnprotectForOwnWrite(path);
        File.WriteAllBytes(path, ConfigFileCrypto.Encrypt(rootNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
        FileSystemHelpers.ProtectFromExternalEdits(path);
    }

    /// <summary>Имя файла узкого канала сеансов в общей папке «Конфиг».</summary>
    private const string SessionsFileName = "sessions.json";

    /// <summary>Лёгкий канал сеансов не меняет общий конфиг и его маркер ревизии, чтобы каждая
    /// отметка жизни не заставляла коллег заново читать всю иерархию по SMB. Файл можно создавать
    /// с нуля: без иерархии в нём нет риска удалить справочники у получателя. Историческое имя
    /// PushOwnSessions сохранено для вызовов обмена, но теперь передаются и чужие липкие команды.</summary>
    public static void PushOwnSessions(AppServices services, string root)
    {
        try
        {
            SendSessions(root, services.Db.GetSessions(), services.Cfg.SessionKeepDays(), services.Db.UsageOriginId());
            if (services.Cfg.Get(SessionsPushErrorKey).Length != 0) services.Cfg.Set(SessionsPushErrorKey, "");
        }
        catch (Exception ex)
        {
            services.Cfg.Set(SessionsPushErrorKey, $"{DateTime.Now:yyyy-MM-dd HH:mm} — {ex.Message}");
        }
    }

    /// <summary>Снимок готовит вызывающий поток: сетевой работник не использует SQLite интерфейса.</summary>
    public static bool PushSessions(string root, IReadOnlyList<Core.Domain.AppSession> sessions, int keepDays, string ownOriginId)
    {
        try { return SendSessions(root, sessions, keepDays, ownOriginId); }
        catch (Exception ex)
        {
            AppLog.Warn(AppLog.AreaDb, $"Отправка сеансов: {ex.Message}");
            return false;
        }
    }

    private static bool SendSessions(string root, IReadOnlyList<Core.Domain.AppSession> sessions, int keepDays, string ownOriginId)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            throw new DirectoryNotFoundException("Сетевой диск недоступен.");
        try { return WriteSessions(root, sessions, keepDays, ownOriginId); }
        catch (Exception ex) when (AccessDenied(ex))
        {
            var own = sessions.Where(s => s.OriginId == ownOriginId).Select(ToExportedSession).ToList();
            if (own.Count == 0 || string.IsNullOrWhiteSpace(ownOriginId)) throw;
            Post(root, new InboxLetter(Environment.MachineName, own.MaxBy(s => s.HeartbeatAt)!.UserLogin,
                ownOriginId, null, own));
            // Запрос завершения чужого сеанса в письмо не вошёл. Не подтверждаем его доставку.
            return own.Count == sessions.Count;
        }
    }

    private static bool WriteSessions(string root, IReadOnlyList<Core.Domain.AppSession> sessions, int keepDays, string ownOriginId, bool fromInbox = false)
    {
        var path = SessionsPathFor(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // Межмашинный замок закрывает read-modify-write: иначе heartbeat коллеги мог бы затереть
        // только что отправленную команду завершения. При занятости отправитель повторит позже.
        using var sessionLock = new FileStream(path + ".lock", FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        List<ExportedSession> disk;
        try { disk = ReadSessionsFileStrict(path); }
        catch (FileNotFoundException) { disk = new(); }
        // Прямой канал умеет восстановить повреждённый снимок из локальной базы. В письме
        // только одна машина, поэтому при ошибке чтения оставляем его до следующего тика.
        catch (JsonException) when (!fromInbox) { disk = new(); }
        var known = disk.Select(ToAppSession)
            .Where(s => !string.IsNullOrWhiteSpace(s.SessionId))
            .GroupBy(s => s.SessionId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Aggregate((a, b) => AppSessions.Merge(a, b)), StringComparer.Ordinal);
        foreach (var session in sessions)
        {
            if (string.IsNullOrWhiteSpace(session.SessionId)) continue;
            known.TryGetValue(session.SessionId, out var shared);
            if (fromInbox && shared is not null && shared.OriginId != ownOriginId)
                throw new InvalidDataException("Сеанс уже принадлежит другой машине.");
            // Логин своего запуска меняется при смене роли без перезапуска программы. Для своих
            // строк сохраняем прежний приоритет локальных примет, а липкие команды берём с обеих
            // сторон. Чужие приметы не заменяем своей устаревшей копией.
            known[session.SessionId] = shared is null ? AppSessions.Merge(null, session)
                : session.OriginId == ownOriginId ? AppSessions.Merge(session, shared)
                : AppSessions.Merge(shared, session);
        }

        // Прунинг, чтобы файл не рос: по той же отметке жизни и порогу, что Database.PruneOldSessions.
        // Формат heartbeat_at — "yyyy-MM-dd HH:mm:ss", сравнение строк лексикографически корректно.
        var cutoff = DateTime.Now.Subtract(TimeSpan.FromDays(keepDays))
            .ToString("yyyy-MM-dd HH:mm:ss");

        var merged = known.Values.Select(ToExportedSession)
            .Where(s => string.IsNullOrEmpty(s.HeartbeatAt) || string.CompareOrdinal(s.HeartbeatAt, cutoff) >= 0)
            .ToList();

        var rootNode = new JsonObject
        {
            ["sessions"] = JsonSerializer.SerializeToNode(merged),
            ["exported_at"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
        };

        WriteSharedSnapshot(path, rootNode);
        return true;
    }

    private static void WriteSharedSnapshot(string path, JsonObject rootNode)
    {
        // Читатели видят целый старый или целый новый снимок, а не половину шифротекста.
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, ConfigFileCrypto.Encrypt(rootNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
            FileSystemHelpers.UnprotectForOwnWrite(path);
            File.Move(temporary, path, overwrite: true);
            FileSystemHelpers.ProtectFromExternalEdits(path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    /// <summary>ПОДХВАТИТЬ ЧУЖИЕ СЕАНСЫ из sessions.json в свою базу. Построчное слияние делает
    /// Database.MergeSessions (липкие поля завершения, отметка жизни — максимум). best-effort: нет
    /// файла или он недочитан другой машиной — просто выходим, следующий тик подхватит.</summary>
    public static void PullForeignSessions(AppServices services, string root)
    {
        if (string.IsNullOrEmpty(root)) return;
        var path = Path.Combine(root, "Конфиг", SessionsFileName);
        if (!File.Exists(path)) return;

        var rows = ReadSessionsFile(path);
        if (rows.Count == 0) return;

        services.Db.MergeSessions(rows.Select(ToAppSession));
    }

    public static string SessionsPathFor(string root) => Path.Combine(root, "Конфиг", SessionsFileName);

    /// <summary>Строгое чтение для частого опроса: при ошибке его кэш метаданных не обновляется.</summary>
    public static IReadOnlyList<Core.Domain.AppSession> ReadSessionsForTermination(string path) =>
        ReadSessionsFileStrict(path).Select(ToAppSession).ToList();

    private static Core.Domain.AppSession ToAppSession(ExportedSession s) => new()
    {
        SessionId = s.SessionId, OriginId = s.OriginId, MachineName = s.MachineName,
        UserLogin = s.UserLogin, AppVersion = s.AppVersion, Channel = s.Channel,
        StartedAt = s.StartedAt, HeartbeatAt = s.HeartbeatAt,
        EndedAt = s.EndedAt, EndedBy = s.EndedBy, ClosedAt = s.ClosedAt,
        EndImmediately = s.EndImmediately,
    };

    /// <summary>Прочитать массив sessions из зашифрованного файла. Любая ошибка (нет файла, битый
    /// или недописанный контент) — пустой список: канал best-effort, следующий тик перечитает.</summary>
    private static List<ExportedSession> ReadSessionsFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return new List<ExportedSession>();
            return ReadSessionsFileStrict(path);
        }
        catch { return new List<ExportedSession>(); }
    }

    private static List<ExportedSession> ReadSessionsFileStrict(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var text = ConfigFileCrypto.TryDecrypt(bytes) ?? Encoding.UTF8.GetString(bytes);
        return JsonNode.Parse(text)?["sessions"]?.Deserialize<List<ExportedSession>>()
            ?? throw new JsonException("В файле отсутствует список сеансов.");
    }

    private static ExportedSession ToExportedSession(Core.Domain.AppSession s) => new()
    {
        SessionId = s.SessionId, OriginId = s.OriginId, MachineName = s.MachineName,
        UserLogin = s.UserLogin, AppVersion = s.AppVersion, Channel = s.Channel,
        StartedAt = s.StartedAt, HeartbeatAt = s.HeartbeatAt,
        EndedAt = s.EndedAt, EndedBy = s.EndedBy, ClosedAt = s.ClosedAt,
        EndImmediately = s.EndImmediately,
    };

    /// <summary>Сколько последних решений модерации живёт в общем конфиге. Ограничение того же рода,
    /// что MaxChangelogEntries: секция не должна расти в файле бесконечно, а машина, отставшая больше
    /// чем на столько решений, получит верное состояние из самих строк fw_versions снимка.</summary>
    private const int MaxModerationDecisions = 500;

    /// <summary>Узкий канал доставки С ЛЮБОЙ машины — сделан по образцу PushAppUsersOnly выше и
    /// существует ровно по той же причине, только для другой беды.
    ///
    /// Полный экспорт (Export) — привилегия администратора: он перезаписывает ВЕСЬ общий снимок, и
    /// случайная машина наладчика/программиста, отправив свою возможно устаревшую иерархию, стёрла бы
    /// теги/производителей, которые уже есть у остальных. Побочный эффект этого ограничения:
    /// fw_versions в общем снимке — это состояние базы машины-ЭКСПОРТЁРА, поэтому ни решение модерации
    /// (вывод из модерации, архивирование, откат, удаление), ни САМА новая прошивка, залитая на машине
    /// наладчика, физически не имели пути к коллегам: своего экспорта у неё нет, а в чужом её работы нет.
    ///
    /// ⚠️ <b>Канал несёт и решение, и саму строку прошивки — и это не роскошь.</b> Пока он нёс одно
    /// решение, на приёме честно срабатывало «версии ещё нет — пропускаем» (см.
    /// Database.ApplyModerationDecisions): доставка новой прошивки всё равно ждала полного экспорта
    /// администратора, а он по умолчанию не делается вовсе (config_push_interval_min = 0). Отсюда и
    /// жалоба «залил две прошивки, отмодерировал — у коллеги их наотрез нет». Теперь строка едет
    /// вместе с решением и в том же снимке, а порядок применения на приёме уже правильный: блок
    /// fw_versions идёт ПЕРЕД разбором решений.
    ///
    /// Здесь читается существующий общий файл (если он есть), в него дописываются ТОЛЬКО секции
    /// moderation_decisions (объединение того, что уже лежит на диске, и журнала этой машины,
    /// дедупликация по ExportedModerationDecision.DedupKey, хвост обрезается до
    /// MaxModerationDecisions), fw_versions и fw_attachments (названные строки заменяются нашими,
    /// незнакомые дописываются, чужие НЕ трогаются) — все остальные ключи остаются ровно такими,
    /// какими были прочитаны. Ни иерархия, ни настройки этой машины наружу не уходят.
    ///
    /// Удаления канал не переносит и переносить не может: строки из массива он только заменяет и
    /// дописывает. Снятие прошивки едет своим способом — тумбстоуном в самой строке (deleted_at),
    /// которая точно так же уезжает этим каналом.
    ///
    /// Прав канал не выдаёт: он доставляет уже сделанную работу, а кто вправе её делать, решают роли
    /// на стороне UI (страница «Модерация прошивок» — RolesConfig.RoleAccess).
    ///
    /// В отличие от PushAppUsersOnly здесь ОБЯЗАТЕЛЬНО поднимается маркер ревизии: получатели с
    /// версии, где появился маркер, до самого конфига вообще не доходят, пока revision не вырос (см.
    /// ReadShared) — без этого отправленное лежало бы в файле мёртвым грузом до ближайшего экспорта
    /// администратора, то есть задача «работает у всех» не решалась бы вовсе.
    ///
    /// Возвращает false и НИЧЕГО не пишет, если общего конфига на диске ещё нет вовсе: дописывать
    /// некуда, а создавать файл с одними своими секциями нельзя категорически — снимок с пустой
    /// иерархией для получателя означает «на источнике этих типов/подтипов/контроллеров нет»,
    /// и он честно зеркалит их удаление (см. блоки *Removed в ImportHierarchyDataCore — там оно
    /// безусловное). Сделанное при этом уже лежит в местной базе и уедет первым же полным
    /// экспортом.</summary>
    public static bool PushFirmwareAndModerationOnly(AppServices services, string root, string exportedBy,
        IReadOnlyCollection<int>? fwVersionIds = null, IEnumerable<string>? changeDescriptions = null)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            throw new DirectoryNotFoundException("Сетевой диск недоступен.");

        var path = Path.Combine(root, "Конфиг", "po_finder_config.json");
        if (!File.Exists(path)) return false;

        var (rootNode, existingHierarchy) = Parse(path);
        var onDisk = existingHierarchy.ModerationDecisions ?? new List<ExportedModerationDecision>();

        // Чужое сохраняем как есть, своё дописываем; хвост режем с НАЧАЛА (там самые старые записи —
        // журналы отдаются по возрастанию ts), чтобы в файле оставались самые свежие решения.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<ExportedModerationDecision>();
        foreach (var d in onDisk.Concat(services.Db.GetRecentModerationDecisions(MaxModerationDecisions)))
            if (!string.IsNullOrEmpty(d.VersionRaw) && seen.Add(d.DedupKey()))
                merged.Add(d);
        merged = merged
            .OrderBy(d => d.Ts, StringComparer.Ordinal)
            .Skip(Math.Max(0, merged.Count - MaxModerationDecisions))
            .ToList();

        rootNode["moderation_decisions"] = JsonSerializer.SerializeToNode(merged);

        if (fwVersionIds is { Count: > 0 })
        {
            // Пути в снимке записаны в нотации ТОГО корня, что назван в source_root_path: получатель
            // переставляет на свой корень ровно этот префикс (см. ApplyToDatabase → RemapFwPaths).
            // Мы дописываем свои строки в ЧУЖОЙ файл и его source_root_path не трогаем — значит
            // обязаны сами переписать свои пути в его нотацию, иначе у коллеги наши папки указывают
            // в никуда (одна и та же шара у машин бывает то буквой диска, то UNC-адресом).
            var fileRoot = rootNode["source_root_path"]?.GetValue<string>() ?? "";

            var rows = services.Db.ExportFwVersions(fwVersionIds);
            foreach (var row in rows)
            {
                row.DiskPath = ReRoot(row.DiskPath, root, fileRoot);
                row.IoMapPath = ReRoot(row.IoMapPath, root, fileRoot);
                row.InstructionsPath = ReRoot(row.InstructionsPath, root, fileRoot);
                row.HmiPath = ReRoot(row.HmiPath, root, fileRoot);
                row.ModbusMapPath = ReRoot(row.ModbusMapPath, root, fileRoot);
            }

            var attachments = services.Db.ExportFwAttachments(fwVersionIds);
            foreach (var a in attachments)
                a.DiskPath = ReRoot(a.DiskPath, root, fileRoot);

            rootNode["fw_versions"] = JsonSerializer.SerializeToNode(
                MergeById(existingHierarchy.FwVersions, rows, FwVersionKey));
            rootNode["fw_attachments"] = JsonSerializer.SerializeToNode(
                MergeById(existingHierarchy.FwAttachments, attachments, FwAttachmentKey));
        }

        rootNode["exported_at"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
        rootNode["exported_by"] = exportedBy;

        FileSystemHelpers.UnprotectForOwnWrite(path);
        File.WriteAllBytes(path, ConfigFileCrypto.Encrypt(rootNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
        FileSystemHelpers.ProtectFromExternalEdits(path);

        // Без этого получатели даже не заглянут в файл (revision-гейт в ReadShared) — см. class doc.
        BumpRevisionMarkerCas(root, exportedBy,
            changeDescriptions ?? new[] { $"Модерация: решение от {exportedBy}" });
        return true;
    }

    /// <summary>Замена «своих» строк в чужом массиве снимка: что нашлось по ключу — заменяем, чего не
    /// было — дописываем в конец, чужое оставляем как лежало и в том же порядке. Удалять из массива
    /// нельзя ничем: узкий канал знает только про свои несколько строк, а всё остальное в файле —
    /// работа других машин.
    ///
    /// ⚠️ Сравнение ключей — <see cref="StringComparer.Ordinal"/>, и это не придирка. Ключ склеен из
    /// имён подтипа/контроллера, пришедших из SQLite, где COLLATE NOCASE сворачивает регистр только у
    /// латиницы: «ПИ» и «пи» в базе — РАЗНЫЕ строки, а для OrdinalIgnoreCase — одна. Словарь с игнором
    /// регистра слил бы две живые записи в одну и потерял бы вторую (см. правило в CLAUDE.md и
    /// Database.ConfigExchange.ImportFlatList).</summary>
    private static List<T> MergeById<T>(List<T>? onDisk, List<T> mine, Func<T, string> key)
    {
        var result = new List<T>(onDisk ?? new List<T>());
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < result.Count; i++)
            index[key(result[i])] = i;

        foreach (var row in mine)
        {
            var k = key(row);
            if (index.TryGetValue(k, out var at)) result[at] = row;
            else { index[k] = result.Count; result.Add(row); }
        }
        return result;
    }

    /// <summary>Чем строка прошивки опознаётся в чужом снимке — тем же, чем её опознаёт приём
    /// (Database.ImportHierarchyDataCore): sync_id, а при его отсутствии (снимок со старой версии
    /// программы) прежним натуральным ключом.</summary>
    private static string FwVersionKey(ExportedFwVersion f) =>
        string.IsNullOrEmpty(f.SyncId)
            ? string.Join("|", f.GroupName, f.SubtypeSyncId, f.SubtypeName, f.ControllerSyncId, f.CtrlName, f.VersionRaw, f.ConfigName)
            : "sync:" + f.SyncId;

    private static string FwAttachmentKey(ExportedFwAttachment a) =>
        string.IsNullOrEmpty(a.SyncId)
            ? string.Join("|", a.FwSyncId, a.VersionRaw, a.ConfigName, a.Filename)
            : "sync:" + a.SyncId;

    /// <summary>Переписывает абсолютный путь с одного корня общего диска на другой. Нужен ровно в
    /// одном месте — когда мы дописываем свои строки в снимок, снятый машиной, у которой та же шара
    /// названа иначе (буква диска против UNC). Сравнение путей регистронезависимое: это файловая
    /// система Windows, а не строки из БД.</summary>
    private static string ReRoot(string value, string fromRoot, string toRoot)
    {
        if (string.IsNullOrEmpty(value) || string.IsNullOrEmpty(fromRoot) || string.IsNullOrEmpty(toRoot)) return value;
        var from = Path.TrimEndingDirectorySeparator(fromRoot);
        var to = Path.TrimEndingDirectorySeparator(toRoot);
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return value;
        if (string.Equals(value, from, StringComparison.OrdinalIgnoreCase)) return to;
        return value.StartsWith(from + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? to + value[from.Length..]
            : value;
    }

    /// <summary>То, что зовёт UI сразу после принятого решения модерации: записать решение в местный
    /// журнал (это делается ВСЕГДА — тогда его унесёт и обычный полный экспорт) и best-effort
    /// дописать его в общий конфиг узким каналом выше ВМЕСТЕ С САМИМИ СТРОКАМИ прошивки, чтобы
    /// решение доехало до коллег с ЛЮБОЙ машины и не пропало у того, к кому сама версия ещё не
    /// добралась. Возвращает true, если отправка реально ушла на диск; false — решение сохранено
    /// локально и ждёт ближайшего обмена (диск недоступен, файл занят и т.п.). Никогда не бросает:
    /// сорвать саму модерацию из-за недоступной шары нельзя.</summary>
    public static bool RecordAndPushModeration(AppServices services, int fwVersionId, string author) =>
        RecordAndPushModeration(services, new[] { fwVersionId }, author);

    /// <summary>То же самое для нескольких записей сразу — одно решение модерации почти всегда
    /// касается ещё и копий-ссылок этой же прошивки под другими подтипами шкафа (см.
    /// Database.GetFwVersionIdsSharingFiles): в журнал они попадают каждая своей строкой, а на диск
    /// уходят одной записью в общий конфиг.</summary>
    public static bool RecordAndPushModeration(AppServices services, IEnumerable<int> fwVersionIds, string author)
    {
        var ids = fwVersionIds.Distinct().ToList();
        try
        {
            foreach (var id in ids)
                services.Db.RecordModerationDecision(id, author);
        }
        catch { return false; }

        // ВТОРОЙ, НЕЗАВИСИМЫЙ КАНАЛ: отметка прямо в папке версии, в CHANGELOG.md.
        //
        // Обмен конфигом между двумя конкретными машинами может не работать месяцами и молча —
        // каталоги при этом выглядят одинаковыми, потому что обе машины насканировали их с общего
        // диска сами. Так и было: 16 версий, выпущенных здесь, у коллеги висели в модерации (слепки
        // от 14.10.2026). Диск между ними работает заведомо — файлы-то они видят одни и те же, —
        // поэтому решение едет и там. Подробности и правила — ModerationOnDisk.
        // Корень передаём СВОЙ: путь в базе принадлежит машине, которая заливала прошивку
        // (см. ModerationOnDisk — без приведения к своему корню канал молчал целиком).
        try { ModerationOnDisk.Write(services.Db, ids, author, services.Cfg.RootPath()); }
        catch { /* нет прав на шаре или папка недоступна — не повод рушить модерацию */ }

        try
        {
            var root = services.Cfg.RootPath();
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return false;
            return PushFirmwareAndModerationOnly(services, root, author, ids);
        }
        catch { return false; }
    }

    /// <summary>Отправка САМОЙ прошивки коллегам сразу после того, как её завели или поправили
    /// (загрузка, откат, возврат в активные, отметка «текущей», правка карточки) — без ожидания
    /// полного экспорта администратора и без его участия вообще.
    ///
    /// Вместе с названной строкой уезжают её копии-ссылки под другими подтипами шкафа
    /// (Database.GetFwVersionIdsSharingFiles): физически это одна и та же прошивка, и приехать к
    /// коллеге половиной записей она не должна.
    ///
    /// Best-effort и никогда не бросает: не доехало — сделанное остаётся в накопителе неотправленных
    /// правок (плашка «N изменений не отправлено»), как было до появления канала. Возвращает true,
    /// только если строка реально легла в общий конфиг.</summary>
    public static bool PushFirmwareChange(AppServices services, IEnumerable<int> fwVersionIds, string author,
        IEnumerable<string>? changeDescriptions = null)
    {
        try
        {
            var root = services.Cfg.RootPath();
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return false;

            var ids = fwVersionIds
                .SelectMany(id => services.Db.GetFwVersionIdsSharingFiles(id).Append(id))
                .Distinct()
                .ToList();
            if (ids.Count == 0) return false;

            return PushFirmwareAndModerationOnly(services, root, author, ids, changeDescriptions);
        }
        catch { return false; }
    }

    /// <summary>Догоняющая отправка того, что умеет уехать БЕЗ администратора: строки прошивок из
    /// накопителя неотправленных правок (у них subject — id прошивки числом; у файла параметров это
    /// «param:12», у правки справочника пусто) уходят узким каналом одним снимком. Обычно отправка
    /// уже случилась сама, в момент правки (MainWindowViewModel.PushCatalogChange); сюда попадает
    /// то, что тогда не доехало — не было сети, файл был занят.
    ///
    /// Всё разом, а не по строке: канал каждый раз перечитывает и переписывает общий конфиг, и
    /// десять правок десятью проходами — это десять лишних гонок за один и тот же файл.
    ///
    /// Возвращает, сколько правок снято с очереди. Ноль значит «прошивок в очереди не было или
    /// отправка не удалась» — очередь в обоих случаях цела, и плашка продолжает честно их называть.
    /// Правки справочника из очереди не снимаются никогда: их этот канал не переносит.</summary>
    public static int SendPendingFirmwareChanges(AppServices services, string author)
    {
        var pending = services.Db.GetSyncPendingChanges()
            .Where(c => int.TryParse(c.Subject, out _))
            .ToList();
        if (pending.Count == 0) return 0;

        var ids = pending.Select(c => int.Parse(c.Subject)).Distinct().ToList();
        if (!PushFirmwareChange(services, ids, author, pending.Select(c => c.Description)))
            return 0;

        return services.Db.ClearSyncPendingChangesForSubjects(pending.Select(c => c.Subject));
    }

    private static int CountSettingsChanges(AppServices services, JsonObject rootNode, string exportedAt)
    {
        // Экспорт материализует подписки из прежних групп. Сравниваем с той же миграцией здесь:
        // отсутствие email_event_* в БД ещё не означает, что действующая подписка отличается.
        services.Cfg.MigrateNotificationEventPreferences();
        var changed = 0;
        var localEdits = services.Db.LocalSettingEdits();
        foreach (var kv in rootNode)
        {
            if (!IsSetting(kv)) continue;
            var incoming = kv.Value?.GetValue<string>() ?? "";
            if (!ShouldApplySetting(services, kv.Key, incoming)) continue;
            // Тот же отсев, что и в применении, — иначе плашка приёма вечно обещала бы изменение,
            // которое применение теперь сознательно пропускает.
            if (EditedHereLater(localEdits, kv.Key, exportedAt)) continue;
            if (services.Cfg.Get(kv.Key) != incoming) changed++;
        }
        return changed;
    }

    /// <summary>Стоит ли вообще применять пришедшее значение настройки. Единственный случай, когда
    /// нет: ПУСТОЕ значение у ключа, для которого пустота означает «не настроено», а не значение
    /// (адреса хранилища и диска инструкций — см. ConfigService.PresetKeys). Машина, где адрес ни
    /// разу не сохраняли руками, отправляла в общий конфиг пустую строку и гасила адрес у всех
    /// остальных — ровно то же «синхронизация не переносит удаления», что и у справочников: стереть
    /// адрес у соседей мимо обычного пути нельзя.
    ///
    /// Проверка обязана быть ОДНОЙ для применения (ApplyToDatabase) и для подсчёта «что изменилось»
    /// (CountSettingsChanges): разойдись они — плашка приёма вечно обещала бы изменение, которое
    /// применение молча пропускает.</summary>
    private static bool ShouldApplySetting(AppServices services, string key, string incoming) =>
        incoming.Length > 0 || !ConfigService.PresetKeys.Contains(key);

    /// <summary>Правил ли эту настройку человек ЗДЕСЬ и позже, чем был снят приехавший конфиг.
    ///
    /// <b>Зачем.</b> До этого приём писал чужое значение поверх своего вслепую — ни времени, ни
    /// ревизии, ничего. Для справочников это терпимо (они сливаются отдельно и по-другому), а для
    /// синхронизируемых настроек означало вот что: подтяжка идёт сама, у всех ролей, каждые
    /// sync_interval_min (по умолчанию 5 минут), а ОТПРАВЛЯЕТ общий конфиг только администратор и
    /// по умолчанию не отправляет вовсе (config_push_interval_min = 0). То есть сохранённое
    /// оформление этикетки на любой машине жило до ближайшей подтяжки и возвращалось к чужому —
    /// дословно «не сохраняются настройки дизайна».
    ///
    /// Правило простое и одностороннее: правка НЕ СТАРШЕ снимка — снимок этот ключ не трогает;
    /// правка старше или её нет — всё как раньше, приезжее значение побеждает. Так администратор
    /// по-прежнему может задать оформление один раз и разослать его всем (его экспорт свежее любой
    /// давней местной правки), но чужой конфиг больше не отменяет то, что человек сохранил минуту
    /// назад.
    ///
    /// <b>Совпали до секунды — верх берёт местное.</b> И время правки, и exported_at хранятся с
    /// точностью до секунды; равенство означает, что снимок готовили не позже той же секунды, в
    /// которую человек нажал «Сохранить», то есть его значения в снимке заведомо нет. Разрешать
    /// такому снимку затирать правку — значит воспроизводить исходную жалобу раз в ту секунду, когда
    /// не повезло.
    ///
    /// <b>У снимка без exported_at</b> (очень старая версия программы на отправителе) времени нет —
    /// сравнивать не с чем, и любая местная правка считается свежее: лучше сохранить своё, чем молча
    /// принять неизвестно когда снятое чужое.
    ///
    /// Отметки ставятся только там, где значение задал ЧЕЛОВЕК (ConfigService.MarkEditedHere), —
    /// служебные записи и watermark'и сюда не попадают и продолжают приниматься как раньше.</summary>
    private static bool EditedHereLater(Dictionary<string, string> localEdits, string key, string exportedAt)
    {
        if (!localEdits.TryGetValue(key, out var editedAt) || editedAt.Length == 0) return false;
        if (string.IsNullOrEmpty(exportedAt)) return true;
        return string.CompareOrdinal(editedAt, exportedAt) >= 0;
    }

    /// <summary>ConfigFileCrypto.TryDecrypt returns null for a file that isn't in our encrypted
    /// format — that's what a shared config exported by a pre-encryption app version (or, before
    /// this feature existed at all, any config file on the share) looks like, so falling back to
    /// reading the bytes as plain UTF-8 JSON keeps those working during the rollout instead of
    /// erroring out on every machine that hasn't upgraded yet.</summary>
    private static (JsonObject RootNode, HierarchyExportData Hierarchy) Parse(string configPath) =>
        ConfigSnapshot.ParseBytes(File.ReadAllBytes(configPath));
}
