using System;
using System.Collections.Generic;
using System.Globalization;
using AntarusPoFinder.Core.Data;

namespace AntarusPoFinder.Core.Services;

/// <summary>Уборка корзины по сроку (docs/firmware-trash.md). Отдельной службы у программы нет,
/// поэтому уборка идёт тихо: при запуске и после синхронизации конфига. Без окон и без вопросов —
/// человек уже ответил на вопрос неделю назад, когда нажал «удалить».</summary>
public static class FirmwareTrashCleanup
{
    /// <summary>Насколько свежей должна быть связь с общим конфигом, чтобы машина имела право
    /// стирать окончательно.</summary>
    public const int FreshnessHours = 36;

    public sealed record Result(int Purged, int Postponed, string PostponedReason);

    /// <summary>Пройтись по корзине и стереть всё, чей срок вышел.
    ///
    /// Условий два, и второе важнее первого. Мало того, что срок вышел — машина ещё обязана БЫТЬ В
    /// КУРСЕ последних новостей. Иначе возможен такой порядок событий:
    ///
    /// 1. 28-го машина A удалила версию;
    /// 2. 29-го машина B вернула её из корзины;
    /// 3. 30-го машина A, которая всё это время не синхронизировалась, увидела «срок вышел» и
    ///    стёрла файлы совсем.
    ///
    /// Возврат бы доехал — возвращать было бы уже нечего. Поэтому машина, давно не видевшая общего
    /// конфига, не стирает ничего: откладывает до следующей связи. Корзина при этом не растёт
    /// бесконечно, просто уборка ждёт — а ждать дешевле, чем стирать чужое решение.
    ///
    /// <paramref name="lastCheckedAt"/> — ConfigService.ConfigLastCheckedAt(): когда машина в
    /// последний раз успешно ЧИТАЛА общий конфиг. Именно чтение, а не применение: отсутствие
    /// новостей — тоже новость, и оно означает, что возврата не было.
    ///
    /// Пустое значение (общий конфиг не настроен вовсе — одиночная установка) считается «в курсе»:
    /// там нет второй машины, с которой можно разойтись, и держать корзину вечно было бы ничем не
    /// оправдано.</summary>
    public static Result Sweep(Database db, string lastCheckedAt, DateTime now, bool sharedConfigConfigured)
    {
        var trashed = db.GetTrashedFwVersions();
        var due = new List<TrashedFwVersion>();
        foreach (var item in trashed)
            if (DateTime.TryParse(item.PurgeAfter, CultureInfo.InvariantCulture, DateTimeStyles.None, out var until)
                && until <= now)
                due.Add(item);

        if (due.Count == 0) return new Result(0, 0, "");

        if (sharedConfigConfigured && !IsFresh(lastCheckedAt, now))
            return new Result(0, due.Count,
                "машина давно не читала общий конфиг — пока не убедимся, что версию не вернули на другой, стирать нельзя");

        var purged = 0;
        foreach (var item in due)
        {
            try { FirmwareTrash.Purge(item.TrashPath); }
            catch { /* файлы могли убрать руками; запись всё равно закрываем */ }
            db.PurgeTrashedFwVersion(item.Id, now);
            purged++;
        }
        return new Result(purged, 0, "");
    }

    private static bool IsFresh(string lastCheckedAt, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(lastCheckedAt)) return false;
        return DateTime.TryParse(lastCheckedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
               && (now - at).TotalHours <= FreshnessHours;
    }
}
