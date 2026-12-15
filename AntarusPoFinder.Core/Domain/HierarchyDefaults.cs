using System.Text.RegularExpressions;

namespace AntarusPoFinder.Core.Domain;

/// <summary>Special folder names, always created alongside controller folders.</summary>
public static class HierarchyFolders
{
    public const string Instructions = "Инструкция";
    public const string IoMap = "Карта ВВ";
    public const string Modbus = "Карта Modbus";
    public const string Hmi = "HMI";
    public const string Opc = "ОПЦ";

    /// <summary>Паспорта шкафа — единственная из этих папок, которая живёт НЕ у контроллера, а прямо
    /// у типа/подтипа (ПО\&lt;тип&gt;[\&lt;подтип&gt;]\Паспорт), рядом с «ОПЦ». Паспорт описывает шкаф, а не
    /// программу конкретного ПЛК: он должен находиться и у шкафа, у которого прошивки нет вовсе.
    /// Внутри — по подпапке на каждый паспорт (см. PassportService).</summary>
    public const string Passports = "Паспорт";
    public const string UnknownFw = "! Неизвестное";
    public const string UnknownParams = "! Неизвестные параметры";
}

public record DefaultEquipmentGroup(string Name, int Prefix, int SortOrder);
public record DefaultSubType(string GroupName, string Name, int Prefix, string FolderName, int SortOrder);
public record DefaultController(string Name, int SortOrder);
public record DefaultModification(string ControllerName, string DisplayName, int HwVersion, int SortOrder, string Description);

/// <summary>Seed data for a brand-new po_finder.db — full 5-group catalogue (ПЖ/НГР/ТГР/ВЗУ/ШУЗ),
/// mirroring the reference numbering table (see FwVersionTableExportService, which now builds that
/// table straight off the live DB rows these seed) — prefixes ПЖ=1, НГР=2, ТГР=3, ВЗУ=4, ШУЗ=5,
/// confirmed with colleagues. Existing installs are never rewritten wholesale from this array — see
/// Database.EnsureDefaultEquipmentGroups/EnsureDefaultEquipmentSubtypes, which only add a group/
/// subtype here if no row with that name exists yet, never touching/renaming/re-prefixing what's
/// already there (e.g. an install's existing НГР-ВЗУ subtype stays exactly as-is even though ВЗУ
/// is also its own top-level group below).</summary>
public static class HierarchyDefaultsData
{
    public static readonly DefaultEquipmentGroup[] EquipmentGroups =
    [
        new("ПЖ", 1, 1),
        new("НГР", 2, 2),
        new("ТГР", 3, 3),
        new("ВЗУ", 4, 4),
        new("ШУЗ", 5, 5),
    ];

    public static readonly DefaultSubType[] SubTypes =
    [
        new("ПЖ", "2.0", 0, "ПЖ-2.0", 1),
        new("ПЖ", "FD", 1, "ПЖ-FD", 2),
        new("ПЖ", "КПЧ", 2, "ПЖ-КПЧ", 3),
        new("ПЖ", "ХП", 3, "ПЖ-ХП", 4),
        new("ПЖ", "ПИ", 4, "ПЖ-ПИ", 5),
        new("ПЖ", "ПКР", 5, "ПЖ-ПКР", 6),
        new("ПЖ", "ПКР ПИ", 6, "ПЖ-ПКР ПИ", 7),
        new("НГР", "2.0", 0, "НГР-2.0", 1),
        new("НГР", "КНС", 1, "НГР-КНС", 2),
        new("НГР", "УПД", 2, "НГР-УПД", 3),
        new("НГР", "КР", 3, "НГР-КР", 4),
        new("НГР", "XL", 4, "НГР-XL", 5),
        new("НГР", "X2", 5, "НГР-X2", 6),
        new("ТГР", "—", 0, "ТГР", 1),
        new("ВЗУ", "—", 0, "ВЗУ", 1),
        new("ВЗУ", "ПИ", 1, "ВЗУ-ПИ", 2),
        new("ШУЗ", "—", 0, "ШУЗ", 1),
    ];

    public static readonly DefaultController[] Controllers =
    [
        new("SMH4", 1),
        new("SMH5", 2),
        new("KINCO", 3),
        new("PIXEL2", 4),
        new("PIXEL", 5),
    ];

