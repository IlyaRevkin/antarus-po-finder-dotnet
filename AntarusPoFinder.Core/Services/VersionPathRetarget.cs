using System.IO;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

/// <summary>Сохранённый у версии путь к ДОКУМЕНТУ, когда папку версии на диске переименовали.
///
/// <b>Откуда.</b> Жалоба Ильи 17.12.2026: «через модерацию задал жёстко брать инструкцию из первой
/// версии — всё равно заглушка». Разбор на живом диске: у ТГР SMH4 первую версию откатили, папка на
/// диске стала <c>3.0.0004.0001_ОТКАТАНО</c>, а записанный у ОСТАЛЬНЫХ версий путь к её инструкции
/// так и остался <c>…\3.0.0004.0001\Инструкция\инструкция_3.0.0004.0001.pdf</c> — без суффикса.
/// Такого файла нет, резолвер честно возвращал «ничего», карточка откатывалась на собственную папку
/// версии, а там лежит заглушка. То есть «взять инструкцию у соседней версии» ломалось ровно в тот
/// момент, когда соседнюю версию откатывали, — и молча.
///
/// Для папки ПРОШИВКИ этот случай разобран давно (см. <see cref="FirmwareDiskPresence.ResolveVersionDir"/>:
/// откат дописывает суффикс, правка hw переписывает номер, перезалив меняет дату). Документы ту же
/// защиту не получили. Здесь она к ним и прикручивается: в сохранённом пути ищется сегмент-версия,
/// и если его папки нет, он заменяется на реально найденную папку ТОЙ ЖЕ сборки.
///
/// Строго: подставляется только однозначно опознанная папка с тем же полным номером и той же меткой
/// сборки (<c>requireExactVersion</c>). Подсунуть документ от другой сборки хуже, чем не найти
/// ничего.</summary>
public static class VersionPathRetarget
{
    /// <summary>Тот же путь, если он существует или чинить нечего; путь внутри переименованной папки
    /// версии, если она нашлась; иначе исходный путь без изменений.</summary>
    public static string? Fix(string? storedPath)
    {
        if (string.IsNullOrWhiteSpace(storedPath)) return storedPath;
        try
        {
            if (File.Exists(storedPath) || Directory.Exists(storedPath)) return storedPath;
            var full = Path.GetFullPath(storedPath);
            var tail = "";
            for (var folder = full; !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
            {
                var name = Path.GetFileName(folder);
                if (name.Length == 0) break;
                if (FwVersionNumber.Parse(name) is not null)
                {
                    // Папка версии на месте — значит, пропал сам файл, и подменять тут нечего.
                    if (Directory.Exists(folder)) return storedPath;
                    var real = FirmwareDiskPresence.ResolveVersionDir(folder, name, requireExactVersion: true);
                    return real is null ? storedPath : Path.Combine(real, tail);
                }
                tail = tail.Length == 0 ? name : Path.Combine(name, tail);
            }
            return storedPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or PathTooLongException)
        {
            return storedPath;
        }
    }
}
