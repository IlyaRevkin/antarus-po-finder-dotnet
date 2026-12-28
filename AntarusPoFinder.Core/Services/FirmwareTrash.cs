using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AntarusPoFinder.Core.Infrastructure;

namespace AntarusPoFinder.Core.Services;

/// <summary>Файловая половина корзины прошивок (docs/firmware-trash.md): куда уезжает папка версии
/// на время отсрочки и как она возвращается обратно.
///
/// Папка версии именно ПЕРЕНОСИТСЯ, а не остаётся лежать на месте под надгробием. Причина
/// практическая: имя папки версии должно освободиться. Самый вероятный путь к возврату — тот же,
/// что случился живьём: прошивку удалили, а через день залили заново из того же исходника. Останься
/// папка на месте, новая запись создала бы каталог с тем же именем и подмешалась бы к файлам
/// удалённой — вперемешку и молча.
///
/// Корзина лежит рядом с «ПО», на том же томе: перенос тогда — переименование каталога, мгновенное
/// даже для HMI-проекта в гигабайт. Внутри — плоско, по sync_id: дерево
/// «тип\подтип\контроллер\версия» внутри корзины добавило бы ещё уровень к и без того длинным путям
/// сетевого диска, а sync_id уникален и переживает переименование версии.</summary>
public static class FirmwareTrash
{
    public const string FolderName = ".Корзина";

    /// <summary>Что сохраняем рядом с файлами. Страховка на случай, когда база и диск разъехались:
    /// по самой корзине должно быть понятно, что это за папка и куда её возвращать, без SQLite.</summary>
    public sealed record Manifest(
        string SyncId, string VersionRaw, string DiskPath, string HmiPath,
        string DeletedBy, string DeletedAt, string PurgeAfter);

    public sealed record Moved(string TrashPath, IReadOnlyList<string> Warnings);

    /// <summary>Корень корзины для версии, лежащей по этому пути. Ищем в пути сегмент «ПО» и кладём
    /// корзину рядом с ним — так она оказывается на том же томе и вне дерева, которое обходит
    /// досмотр диска. Пути без «ПО» (чужая раскладка, тесты) обслуживаем тем же правилом на
    /// глазок: четыре уровня вверх — это ровно ПО\тип\подтип\контроллер\версия.</summary>
    public static string RootFor(string diskPath)
    {
        var full = Path.GetFullPath(diskPath);
        var dir = new DirectoryInfo(full);
        while (dir is not null)
        {
            if (string.Equals(dir.Name, "ПО", StringComparison.OrdinalIgnoreCase) && dir.Parent is not null)
                return Path.Combine(dir.Parent.FullName, FolderName);
            dir = dir.Parent;
        }

        var up = full;
        for (var i = 0; i < 5 && Path.GetDirectoryName(up) is { Length: > 0 } parent; i++) up = parent;
        return Path.Combine(up, FolderName);
    }

    /// <summary>Убрать файлы версии в корзину. Возвращает путь, куда они уехали, и предупреждения —
    /// по той же договорённости, что и прежнее удаление: не получилось убрать файл — операция всё
    /// равно состоялась, человеку сказали словами.
    ///
    /// Пустой путь (у версии нет папки) — не ошибка: запись уйдёт в корзину одной лишь отметкой в
    /// базе, возвращать будет нечего, и это нормальное состояние для записи без файлов.</summary>
    public static Moved Move(string syncId, string versionRaw, string diskPath, string hmiPath,
        string deletedBy, DateTime now, DateTime purgeAfter)
    {
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(diskPath) || !Directory.Exists(diskPath))
            return new Moved("", warnings);