    public static readonly DefaultModification[] Modifications =
    [
        new("SMH4", "SMH4", 4, 1, "HMI 4.3\", 5DI / 3DO / 2AI / 2AO, RS-485, Ethernet"),
        new("SMH5", "SMH5", 5, 1, "HMI 5\", 8DI / 8DO / 4AI / 2AO, RS-485, Ethernet"),
        new("KINCO", "KINCO", 20, 1, "ПЛК KINCO K-серия, модульный, высокоскоростной I/O"),
        // Pixel/Pixel2 нумеруются собственной 4-значной ревизией платы (1020, 1321, 3422…), и именно
        // она и есть hw_version — версия прошивки под конкретную ревизию должна совпадать по hw с
        // ревизией шкафа (hw_version в имени файла дополняется до 4 знаков, см. FwVersionNumber).
        // Раньше в сиде тут стояли выдуманные 40-51 — их выправили на реальные ревизии.
        new("PIXEL2", "PIXEL2", 1000, 1, "универсальный"),
        new("PIXEL2", "PIXEL2-1020", 1020, 2, "8DI / 6DO / 8AI / 2AO"),
        new("PIXEL2", "PIXEL2-1021", 1021, 3, "8DI / 5DO / 8AI / 4AO"),
        new("PIXEL2", "PIXEL2-1320", 1320, 4, "8DI / 6DO / 6AI / 2AO"),
        new("PIXEL2", "PIXEL2-1321", 1321, 5, "8DI / 5DO / 6AI / 4AO"),
        new("PIXEL2", "PIXEL2-3022", 3022, 6, "16DI / 12DO"),
        new("PIXEL2", "PIXEL2-3322", 3322, 7, "16DI / 8DO / 4AI"),
        new("PIXEL2", "PIXEL2-3422", 3422, 8, "16DI / 8DO / 4AO"),
        // Pixel — оригинальное (первое) поколение, отдельное от PIXEL2.
        // Ориентировочный список моделей по каталогу Segnetics, не проверен по реальным шкафам.
        new("PIXEL", "PIXEL-2511", 2511, 1, "первое поколение Pixel, требует уточнения характеристик"),
        new("PIXEL", "PIXEL-2512", 2512, 2, "первое поколение Pixel, требует уточнения характеристик"),
        new("PIXEL", "PIXEL-2514", 2514, 3, "первое поколение Pixel, требует уточнения характеристик"),
        new("PIXEL", "PIXEL-2515", 2515, 4, "первое поколение Pixel, требует уточнения характеристик"),
    ];
}

public static class FirmwareNaming
{
    /// <summary>
    /// Normal:        2.1.042.001.20260422_1348.psl
    /// ОПЦ заявка:    1.1.036.001_(01312)_20260422_1455.psl
    /// ОПЦ SN:        1.1.036.001_SN00042_20260422_1455.psl
    /// Оба независимы — шкаф может иметь и заявку, и SN одновременно.
    ///
    /// Round with the "убрать группу/подтип/контроллер из имени файла" request: the filename used to
    /// be prefixed with the group/subtype folder name and controller name (e.g.
    /// "НГР-КПЧ_SMH5_2.1.042...") and — for a lone .psl upload specifically — always carried a
    /// trailing "_0" regardless of the real sw_version (a Segnetics-toolchain-compatibility quirk
    /// per earlier round notes). Per the operator's explicit call: the folder path already encodes
    /// group/subtype/controller (nothing is lost — see HierarchyService.FwPath), and the numeric
    /// version string alone (`FwVersionNumber.Parse`) is enough for the app to re-derive them for
    /// search/display, so keeping them in the filename too was redundant and made names unwieldy.
    /// Group/subtype/controller now get added as ordinary Tags instead (see UploadView.Upload_Click)
    /// so tag-based search keeps finding the file by the same words. The "_0" suffix is dropped
    /// entirely (no replacement) — flagged in the release notes as worth re-confirming against the
    /// Segnetics toolchain in practice, since that's the one part of this specific rename that isn't
    /// purely cosmetic.
    /// </summary>
    public static string BuildFirmwareFilename(FwVersionNumber version, string ext, string requestNum = "", string cabinetSn = "")
    {
        // Основа имени — ПОЛНАЯ строка версии (version.Raw), то есть ровно имя папки версии, а не
        // номер без даты. Раньше дата дописывалась отдельно и через подчёркивание («…0003_20260101_1200»),
        // из-за чего имя файла и имя папки различались одним символом — сравнить их глазами на диске
        // было невозможно. Теперь «папка = файл», и по имени файла, вырванного из контекста, видно,
        // какой версии он принадлежит (docs/hierarchy-rework-plan.md, этап 1a).
        //
        // ToUpperInvariant тоже убран: он делал имя непохожим на имя папки. Само расширение,
        // наоборот, приводится к НИЖНЕМУ регистру — «.PSL» у одного файла и «.psl» у соседнего
        // означают одно и то же, и без этого «каноническое имя» зависело бы от того, как файл
        // назвали в SMLogix. Уже лежащие на диске файлы приводит к этому же виду разовая операция
        // «Перестроить структуру диска» (DiskLayoutMigrator) — переименование делается только там,
        // где в папке версии ровно один файл, иначе можно осиротить executable_hint у коллег.
        var name = version.Raw + OpcMarkers(requestNum, cabinetSn);
        if (!string.IsNullOrEmpty(ext) && !ext.StartsWith('.'))
            ext = "." + ext;
        return name + ext.ToLowerInvariant();
    }

