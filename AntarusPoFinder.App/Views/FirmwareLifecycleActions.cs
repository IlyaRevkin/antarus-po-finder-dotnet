using System.IO;
using System.Windows;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Infrastructure;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

/// <summary>ТРИ РЕШЕНИЯ О СУДЬБЕ ПРОШИВКИ В ОДНОМ МЕСТЕ: выключить (и включить обратно), откатить,
/// удалить.
///
/// <b>Откуда взялось.</b> Просьба Ильи от 21.12.2026: «добавь возможность через модерирование
/// прошивки её отключить или откатить или удалить». До сих пор эти кнопки жили только в
/// Настройках → Прошивки, то есть человек, который как раз смотрит версию на модерации, обязан был
/// уйти в другой раздел, найти её там заново в общем списке и только тогда решить.
///
/// Код вынесен сюда, а не продублирован в странице модерации намеренно: тот же урок, что был с
/// кнопкой «В релиз» (см. NewVersionsView.ReleaseButton_Click) — второй способ сделать то же самое
/// неизбежно разъезжается с первым, и расходятся не кнопки, а последствия: сообщение коллегам,
/// запись в журнал, освобождение номера.
///
/// <b>Почему список записей, а не одна.</b> Одна прошивка, заведённая на несколько подтипов шкафа,
/// лежит в базе несколькими записями и ОДНИМИ файлами на диске (FirmwareSubtypeLinkService).
/// В Настройках выбрана ровно одна строка, на модерации строка — вся прошивка целиком. Поэтому
/// действие принимает набор записей, спрашивает ОДИН раз и говорит в вопросе, скольких записей оно
/// коснётся: узнавать объём после нажатия — худшее, что можно сделать с необратимым действием.</summary>
internal static class FirmwareLifecycleActions
{
    /// <summary>Выключить версию или включить её обратно. Возвращает true, если состояние
    /// изменилось и список у вызывающего надо перечитать.</summary>
    public static bool ToggleDisabled(
        AppServices services, IAppHost host, IReadOnlyList<FwVersionRecord> records, string title)
    {
        if (records.Count == 0) return false;
        var first = records[0];

        if (records.Any(r => FwStatus.IsRolledBack(r.Status)))
        {
            AppMessageBox.Show("Версия откатана. Сначала верните её в активные, потом решайте, выдавать её или нет.",
                "Выключение версии", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        // Включение обратно вопросов не задаёт: оно ничего не теряет и отменяется той же кнопкой.
        if (FwStatus.IsDisabled(first.Status))
        {
            var enabled = records.Count(r => r.Id is int id && services.Db.EnableFwVersion(id));
            if (enabled == 0) return false;
            Announce(services, host, records, $"Включена версия {first.DisplayVersion}",
                $"Версия включена: {title}");
            return true;
        }

        var reply = AppMessageBox.Show(
            $"Выключить версию {first.DisplayVersion}?\n\n{title}\n\n" +
            "Версия перестанет показываться в поиске и выдаче, но останется в истории.\n" +
            "SW-номер за ней сохраняется, файлы и папка на диске не трогаются.\n" +
            "Включить обратно можно этой же кнопкой." + Scope(records),
            "Выключение версии", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return false;

        var disabled = records.Count(r => r.Id is int id && services.Db.DisableFwVersion(id));
        if (disabled == 0) return false;
        Announce(services, host, records, $"Выключена версия {first.DisplayVersion}",
            $"Версия выключена: {title}");
        return true;
    }

    /// <summary>Пометить версию откатанной: номер освобождается, файлы остаются на месте.</summary>
    public static bool Rollback(
        AppServices services, IAppHost host, IReadOnlyList<FwVersionRecord> records, string title)
    {
        if (records.Count == 0) return false;
        var first = records[0];

        if (records.All(r => FwStatus.IsRolledBack(r.Status)))
        {
            AppMessageBox.Show("Эта версия уже откатана.", "Откат версии",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        // Пока в папку версии пишет долгая операция (сборка LFS, заливка), менять каталог нельзя:
        // на диске остался бы файл, которому в базе больше ничего не отвечает.
        foreach (var record in records)
            if (BusySubjectGuard.Blocked(services, record.DiskPath, "Откат версии")) return false;

        var reply = AppMessageBox.Show(
            $"Откатить версию {first.DisplayVersion}?\n\n{title}\n\n" +
            "Запись в базе будет помечена как откатанная.\nСледующая загрузка получит тот же SW-номер заново.\n" +
            "Файлы на диске останутся нетронутыми." + Scope(records),
            "Откат версии", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return false;

        foreach (var record in records)
            if (record.Id is int id) services.Db.RollbackFwVersion(id);

        // Правка состояния прошивки — такая же неотправленная правка, как правка справочника: без
        // регистрации в накопителе плашка «изменений не отправлено» молчит, и у коллег версия
        // остаётся прежней.
        host.PushCatalogChange($"Откатана версия {first.DisplayVersion}",
            first.Id?.ToString() ?? "", NotificationCategory.FirmwareCatalogChanged);
        host.InvalidateSearchResults();
        host.ShowStatus($"Откатана: {title}", category: NotificationCategory.FirmwareCatalogChanged);
        return true;
    }

    /// <summary>Удалить прошивку. С появлением корзины (docs/firmware-trash.md) это больше не
    /// «безвозвратно»: запись уходит из всех выдач сразу, а файлы — не в небытие, а в корзину, из
    /// которой их можно вернуть, пока не вышел срок. Повод — живой случай 28.12.2026: наладчик
    /// удалил рабочую версию ПЖ 2.0, папка ушла с сетевого диска, надгробие разъехалось по машинам,
    /// и возвращать оказалось нечего и нечем.
    ///
    /// Срок ноль дней возвращает прежнее поведение целиком — так и задумано: кому отсрочка мешает,
    /// тот выключает её в настройках.</summary>
    public static bool Delete(
        AppServices services, IAppHost host, IReadOnlyList<FwVersionRecord> records, string title)
    {
        if (records.Count == 0) return false;
        var first = records[0];

        foreach (var record in records)
            if (BusySubjectGuard.Blocked(services, record.DiskPath, "Удаление прошивки")) return false;

        // Та же прошивка может быть заведена под несколькими подтипами шкафов — файлы на диске при
        // этом ОДНИ. Если удаляются не все такие записи, это удаление ссылки, а не прошивки: файлы
        // остаются другим записям, и говорим об этом прямо, чтобы «безвозвратно» не пугало зря.
        var ids = records.Where(r => r.Id is not null).Select(r => r.Id!.Value).ToHashSet();
        var filesShared = records.Any(r => r.Id is int id &&
            services.Db.GetFwVersionIdsSharingFiles(id).Any(other => !ids.Contains(other)));

        var trashDays = services.Cfg.FirmwareTrashDays();
        var now = DateTime.Now;
        var hmiMention = records.Any(r => !string.IsNullOrEmpty(r.HmiPath)) ? ", включая приложенный HMI-проект" : "";

        // Текст вопроса обязан говорить правду о последствиях: именно по нему человек решает,
        // нажимать ли. Пока удаление было необратимым, здесь стояло «это НЕЛЬЗЯ отменить»; с
        // корзиной оставить ту же фразу значило бы пугать зря, а убрать её при нулевом сроке —
        // наоборот, обмануть.
        var consequences = filesShared
            ? "Файлы на диске останутся: эта же прошивка заведена ещё под другим подтипом шкафа " +
              "и лежит на диске одна на всех. Удалятся только эти записи.\n"
            : trashDays > 0
                ? $"Прошивка пропадёт из поиска и списков сразу, а файлы (папка версии{hmiMention}) " +
                  $"уедут в корзину.\nВернуть как было можно до {now.AddDays(trashDays):dd.MM.yyyy} — " +
                  "Настройки → Прошивки → Корзина. Потом сотрётся совсем.\n"
                : $"Будут удалены запись в базе и файлы на диске (папка версии{hmiMention}).\n" +
                  "Это НЕЛЬЗЯ отменить из приложения (не «Откатить» — история не остаётся).\n";

        var confirm = AppMessageBox.Show(
            (trashDays > 0 && !filesShared ? $"Удалить прошивку «{title}»?\n\n" : $"Удалить прошивку «{title}» безвозвратно?\n\n") +
            consequences + Scope(records) + "\n\n" +
            "Удаление перенесётся на другие машины при следующей синхронизации конфига (Настройки → " +
            "Сетевые диски) — включая попытку убрать файлы и там. До тех пор, пока хотя бы одна другая " +
            "машина не синхронизируется, прошивка на ней ещё будет видна.",
            "Удаление прошивки", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return false;

        var warnings = new List<string>();
        var trashPath = "";
        // Папку трогаем по одному разу на путь: у записей одной прошивки он общий, и второй заход
        // по уже убранному каталогу дал бы «папки нет» в предупреждениях на ровном месте. Поэтому
        // же в корзину уезжает ОДИН слот на всю прошивку, а не по слоту на запись.
        if (!filesShared)
        {
            var owner = records.FirstOrDefault(r => !string.IsNullOrEmpty(r.DiskPath)) ?? records[0];
            if (trashDays > 0)
            {
                var moved = FirmwareTrash.Move(owner.SyncId, owner.VersionRaw, owner.DiskPath,
                    records.Select(r => r.HmiPath).FirstOrDefault(h => !string.IsNullOrEmpty(h)) ?? "",
                    services.CurrentUserName, now, now.AddDays(trashDays));
                trashPath = moved.TrashPath;
                warnings.AddRange(moved.Warnings);
            }
            else
            {
                foreach (var folder in records.Select(r => r.DiskPath)
                             .Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (Directory.Exists(folder)) FileSystemHelpers.RmtreeSafe(folder);
                    }
                    catch (Exception ex) { warnings.Add($"Папка версии: {ex.Message}"); }
                }

                foreach (var record in records)
                {
                    try
                    {
                        // Проверка на имя версии в пути — защита от сноса общего каталога HMI: у части
                        // версий сюда записан не свой подкаталог, а папка проекта на всю линейку.
                        if (!string.IsNullOrEmpty(record.HmiPath) &&
                            record.HmiPath.Contains(record.VersionRaw, StringComparison.OrdinalIgnoreCase))
                        {
                            if (Directory.Exists(record.HmiPath)) FileSystemHelpers.RmtreeSafe(record.HmiPath);
                            else if (File.Exists(record.HmiPath)) File.Delete(record.HmiPath);
                        }
                    }
                    catch (Exception ex) { warnings.Add($"HMI-проект: {ex.Message}"); }
                }
            }
        }

        foreach (var id in ids)
        {
            if (trashDays > 0)
                services.Db.TrashFwVersion(id, now, trashDays, services.CurrentUserName, trashPath);
            else
                services.Db.TombstoneFwVersion(id);
        }
        // Удаление — такое же решение модерации, как «выпустить», и точно так же обязано доехать до
        // коллег с любой машины: узкий канал дописывает tombstone в общий конфиг, не дожидаясь
        // полного экспорта администратора.
        ConfigSyncService.RecordAndPushModeration(services, ids, services.CurrentUserName);
        host.InvalidateSearchResults();
        host.ShowStatus(
            trashDays > 0 && !filesShared
                ? $"В корзине: {title} — вернуть можно до {now.AddDays(trashDays):dd.MM.yyyy}"
                : $"Удалено: {title}",
            category: NotificationCategory.FirmwareCatalogChanged);
        if (warnings.Count > 0)
            AppMessageBox.Show("Запись удалена из базы, но не все файлы удалось убрать с диска:\n" +
                string.Join("\n", warnings), "Удаление прошивки", MessageBoxButton.OK, MessageBoxImage.Warning);
        return true;
    }

    /// <summary>Сколько записей заденет действие — строкой в сам вопрос. Для одной записи молчим:
    /// «коснётся 1 записи» это шум, а не сведения.</summary>
    internal static string Scope(IReadOnlyList<FwVersionRecord> records)
    {
        if (records.Count <= 1) return "";
        var subtypes = records.Select(r => r.SubtypeName).Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
        var where = subtypes.Count > 1 ? $" (подтипы: {string.Join(", ", subtypes)})" : "";
        return $"\n\nДействие коснётся всех записей этой прошивки — их {records.Count}{where}.";
    }

    private static void Announce(
        AppServices services, IAppHost host, IReadOnlyList<FwVersionRecord> records, string change, string status)
    {
        host.PushCatalogChange(change, records[0].Id?.ToString() ?? "", NotificationCategory.FirmwareCatalogChanged);
        host.InvalidateSearchResults();
        host.ShowStatus(status, category: NotificationCategory.FirmwareCatalogChanged);
    }
}
