namespace AntarusPoFinder.Core.Services;

public static partial class DesignExperiments
{
    public static class FirmwareCard
    {
        public static readonly DesignExperiment CompactLayout = new(
            "design_firmware_compact_layout",
            "Компактная карточка: одно основное действие",
            "Вариант А: загрузка или открытие проекта выделены; проверка связи — в меню ПЛК, " +
            "изменение тегов — в «Ещё → Версия». Контроллер и предупреждения видны сразу, " +
            "подробности доступны в «i». Уже открытые карточки обновляются сразу.");

        // Демонстрация меняет только образец во вкладке «Дизайн», не рабочие карточки.
        public static readonly DesignExperiment CompactPreview = new(
            "design_firmware_compact_preview",
            "Компактный образец карточки",
            "Уменьшает отступы демонстрационного образца ниже. Рабочие карточки прошивок пока не меняет.");

        public static DesignExperimentGroup Group { get; } = new("Карточка прошивки",
            Array.AsReadOnly(new[] { CompactLayout, CompactPreview }));
    }
}