    /// <summary>Хвост имени с метками ОПЦ — «_(01312)», «_SN00042» или оба подряд. Вынесен затем,
    /// что эти метки приписываются В ДВУХ местах: к имени файла на диске и к номеру версии, который
    /// карточка кладёт в буфер по «Копировать». Разъехавшись, они дали бы ровно то, на что жаловался
    /// оператор, — скопированный номер, по которому нужный файл на диске не находится.</summary>
    public static string OpcMarkers(string requestNum, string cabinetSn)
    {
        var s = "";
        if (!string.IsNullOrEmpty(requestNum)) s += $"_({requestNum})";
        if (!string.IsNullOrEmpty(cabinetSn)) s += $"_SN{cabinetSn}";
        return s;
    }

    /// <summary>Что кладётся в буфер по «Копировать» на карточке выдачи. Для обычной прошивки — её
    /// номер, как было. Для ОПЦ — номер С МЕТКАМИ заявки и заводского номера, то есть ровно то имя,
    /// под которым файл лежит на диске (без расширения): «в копировании версии не отображается номер
    /// заявки и SN, а для ОПЦ при загрузке мы специально сделали написание файла, и копироваться
    /// должно с ним». Номер без меток у ОПЦ бесполезен — он совпадает у всей линейки.</summary>
    public static string CopyableVersionName(string versionRaw, bool isOpc, string requestNum, string cabinetSn) =>
        isOpc ? versionRaw + OpcMarkers(requestNum, cabinetSn) : versionRaw;

    /// <summary>Оба названия одной строкой для переписки и заявок.</summary>
    public static string CardCopyText(string? sourceName, string? finderName, string versionRaw,
        bool isOpc, string requestNum, string cabinetSn)
    {
        static string OneLine(string? value) => (value ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        var source = OneLine(sourceName);
        var name = OneLine(finderName);
        var version = OneLine(CopyableVersionName(versionRaw ?? "", isOpc, requestNum ?? "", cabinetSn ?? ""));
        var finder = string.Join(" ", new[] { name, version }.Where(s => s.Length > 0));
        return $"Исходное название: {(source.Length == 0 ? "не указано" : source)} Название в структуре Finder: {finder}";
    }

    /// <summary>Обратная операция к BuildFirmwareFilename для двух ОПЦ-меток: «_(01312)» → номер
    /// заявки, «_SN00042» → заводской SN. Нужна досмотру диска (HierarchyService.ImportFwCandidates):
    /// версию, загруженную на другой машине, он видит только как папку с файлом, а заявки и SN нет
    /// ни в имени папки, ни в CHANGELOG.md — единственное место, где они записаны, это имя файла.
    /// Чего в имени нет — возвращается пустой строкой, гадать не надо.</summary>
    public static (string RequestNum, string CabinetSn) ParseOpcMarkers(string filename)
    {
        if (string.IsNullOrEmpty(filename)) return ("", "");

        var name = Path.GetFileNameWithoutExtension(filename);
        var request = Regex.Match(name, @"_\((\d+)\)");
        var sn = Regex.Match(name, @"_SN(\d+)", RegexOptions.IgnoreCase);
        return (request.Success ? request.Groups[1].Value : "",
                sn.Success ? sn.Groups[1].Value : "");
    }
}
