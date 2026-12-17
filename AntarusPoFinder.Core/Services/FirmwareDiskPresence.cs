using System.Linq;
using System.Text.RegularExpressions;

namespace AntarusPoFinder.Core.Services;

/// <summary>Отвечает выдаче на один вопрос: «лежит ли эта версия на диске, даже если её папку
/// переименовали?». Точная папка версии (disk_path) может не найтись НЕ потому, что прошивку
/// удалили, а потому, что папку переименовали прямо на диске: откат дописывает суффикс «_ОТКАТАНО»,
/// правка hw переписывает номер в середине имени, перезалив меняет дату, а disk_path в базе остаётся
/// прежним, пока досмотр диска не сверит его заново. Файлы при этом никуда не делись — они в той же
/// папке контроллера, в соседней папке ТОЙ ЖЕ сборки. Прятать такую версию как «удалённую с диска»
/// нельзя: это ровно жалоба «прошивка есть на диске, а поиск пишет, что её нет, и прячет».</summary>
public static class FirmwareDiskPresence
{
    public enum VersionDiskState { Absent, Present, Inaccessible }
    public readonly record struct VersionDirResolution(VersionDiskState State, string? Directory);
    /// <summary>True, если файлы версии реально есть на диске: либо прямо в <paramref name="firmwareDir"/>,
    /// либо в соседней папке того же контроллера, которая опознаётся как ТА ЖЕ сборка — по совпадению
    /// НОМЕРА версии (eq.sub.hw.sw) ИЛИ метки даты-времени сборки (yyyyMMdd_HHmm) в имени. Пустая
    /// строка/недоступная папка — false: присутствие мы не подтвердили (решение о показе принимает
    /// вызывающий по остальным признакам — локальной копии, доступности диска, «наш ли это корень»).</summary>
    public static VersionDiskState VersionPresentOnDisk(string? firmwareDir, string versionRaw)
    {
        return ResolveVersionDirState(firmwareDir, versionRaw).State;
    }

    public static VersionDirResolution ResolveVersionDirState(string? firmwareDir, string versionRaw)
    {
        if (string.IsNullOrEmpty(firmwareDir)) return new(VersionDiskState.Absent, null);
        var exact = HasFiles(firmwareDir);
        if (exact == FolderContent.Files) return new(VersionDiskState.Present, firmwareDir);
        if (exact == FolderContent.Inaccessible) return new(VersionDiskState.Inaccessible, null);
        // Точной папки с файлами нет — но, может, её просто переименовали. Ищем соседа той же сборки.
        var sibling = FindSiblingBuildDir(firmwareDir, versionRaw);
        return sibling.State switch
        {
            FolderContent.Files => new(VersionDiskState.Present, sibling.Directory),
            FolderContent.Inaccessible => new(VersionDiskState.Inaccessible, null),
            _ => new(VersionDiskState.Absent, null)
        };
    }

    /// <summary>Реальная папка версии на диске — то, что надо ОТКРЫВАТЬ и КОПИРОВАТЬ, а не просто
    /// «есть/нет». Возвращает точный <paramref name="firmwareDir"/>, если он существует; иначе соседнюю
    /// папку той же сборки в папке контроллера (папку переименовали прямо на диске — откат дописал
    /// суффикс, правка hw переписала номер, перезалив сменил дату, disk_path устарел после синхры — а
    /// файлы лежат рядом под другим именем). null — ни точной папки, ни узнаваемого соседа: открывать
    /// и копировать нечего.
    ///
    /// Отличие от <see cref="VersionPresentOnDisk"/>: там точная папка засчитывается только с файлами
    /// (вопрос «прятать ли карточку»), здесь достаточно СУЩЕСТВОВАНИЯ точной папки — открытие само
    /// разберётся с её содержимым, а пустую папку показать полезнее, чем сказать «не найдено».</summary>
    /// <param name="requireExactVersion">Для действий над прошивкой совпадения только номера ИЛИ
    /// даты недостаточно: так можно залить перезалив другой сборки. Разрешена лишь однозначно
    /// найденная папка с тем же полным номером и той же меткой сборки.</param>
    public static string? ResolveVersionDir(string? firmwareDir, string versionRaw, bool requireExactVersion = false)
    {
        if (string.IsNullOrEmpty(firmwareDir)) return null;
        // ⚠️ Здесь достаточно СУЩЕСТВОВАНИЯ точной папки, файлы внутри не обязательны — этим метод и
        // отличается от VersionPresentOnDisk (см. комментарий выше). Считать пустую папку
        // отсутствующей нельзя: именно сюда приходит раскладка папок версии, которой надо разложить
        // ещё пустую версию по подпапкам, и открытие, которому пустую папку показать полезнее, чем
        // соврать «не найдено». Через общее состояние это не проводится: там пустая папка —
        // законное «отсутствует».
        if (Directory.Exists(firmwareDir)) return firmwareDir;
        var sibling = FindSiblingBuildDir(firmwareDir, versionRaw, requireExactVersion);
        return sibling.State == FolderContent.Files ? sibling.Directory : null;
    }

