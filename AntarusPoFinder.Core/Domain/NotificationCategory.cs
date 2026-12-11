namespace AntarusPoFinder.Core.Domain;

/// <summary>Stable identifiers. First six values are retained for legacy history and subscriptions.</summary>
public enum NotificationCategory
{
    General = 0, Sync = 1, FirmwareAndParams = 2, Inspection = 3, Hierarchy = 4, AppUpdates = 5,
    FirmwarePublished,
    FirmwareModeration,
    FirmwareCatalogChanged,
    FirmwareReservations,
    FirmwareCacheUpdated,
    PlcTransferStarted,
    PlcTransferCompleted,
    PlcTransferFailed,
    LoaderBuild,
    ConfigExchange,
    SyncConflicts,
    DiskMaintenance,
    HostingExchange,
    NetworkSettings,
    TicketsChanged,
    TicketExchange,
    InspectionFilesAdded,
    InspectionFilesRemoved,
    InspectionSettings,
    HierarchyChanged,
    UnknownEquipment,
    AppUpdateAvailable,
    AppUpdateStatus,
    SettingsChanged,
    UserActions,
    MailDeliveryStatus,
}

public sealed record NotificationEventInfo(
    NotificationCategory Category, string Label, string Group, NotificationCategory LegacyCategory);

public static class NotificationCategoryInfo
{
    public static readonly NotificationEventInfo[] Events =
    [
        new(NotificationCategory.FirmwarePublished, "Новые прошивки и параметры в каталоге", "Прошивки и параметры", NotificationCategory.FirmwareAndParams),
        new(NotificationCategory.FirmwareModeration, "Очередь и решения модерации", "Прошивки и параметры", NotificationCategory.FirmwareAndParams),
        new(NotificationCategory.FirmwareCatalogChanged, "Изменения версий, тегов и файлов", "Прошивки и параметры", NotificationCategory.FirmwareAndParams),
        new(NotificationCategory.FirmwareReservations, "Резервы номеров и их истечение", "Прошивки и параметры", NotificationCategory.FirmwareAndParams),
        new(NotificationCategory.FirmwareCacheUpdated, "Обновление локальных копий", "Прошивки и параметры", NotificationCategory.FirmwareAndParams),
        new(NotificationCategory.PlcTransferStarted, "Начало и ход загрузки в ПЛК", "Загрузка в ПЛК и сборка", NotificationCategory.FirmwareAndParams),
        new(NotificationCategory.PlcTransferCompleted, "Успешная загрузка в ПЛК", "Загрузка в ПЛК и сборка", NotificationCategory.FirmwareAndParams),
        new(NotificationCategory.PlcTransferFailed, "Ошибка или остановка загрузки в ПЛК", "Загрузка в ПЛК и сборка", NotificationCategory.FirmwareAndParams),
        new(NotificationCategory.LoaderBuild, "Сборка LFS и её результат", "Загрузка в ПЛК и сборка", NotificationCategory.FirmwareAndParams),
        new(NotificationCategory.ConfigExchange, "Получение и отправка общего конфига", "Обмен и диски", NotificationCategory.Sync),
        new(NotificationCategory.SyncConflicts, "Конфликты синхронизации", "Обмен и диски", NotificationCategory.Sync),
        new(NotificationCategory.DiskMaintenance, "Структура, перенос и очистка диска", "Обмен и диски", NotificationCategory.Sync),
        new(NotificationCategory.HostingExchange, "Обмен с хранилищем", "Обмен и диски", NotificationCategory.Sync),
        new(NotificationCategory.NetworkSettings, "Настройки дисков, обмена и резервных копий", "Обмен и диски", NotificationCategory.Sync),
        new(NotificationCategory.TicketsChanged, "Новые тикеты и изменения тикетов", "Тикеты", NotificationCategory.General),
        new(NotificationCategory.TicketExchange, "Доставка тикетов и ошибки обмена", "Тикеты", NotificationCategory.Sync),
        new(NotificationCategory.InspectionFilesAdded, "Сканы, фотографии и новые файлы", "Осмотр", NotificationCategory.Inspection),
        new(NotificationCategory.InspectionFilesRemoved, "Удаление и автоочистка файлов", "Осмотр", NotificationCategory.Inspection),
        new(NotificationCategory.InspectionSettings, "Настройки осмотра и служебные действия", "Осмотр", NotificationCategory.Inspection),
        new(NotificationCategory.HierarchyChanged, "Изменения справочника оборудования", "Оборудование", NotificationCategory.Hierarchy),
        new(NotificationCategory.UnknownEquipment, "Неизвестное оборудование и файлы", "Оборудование", NotificationCategory.Hierarchy),
        new(NotificationCategory.AppUpdateAvailable, "Новая версия приложения", "Приложение", NotificationCategory.AppUpdates),
        new(NotificationCategory.AppUpdateStatus, "Установка и ошибки обновления приложения", "Приложение", NotificationCategory.AppUpdates),
        new(NotificationCategory.SettingsChanged, "Сохранение настроек и прав доступа", "Приложение", NotificationCategory.General),
        new(NotificationCategory.UserActions, "Прочие действия, буфер обмена и печать", "Приложение", NotificationCategory.General),
        new(NotificationCategory.MailDeliveryStatus, "Работоспособность почты", "Приложение", NotificationCategory.General),
    ];

    public static readonly (NotificationCategory Category, string Label)[] All =
        Events.Select(e => (e.Category, e.Label)).ToArray();

    public static NotificationCategory LegacyCategory(NotificationCategory category) =>
        Events.FirstOrDefault(e => e.Category == category)?.LegacyCategory ?? category;

    public static IEnumerable<NotificationCategory> Expand(NotificationCategory category) =>
        Events.Where(e => e.Category == category || e.LegacyCategory == category).Select(e => e.Category);

    /// <summary>Legacy subscriptions include descendants; specific events never include siblings.</summary>
    public static bool Matches(string subscription, string category) =>
        string.Equals(subscription, category, StringComparison.OrdinalIgnoreCase) ||
        (Enum.TryParse<NotificationCategory>(category, true, out var parsed) &&
         string.Equals(subscription, LegacyCategory(parsed).ToString(), StringComparison.OrdinalIgnoreCase));

    public static string Label(NotificationCategory category) =>
        Events.FirstOrDefault(e => e.Category == category)?.Label ?? category switch
        {
            NotificationCategory.General => "Общие (архив)",
            NotificationCategory.Sync => "Синхронизация и сетевой диск (архив)",
            NotificationCategory.FirmwareAndParams => "Прошивки и параметры (архив)",
            NotificationCategory.Inspection => "Осмотр (архив)",
            NotificationCategory.Hierarchy => "Иерархия оборудования (архив)",
            NotificationCategory.AppUpdates => "Обновления приложения (архив)",
            _ => category.ToString(),
        };
}
