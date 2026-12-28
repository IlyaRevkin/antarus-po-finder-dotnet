using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.App.Services;

namespace AntarusPoFinder.App.Views;

/// <summary>КОРЗИНА ПРОШИВОК (docs/firmware-trash.md) — то место, ради которого удаление перестало
/// быть мгновенным.
///
/// Повод — живой случай 28.12.2026: инженер-наладчик удалил рабочую версию, папка ушла с сетевого
/// диска, надгробие разъехалось по машинам за минуты, и возвращать оказалось нечего и нечем.
///
/// Здесь три кнопки, и самая важная из них — «Вернуть». Возврат нарочно не делает версию текущей:
/// за неделю в корзине могли выйти более свежие, и задача корзины — отменить удаление, а не
/// переписать историю, случившуюся после него. Обо всём, что возврат НЕ стал трогать, человеку
/// говорится прямо в итоговом сообщении: отметка «текущая», уже занятая соседкой; занятая папка;
/// вторая запись с тем же номером.</summary>
public partial class FirmwareTrashDialog : Window
{
    private readonly AppServices _services;
    private readonly IAppHost? _host;

    /// <summary>Строка списка. Отдельный класс, а не TrashedFwVersion напрямую, только ради колонки
    /// «Осталось»: считать дни в разметке нечем, а держать в доменной записи поле, зависящее от
    /// «сейчас», значит получить его протухшим при первой же задержке окна.</summary>
    private sealed class Row
    {
        public TrashedFwVersion Source { get; init; } = null!;
        public string DisplayVersion => Source.DisplayVersion;
        public string Where => Source.Where;
        public string DeletedBy => string.IsNullOrWhiteSpace(Source.DeletedBy) ? "—" : Source.DeletedBy;
        public string DeletedAt => Source.DeletedAt;
        public string DiskPath => Source.DiskPath;
        public string Left { get; init; } = "";
    }

    public FirmwareTrashDialog(AppServices services, IAppHost? host = null)
    {
        InitializeComponent();
        _services = services;
        _host = host;
        Loaded += (_, _) => Load();
    }

    private void Load()
    {
        var days = _services.Cfg.FirmwareTrashDays();
        TermText.Text = days > 0
            ? $"Срок хранения — {days} дн. Меняется в настройках, там же его можно выключить вовсе."
            : "Отсрочка выключена: удаление снова происходит сразу и насовсем. Здесь останутся только записи, " +
              "попавшие в корзину раньше.";

        var now = DateTime.Now;
        var rows = _services.Db.GetTrashedFwVersions()
            .Select(t => new Row
            {
                Source = t,
                Left = t.DaysLeft(now) switch
                {
                    0 => "сегодня",
                    1 => "1 день",
                    var d and < 5 => $"{d} дня",
                    var d => $"{d} дней",
                },
            })
            .ToList();

        TrashGrid.ItemsSource = rows;
        StatusText.Text = rows.Count == 0
            ? "Корзина пуста."
            : $"В корзине {rows.Count}.";
        UpdateButtons();
    }

    private Row? Selected => TrashGrid.SelectedItem as Row;

    private void TrashGrid_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        UpdateButtons();

    private void UpdateButtons()
    {
        var has = Selected is not null;
        RestoreBtn.IsEnabled = has;
        PurgeBtn.IsEnabled = has;
        OpenFolderBtn.IsEnabled = has && Directory.Exists(Selected!.Source.TrashPath);
    }

    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row) return;
        var item = row.Source;

        // Предупреждения ДО действия, а не после. Оба случая — не поломка, а законное состояние
        // каталога, в который версия возвращается; решать, что с этим делать, должен человек.
        var occupant = _services.Db.FindLiveOccupantOfPath(item.DiskPath, item.Id);
        if (occupant is not null)
        {
            var reply = AppMessageBox.Show(
                $"На прежнем месте этой прошивки уже лежит другая запись: {occupant.DisplayVersion}" +
                (string.IsNullOrWhiteSpace(occupant.AuthorName) ? "" : $", автор {occupant.AuthorName}") + ".\n\n" +
                "Вернуть запись можно, но файлы из корзины останутся в корзине: подменять ими чужие свежие " +
                "файлы программа не станет. В каталоге окажутся две записи с одним номером.\n\n" +
                "Вернуть всё равно?",
                "Возврат из корзины", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (reply != MessageBoxResult.Yes) return;
        }

        var files = FirmwareTrash.Restore(item.TrashPath, item.DiskPath, item.HmiPath, ItemVersionRaw(item));
        var gotMark = _services.Db.RestoreFwVersionFromTrash(item.Id, DateTime.Now);

        var notes = new List<string>();
        if (!files.FilesReturned && !string.IsNullOrEmpty(files.Reason))
            notes.Add($"Файлы остались в корзине: {files.Reason}. Папка: {item.TrashPath}");
        notes.AddRange(files.Warnings);
        if (!gotMark && _services.Db.GroupHasManualCurrent(item.Id))
            notes.Add("Отметку «текущая» не трогал: пока версия лежала в корзине, её поставили другой.");

        _host?.PushCatalogChange($"Возвращена из корзины версия {item.DisplayVersion}",
            item.Id.ToString(), NotificationCategory.FirmwareCatalogChanged);
        _host?.InvalidateSearchResults();

        // Возврат — такое же решение, как удаление, и обязан доехать до остальных машин тем же
        // узким каналом. Без этого версия вернулась бы только здесь, а у коллег осталась бы в
        // корзине до окончательного стирания — то есть пропала бы у них совсем.
        ConfigSyncService.RecordAndPushModeration(_services, new[] { item.Id }, _services.CurrentUserName);

        AppMessageBox.Show(
            $"Версия {item.DisplayVersion} вернулась в каталог." +
            (notes.Count > 0 ? "\n\n" + string.Join("\n", notes) : "") +
            "\n\nТекущей она при этом не стала: если за время в корзине вышли более свежие версии, наверху " +
            "останутся они.",
            "Возврат из корзины", MessageBoxButton.OK,
            notes.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);

        Load();
    }

    private void Purge_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row) return;
        var item = row.Source;

        var reply = AppMessageBox.Show(
            $"Стереть {item.DisplayVersion} окончательно?\n\n" +
            "Файлы из корзины будут удалены, запись закроется навсегда. Вот это уже нельзя отменить ничем.",
            "Стереть из корзины", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        try { FirmwareTrash.Purge(item.TrashPath); }
        catch (Exception ex)
        {
            AppMessageBox.Show($"Файлы убрать не удалось: {ex.Message}\n\nЗапись всё равно закрыта.",
                "Стереть из корзины", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        _services.Db.PurgeTrashedFwVersion(item.Id, DateTime.Now);
        ConfigSyncService.RecordAndPushModeration(_services, new[] { item.Id }, _services.CurrentUserName);
        Load();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row || !Directory.Exists(row.Source.TrashPath)) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{row.Source.TrashPath}\"") { UseShellExecute = true }); }
        catch (Exception ex)
        {
            AppMessageBox.Show($"Папку открыть не удалось: {ex.Message}", "Корзина прошивок",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Номер версии для файловой части. В списке корзины лежит отображаемое имя (с заявкой
    /// и шкафом у ОПЦ), а папка на диске названа сырым номером — берём его у самой записи.</summary>
    private string ItemVersionRaw(TrashedFwVersion item) =>
        _services.Db.GetFwVersionById(item.Id)?.VersionRaw ?? item.DisplayVersion;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