    /// <summary>Сосед в папке контроллера (родителе папки версии), опознаваемый как ТА ЖЕ сборка — по
    /// совпадению НОМЕРА версии (eq.sub.hw.sw) ИЛИ метки даты-времени сборки (yyyyMMdd_HHmm) в имени.
    /// Метка сборки уникальна и НЕ меняется при переименовании hw/sw: она и есть отпечаток конкретной
    /// сборки. Совпадение по номеру ловит перезалив с другой датой (тот же eq.sub.hw.sw), по метке —
    /// правку hw/sw прямо на диске (номер в имени переписали, а дату-время — нет). Настоящее удаление
    /// не даёт ни того, ни другого: соседи — ДРУГИЕ сборки, с другим номером И другой датой.</summary>
    private static (FolderContent State, string? Directory) FindSiblingBuildDir(string firmwareDir, string versionRaw,
        bool requireExactVersion = false)
    {
        var parent = Path.GetDirectoryName(firmwareDir);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return (FolderContent.Empty, null);

        var core = VersionCore(versionRaw);
        var stamp = VersionStamp(versionRaw);
        if (core is null && stamp is null) return (FolderContent.Empty, null);

        try
        {
            // ⚠️ Сначала отбор по ИМЕНИ, и только потом заглядывание внутрь. Порядок здесь не
            // косметика: HasFiles рекурсивно обходит все подпапки, и если звать его до отбора,
            // поиск переименованной версии перелопатит КАЖДУЮ соседнюю папку контроллера, включая
            // заведомо чужие сборки. На сетевом диске с десятками версий это та самая задумчивость
            // на ровном месте, от которой в этом коде уходили не раз.
            var matches = Directory.EnumerateDirectories(parent)
                .Select(dir =>
                {
                    var name = Path.GetFileName(dir);
                    var sameNumber = core is not null && core == VersionCore(name);
                    var sameBuild = stamp is not null && name.Contains(stamp, StringComparison.OrdinalIgnoreCase);
                    if (requireExactVersion)
                    {
                        // Метка сборки есть у обоих — обязана совпасть: это и отличает перезалив от
                        // той же сборки. Но на общем диске метку регулярно ДОПИСЫВАЮТ к имени папки
                        // уже существующей версии или, наоборот, срезают при перекладке — тогда она
                        // есть только с одной стороны, сравнивать не с чем, и полного совпадения
                        // номера достаточно. Вслепую это не выбирает: ниже требуется единственный
                        // кандидат, два претендента с одним номером по-прежнему дают отказ.
                        var folderStamp = VersionStamp(name);
                        sameBuild = sameNumber && (stamp is null || folderStamp is null || stamp == folderStamp);
                    }
                    return (dir, sameNumber, sameBuild);
                })
                .Where(x => requireExactVersion ? x.sameBuild : x.sameNumber || x.sameBuild)
                // Совпадение по МЕТКЕ сборки вперёд совпадения по номеру: метка уникальна для
                // конкретной сборки, номер же повторяется у перезаливов. Дальше — по алфавиту, чтобы
                // выбор не зависел от порядка, в котором файловая система отдала каталоги.
                .OrderBy(x => x.sameBuild ? 0 : 1)
                .ThenBy(x => x.dir, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Два кандидата одной версии — это уже неоднозначность. Для просмотра списка это
            // допустимо, для прошивки контроллера выбор по алфавиту недопустим.
            if (requireExactVersion && matches.Count != 1) return (FolderContent.Empty, null);

            var inaccessible = false;
            foreach (var m in matches)
            {
                var files = HasFiles(m.dir);
                if (files == FolderContent.Files) return (FolderContent.Files, m.dir);
                if (files == FolderContent.Inaccessible) inaccessible = true;
            }
            return inaccessible ? (FolderContent.Inaccessible, null) : (FolderContent.Empty, null);
        }
        catch (IOException) { return (FolderContent.Inaccessible, null); }
        catch (UnauthorizedAccessException) { return (FolderContent.Inaccessible, null); }
    }

    private static readonly Regex BuildStamp = new(@"\d{8}_\d{4,6}", RegexOptions.Compiled);

    /// <summary>Метка даты-времени сборки в строке версии/имени папки — «yyyyMMdd_HHmm» (реже с
    /// секундами), см. FwVersionNumber. Это отпечаток конкретной сборки: он остаётся прежним, когда
    /// на диске переписывают hw/sw в номере, поэтому по нему сборку можно опознать под переименованным
    /// именем. null — метки нет (версия без даты): тогда опираемся только на номер.</summary>
    private static string? VersionStamp(string name)
    {
        var m = BuildStamp.Match(name);
        return m.Success ? m.Value : null;
    }

    internal enum FolderContent
    {
        Empty,
        Files,
        Inaccessible
    }

    internal static Func<string, FolderContent>? ContentProbeOverride { get; set; }

    private static FolderContent HasFiles(string dir)
    {
        if (ContentProbeOverride is not null) return ContentProbeOverride(dir);
        try
        {
            // Нет папки — это НЕ «недоступно», а «пусто»: точную папку версии чаще всего
            // переименовали прямо на диске, и дальше по коду запускается поиск соседа той же
            // сборки. Если бы несуществующая папка считалась недоступной, весь смысл класса
            // (найти переименованную версию) пропадал бы — сосед не искался бы вовсе.
            // Inaccessible остаётся только за настоящим отказом доступа — исключением ниже.
            if (!Directory.Exists(dir)) return FolderContent.Empty;
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any()
                ? FolderContent.Files
                : FolderContent.Empty;
        }
        catch (IOException) { return FolderContent.Inaccessible; }
        catch (UnauthorizedAccessException) { return FolderContent.Inaccessible; }
    }

    /// <summary>Номер версии — первые четыре сегмента «eq.sub.hw.sw» строки версии или имени папки,
    /// без хвоста с датой и любых суффиксов после него. Сравниваем как есть, в той же записи, что и на
    /// диске (hw/sw в именах папок не всегда с ведущими нулями), поэтому «1.1.4.38.&lt;дата&gt;» и
    /// «1.1.4.38.&lt;дата&gt;_ОТКАТАНО» дают ОДИН номер, а «1.1.4.40.…» — уже другой. null, если сегментов
    /// меньше четырёх (не похоже на номер версии).</summary>
    private static string? VersionCore(string name)
    {
        var parts = name.Split('.');
        if (parts.Length < 4) return null;
        // Пометку, дописанную к самому номеру, в номер не включаем: откат даёт
        // «3.0.0004.0001_ОТКАТАНО», и без этой обрезки такая папка не опознавалась как ТА ЖЕ версия —
        // то есть ровно в момент отката переименованная папка переставала находиться. Когда метка
        // сборки идёт отдельным куском после точки («3.0.0004.0002.20260819_1422_ОТКАТАНО»), первые
        // четыре куска и так чистые, и обрезка ничего не меняет. Подчёркивания внутри самого номера
        // не бывает: счётчик — это цифры или буква с четырьмя цифрами (см. FwVersionNumber).
        var counter = parts[3].Split('_')[0];
        return counter.Length == 0 ? null : string.Join('.', parts[0], parts[1], parts[2], counter);
    }
}