        var slot = Path.Combine(RootFor(diskPath), SafeSlot(syncId, versionRaw));
        try
        {
            // Повторное удаление той же версии после возврата не должно упираться в занятый слот:
            // прошлой папки там быть уже не может (возврат её забрал), но мусор от оборванной
            // операции — может.
            if (Directory.Exists(slot)) FileSystemHelpers.RmtreeSafe(slot);
            Directory.CreateDirectory(slot);

            MoveTree(diskPath, Path.Combine(slot, Path.GetFileName(Path.TrimEndingDirectorySeparator(diskPath))));

            // HMI-проект переносим по тому же правилу, по которому его раньше удаляли: только если
            // в пути есть номер версии. Иначе это общая папка проекта на всю линейку, и унести её в
            // корзину значит забрать её у живых версий.
            if (!string.IsNullOrEmpty(hmiPath) &&
                hmiPath.Contains(versionRaw, StringComparison.OrdinalIgnoreCase))
            {
                var hmiSlot = Path.Combine(slot, "HMI-проект");
                if (Directory.Exists(hmiPath)) MoveTree(hmiPath, Path.Combine(hmiSlot, Path.GetFileName(Path.TrimEndingDirectorySeparator(hmiPath))));
                else if (File.Exists(hmiPath))
                {
                    Directory.CreateDirectory(hmiSlot);
                    File.Move(hmiPath, Path.Combine(hmiSlot, Path.GetFileName(hmiPath)), overwrite: true);
                }
            }

            WriteManifest(slot, new Manifest(syncId, versionRaw, diskPath, hmiPath, deletedBy,
                now.ToString("yyyy-MM-dd HH:mm:ss"), purgeAfter.ToString("yyyy-MM-dd HH:mm:ss")));
            return new Moved(slot, warnings);
        }
        catch (Exception ex)
        {
            warnings.Add($"Папка версии: {ex.Message}");
            return new Moved(Directory.Exists(slot) ? slot : "", warnings);
        }
    }

    public sealed record Restored(bool FilesReturned, string Reason, IReadOnlyList<string> Warnings);

    /// <summary>Вернуть файлы из корзины на их прежнее место.
    ///
    /// Три исхода, и ни один не считается аварией:
    /// • вернули — обычный случай;
    /// • возвращать нечего (записи без файлов, либо корзина уже опустела: файлы вернула соседняя
    ///   машина, у которой тот же сетевой диск) — тогда просто ничего не делаем, операция
    ///   идемпотентная;
    /// • возвращать НЕКУДА: на прежнем пути уже лежит папка. Файлы остаются в корзине, и причина
    ///   отдаётся наверх словами. Подменять содержимое занятого каталога нельзя: вероятнее всего
    ///   там та же прошивка, залитая заново, и это чужие свежие файлы.</summary>
    public static Restored Restore(string trashPath, string diskPath, string hmiPath, string versionRaw)
    {
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(trashPath) || !Directory.Exists(trashPath))
            return new Restored(false, "", warnings);
        if (string.IsNullOrWhiteSpace(diskPath))
            return new Restored(false, "у версии не записан путь на диске", warnings);

        var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(diskPath));
        var source = Path.Combine(trashPath, folderName);
        if (!Directory.Exists(source)) return new Restored(false, "", warnings);

        if (Directory.Exists(diskPath))
            return new Restored(false, "на прежнем пути уже лежит папка", warnings);

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(diskPath)!);
            MoveTree(source, diskPath);
        }
        catch (Exception ex)
        {
            warnings.Add($"Папка версии: {ex.Message}");
            return new Restored(false, ex.Message, warnings);
        }

        try
        {
            var hmiSlot = Path.Combine(trashPath, "HMI-проект");
            if (!string.IsNullOrEmpty(hmiPath) && Directory.Exists(hmiSlot))
            {
                var inside = Directory.EnumerateFileSystemEntries(hmiSlot).FirstOrDefault();
                if (inside is not null && !Directory.Exists(hmiPath) && !File.Exists(hmiPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(hmiPath)!);
                    if (Directory.Exists(inside)) MoveTree(inside, hmiPath);
                    else File.Move(inside, hmiPath, overwrite: false);
                }
            }
        }
        catch (Exception ex) { warnings.Add($"HMI-проект: {ex.Message}"); }

        try { if (Directory.Exists(trashPath)) FileSystemHelpers.RmtreeSafe(trashPath); }
        catch { /* пустая папка в корзине безвредна */ }

        return new Restored(true, "", warnings);
    }

    /// <summary>Стереть содержимое корзины для этой версии — срок вышел. Отсюда возврата нет, это
    /// и есть то самое «безвозвратно», которым раньше было обычное удаление.</summary>
    public static void Purge(string trashPath)
    {
        if (string.IsNullOrWhiteSpace(trashPath) || !Directory.Exists(trashPath)) return;
        FileSystemHelpers.RmtreeSafe(trashPath);
    }

    /// <summary>Перенос дерева. На одном томе это мгновенное переименование; если тома разные
    /// (корзину вынесли в другое место), Move бросает — копируем и убираем источник, честно платя
    /// временем, вместо того чтобы делать вид, что перенос всегда дешёвый.</summary>
    private static void MoveTree(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        try { Directory.Move(from, to); }
        catch (IOException)
        {
            FileSystemHelpers.CopyTree(from, to);
            FileSystemHelpers.RmtreeSafe(from);
        }
    }

    /// <summary>Имя папки в корзине. Основа — sync_id: он уникален и не содержит ничего, что надо
    /// чистить. Номер версии дописываем следом только ради человека, который откроет корзину в
    /// проводнике, и обрезаем — длина пути на сетевом диске и так в дефиците.</summary>
    private static string SafeSlot(string syncId, string versionRaw)
    {
        var id = string.IsNullOrWhiteSpace(syncId) ? Guid.NewGuid().ToString("N") : syncId.Trim();
        var tail = new string((versionRaw ?? "").Where(ch => !Path.GetInvalidFileNameChars().Contains(ch)).ToArray());
        if (tail.Length > 40) tail = tail[..40];
        return string.IsNullOrWhiteSpace(tail) ? id : $"{id} {tail}";
    }

    private static void WriteManifest(string slot, Manifest manifest)
    {
        try
        {
            File.WriteAllText(Path.Combine(slot, "restore.json"),
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* подсказка для человека, не условие работы */ }
    }
}
