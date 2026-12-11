namespace AntarusPoFinder.Core.Services;

public static partial class DesignExperiments
{
    public static class FirmwareCard
    {
        // Демонстрация меняет только образец во вкладке «Дизайн», не рабочие карточки.
        public static readonly DesignExperiment CompactPreview = new(
            "design_firmware_compact_preview",
            "Компактный образец карточки",
            "Уменьшает отступы демонстрационного образца ниже. Рабочие карточки прошивок пока не меняет.");

        public static DesignExperimentGroup Group { get; } = new("Карточка прошивки",
            Array.AsReadOnly(new[] { CompactPreview }));
    }
}
