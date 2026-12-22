using System.Collections.Generic;
using System.IO;
using System.Linq;
using AntarusPoFinder.Core.Loader;

namespace AntarusPoFinder.Core.Services;

/// <summary>Папки, в которых ищется файл проекта ПЛК. Разные шаги ищут в разных наборах — это не
/// избыточность, а осознанная разница (см. SearchView.CandidateFolders/VersionFolders):
/// <list type="bullet">
/// <item><description><b>Candidate</b> — кандидаты для просмотра папок. Для открытия файла
/// используется только Version: даже явная подсказка не разрешает брать чужую версию.</description></item>
/// <item><description><b>Version</b> — строго папки ЭТОЙ версии. Для .psl/.lfs подмена соседней
/// версией недопустима: в контроллер уехала бы чужая прошивка.</description></item>
/// <item><description><b>Filtered</b> — прежний набор для детекта смешанных проектов. Сохранён для
/// совместимости вызывающего кода; поиск ПЛК теперь ограничен Version на каждом шаге.</description></item>
/// </list></summary>
public sealed record PlcOpenSources
{
    public IReadOnlyList<string> CandidateFolders { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> VersionFolders { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> FilteredFolders { get; init; } = Array.Empty<string>();

    /// <summary>Явно указанный оператором при загрузке исполняемый файл (FwVersionRecord.ExecutableHint).</summary>
    public string? ExecutableHint { get; init; }

    /// <summary>Папка версии на сетевом диске — последний фоллбэк: показать содержимое папки
    /// полезнее, чем сказать «не найдено».</summary>
    public string? NetworkFolder { get; init; }

    /// <summary>Номер версии, чей файл ищут. У ОПЦ папка названа заявкой и заводским номером шкафа,
    /// поэтому сборки одного шкафа лежат В ОДНОЙ папке, и «папок этой версии» для них мало —
    /// нужен ещё и разбор имени файла (см. <see cref="VersionFileMatch"/>). Пусто — прежнее
    /// поведение: первый найденный.</summary>
    public string? VersionRaw { get; init; }
}

/// <summary>Какой именно файл откроет кнопка «Открыть прошивку ПЛК».
///
/// Одно место и для самого открытия, и для подписи кнопки. Раньше решение жило только внутри
/// SearchView.OpenPlc, а карточка отдельно угадывала «.psl или .lfs» — из-за чего расширение на
/// кнопке появлялось лишь у проектов Segnetics, а у KINCO и любых прочих кнопка оставалась без
/// расширения, хотя открывался вполне конкретный файл. Теперь расширение берётся у того самого
/// файла, который реально откроется — для любого типа проекта.
///
/// Ходит на диск (в т.ч. на сетевой) — звать из фонового потока, не из отрисовки.</summary>
public static class PlcOpenResolver
{
    /// <summary>Проекты, где программа ПЛК и панель лежат в ОДНОЙ папке — это не только KINCO: то же
    /// бывает у любого вендора, где панель собирается отдельным файлом рядом с программой.</summary>
    public static readonly string[] PlcExtensions = { ".kpr", ".kpj", ".kpro", ".cpj", ".prj" };
    /// <summary>.fsprj (FStudio) добавлен позже остальных, и его отсутствие здесь стоило дорого: файл
    /// панели этого формата не опознавался ни автодетектом внутри загруженной папки проекта, ни
    /// подписью кнопки, хотя выбрать его в модерации фильтр диалога предлагал. Про то, что проект
    /// этого формата живёт ПАПКОЙ, знает <see cref="HmiProjectFormat"/>.</summary>
    public static readonly string[] HmiExtensions = { ".dpj", ".emt", ".emtp", ".emsln", ".fsprj" };

    /// <summary>Этот файл — проект панели. Отдельным методом, потому что список выше нужен не только
    /// тому, кто ОТКРЫВАЕТ проект, но и тому, кто решает «есть ли у версии панель вообще» (карточка
    /// поиска, SearchView.ScanVersionFolder).
    ///
    /// ⚠️ Второго такого списка в программе быть не должно, и вот почему. У карточки он был свой —
    /// «KincoHmiExts» из четырёх расширений KINCO, без <c>.fsprj</c>: список завели, когда панели
    /// были только кинковские, а когда .fsprj добавили сюда, про второе место не вспомнили. Итог:
    /// версия, у которой панель лежит проектом FStudio прямо в папке версии и не записана в
    /// <c>hmi_path</c>, на карточке честно считалась «без HMI» — ни строки «HMI ✓», ни кнопки, — при
    /// том что нажми её кто-нибудь, <see cref="HmiOpenResolver"/> тот же файл нашёл бы по этому же
    /// списку. Правило простое: расширения панели спрашивают ЗДЕСЬ.</summary>
    public static bool IsHmiProjectFile(string? path) =>
        !string.IsNullOrEmpty(path)
        && HmiExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Сопроводительные файлы — открывать их вместо проекта бессмысленно.</summary>
    private static readonly string[] DocExtensions =
        { ".md", ".txt", ".log", ".pdf", ".doc", ".docx", ".xls", ".xlsx" };

    /// <summary>Путь, который откроется по «Открыть прошивку ПЛК», или null — открывать нечего.
    /// Может вернуть ПАПКУ (последний фоллбэк), а не файл.</summary>
    public static string? Resolve(PlcOpenSources src)
    {
        // 1. Явно указанный оператором файл — работает для любого проекта и для файлов во вложенных
        //    папках; ему приоритет над любой эвристикой.
        if (ExecutableHintResolver.Normalize(src.ExecutableHint) is not null)
            foreach (var dir in src.VersionFolders)
                if (ExecutableHintResolver.Resolve(dir, src.ExecutableHint) is { } hinted)
                    return hinted;

        // 2. Проект Segnetics: открывать надо именно .psl (исходник SMLogix) — .lfs не открывается
        //    ничем, кроме лоадера, а общая эвристика «первый непонятный файл в папке» вполне могла
        //    взять его и молча открыть блокнот.
        //    VersionRaw здесь важен не меньше подсказки: в общей папке ОПЦ одного шкафа «первый
        //    найденный .psl» — это соседняя сборка того же шкафа (см. VersionFileMatch).
        if (LoaderFiles.ResolveForVersion(src.VersionFolders, null, null, src.VersionRaw,
                LoaderFiles.PslExtension) is { } psl) return psl;
        if (LoaderFiles.ResolveForVersion(src.VersionFolders, null, null, src.VersionRaw,
                LoaderFiles.LfsExtension) is { } lfs) return lfs;
        if (LoaderFiles.ResolveForVersion(src.VersionFolders, null, null, src.VersionRaw,
                LoaderFiles.ZopExtension) is { } zop) return zop;

        // 3. Программа ПЛК может лежать во вложенной папке, рядом с панелью или без неё. Искать
        //    по всему кэшу нельзя: иначе нашли бы программу другой версии того же подтипа.
        if (FindByExtensions(src.VersionFolders, PlcExtensions) is { } plc) return plc;

        // 4. Общий детект — тоже только в этой версии, без подстановки соседней при пустой папке.
        foreach (var dir in src.VersionFolders)
            if (FindUsableFile(dir, src.ExecutableHint) is { } target) return target;

        return !string.IsNullOrEmpty(src.NetworkFolder) && Directory.Exists(src.NetworkFolder)
            ? src.NetworkFolder
            : null;
    }

    /// <summary>Расширение файла, который откроется, в нижнем регистре и с точкой («.psl») — его и
    /// пишем на кнопке. null — открывается папка либо файл без расширения, тогда кнопка без скобок:
    /// пустые скобки хуже, чем их отсутствие.</summary>
    public static string? ExtensionOf(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        // Откроется ПАПКА — расширения нет, даже если в её имени есть точки. Проверка обязательна:
        // имена папок здесь как раз из точек и состоят («2.1.041_hmi», папка версии на диске), и
        // Path.GetExtension честно вернул бы для них «.041_hmi» — на кнопке получилось бы
        // «Открыть HMI проект (.041_hmi)». Поймано тестом, а не глазами.
        if (Directory.Exists(path)) return null;
        var ext = Path.GetExtension(path);
        return string.IsNullOrEmpty(ext) ? null : ext.ToLowerInvariant();
    }

    /// <summary>Расширение того, что откроет кнопка — Resolve + ExtensionOf одним вызовом.</summary>
    public static string? ResolveExtension(PlcOpenSources src) => ExtensionOf(Resolve(src));

    /// <summary>Первый файл с одним из расширений во всём дереве первой же доступной папки. Общий для
    /// ПЛК и панели (см. HmiOpenResolver) — детект по расширениям у них одинаковый, разные только
    /// наборы расширений и порядок вариантов вокруг.</summary>
    public static string? FindByExtensions(IEnumerable<string> dirs, string[] exts)
    {
        foreach (var dir in dirs)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
            try
            {
                var hit = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                    .FirstOrDefault(f => exts.Contains(Path.GetExtension(f).ToLowerInvariant()));
                if (hit is not null) return hit;
            }
            catch (Exception)
            {
                // Недоступная папка (сеть отвалилась, нет прав) — это «не нашли», а не ошибка:
                // один битый путь не должен ронять отрисовку всей выдачи поиска.
            }
        }
        return null;
    }

    /// <summary>Первый файл в папке, похожий на открываемый: подсказка оператора, иначе первый
    /// не-сопроводительный файл верхнего уровня.</summary>
    private static string? FindUsableFile(string dir, string? hint)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
        if (ExecutableHintResolver.Resolve(dir, hint) is { } preferred) return preferred;
        try
        {
            return Directory.EnumerateFiles(dir)
                .FirstOrDefault(f => !DocExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())
                    && !IsHmiProjectFile(f) && !VersionLayout.IsServiceFile(f) && !JunkFiles.IsJunk(f));
        }
        catch (Exception)
        {
            return null;
        }
    }
}
