using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

using AntarusPoFinder.App.Services;

namespace AntarusPoFinder.App.Views;

public partial class HistoryDialog : Window
{
    private class Row
    {
        public FwVersionRecord Record { get; init; } = null!;
        public Visibility OpcVisibility => Record.IsOpc ? Visibility.Visible : Visibility.Collapsed;
        public string OpcInfo => OpcLayout.CabinetDetails(Record.RequestNum, Record.CabinetSn) is { Length: > 0 } details
            ? $"ОПЦ · {details}" : "ОПЦ";
        public string VersionRaw => Record.VersionRaw;
        public string DateDisplay => Record.DtStr.Length == 13
            ? $"{Record.DtStr[6..8]}.{Record.DtStr[4..6]}.{Record.DtStr[0..4]} {Record.DtStr[9..11]}:{Record.DtStr[11..13]}"
            : Record.UploadDate;
        public string CtrlName => Record.CtrlName;

        /// <summary>Как файл назывался В ИСХОДНОЙ СТРУКТУРЕ, до переименования в схему библиотеки.
        /// Пусто — значит исходник не нашли или его там нет; пустая ячейка честнее слова
        /// «неизвестно», потому что это не свойство прошивки, а отсутствие данных.</summary>
        public string SourceName => Record.SourceName;

        /// <summary>Подсказка к ячейке: полный путь до исходного файла. Нужна ровно затем, чтобы по
        /// истории можно было дойти до файла, а не только прочитать его имя.</summary>
        public string SourceHint => Record.SourcePath.Length > 0
            ? Record.SourcePath
            : (Record.SourceName.Length > 0 ? Record.SourceName : "Исходное название не восстановлено");
        /// <summary>Кто загрузил версию (fw_versions.author_name). Пусто у записей, заведённых до
        /// появления столбца, — в таблице тогда пустая ячейка, а не «неизвестно»: это не состояние
        /// прошивки, а просто отсутствие данных.</summary>
        public string AuthorName => Record.AuthorName;
        /// <summary>Сколько раз версию выбирали в поиске по всем запросам вместе (Database.
        /// GetFwUsageTotal) — тот же счётчик, что на карточке результата.</summary>
        public int UsageTotal { get; init; }
        public bool IsRolledBack => FwStatus.IsHidden(Record.Status);
        /// <summary>Самая свежая живая версия — выделяется жирным в таблице.</summary>
        public bool IsCurrent { get; init; }
        public string StatusLabel { get; init; } = "";
    }

    private List<Row> _rows = new();
    private readonly AppServices _services;
    private readonly IAppHost _host;
    private readonly int _subtypeId;
    private readonly int _controllerId;

    /// <summary>Оператор правил историю (сменил контроллер / счётчик / откат) — вызывающий обновит
    /// после закрытия то, что от этого зависит (выдачу поиска). Правки применяются сразу в БД, флаг
    /// нужен только чтобы не дёргать перерисовку зря, если ничего не трогали.</summary>
    public bool Changed { get; private set; }

    /// <summary>«Активна» стояло у КАЖДОЙ не откатанной строки — то есть у всей истории сразу
    /// (реальная жалоба: «загружаю прошивку, а в истории все активные»). Что именно считать
    /// актуальным — см. FwHistoryStatus; versions приходят от новых к старым, как их отдаёт
    /// Database.GetFwVersionsHistory.</summary>
    public HistoryDialog(string cabinetTitle, List<FwVersionRecord> versions,
        AppServices services, int subtypeId, int controllerId, IAppHost host, bool isOpc = false)
    {
        InitializeComponent();
        Title = $"История версий — {cabinetTitle}";
        AddAuthorColumn();
        _services = services;
        _host = host;
        _subtypeId = subtypeId;
        _controllerId = controllerId;

        ShowLine(versions, isOpc);
        KindFilter.SelectionChanged += (_, _) => ApplyFilter(_selectedRecord?.Id);
    }

    public void ShowLine(List<FwVersionRecord> versions, bool isOpc)
    {
        KindFilter.SelectedIndex = isOpc ? 2 : 1;
        LoadRows(versions, selectVersionId: null);
    }

    /// <summary>Столбец «Автор» в истории версий. Кодом, а не разметкой, потому что столбец
    /// добавляется к уже объявленной сетке, а второй файл разметки ради одного столбца — худший
    /// размен. Вставляется ПЕРЕД «Обращений»: автор читается вместе с контроллером и датой, а
    /// счётчик и статус — это уже про судьбу версии.</summary>
    private void AddAuthorColumn()
    {
        var column = new System.Windows.Controls.DataGridTextColumn
        {
            Header = "Автор",
            Binding = new System.Windows.Data.Binding(nameof(Row.AuthorName)),
            Width = 140,
            ElementStyle = (Style)FindResource("HistoryCell"),
        };
        VersionsGrid.Columns.Insert(3, column);
    }

    /// <summary>Заполняет таблицу по списку версий: считает статусы и счётчик обращений для каждой,
    /// сохраняет выбор по id (после правки строка остаётся выделенной). versions — от новых к старым.</summary>
    private void LoadRows(List<FwVersionRecord> versions, int? selectVersionId)
    {
        var labels = FwHistoryStatus.Labels(versions);
        _rows = versions.Select((v, i) => new Row
        {
            Record = v,
            IsCurrent = labels[i] == FwHistoryStatus.Current,
            StatusLabel = labels[i],
            UsageTotal = v.Id is int id ? _services.Db.GetFwUsageTotal(id) : 0,
        }).ToList();
        ApplyFilter(selectVersionId);
    }

    private void ApplyFilter(int? selectVersionId)
    {
        var rows = KindFilter.SelectedIndex switch
        {
            1 => _rows.Where(r => !r.Record.IsOpc).ToList(),
            2 => _rows.Where(r => r.Record.IsOpc).ToList(),
            _ => _rows
        };
        VersionsGrid.ItemsSource = rows;

        var pick = selectVersionId is int want ? rows.FirstOrDefault(r => r.Record.Id == want) : null;
        VersionsGrid.SelectedItem = pick ?? rows.FirstOrDefault();
    }

    /// <summary>Перечитывает историю той же пары подтип/контроллер из БД — после правки, меняющей
    /// набор/атрибуты версий (счётчик, откат). Версия, у которой сменили контроллер, из этой пары
    /// уходит: показываем ту же историю без неё, ничего не выдумывая.</summary>
    private void Reload(int? selectVersionId)
    {
        var versions = _services.Db.GetFwVersionsHistory(_subtypeId, _controllerId);
        LoadRows(versions, selectVersionId);
    }

    /// <summary>Путь выбранной строки (диск в приоритете, иначе локальный) — открывается кликом
    /// по ссылке «Путь» под описанием и двойным кликом по строке.</summary>
    private string _selectedPath = "";

    /// <summary>Выбранная запись — нужна кнопкам «Скачать на этот ПК»/«Закрепить локально».</summary>
    private FwVersionRecord? _selectedRecord;

    private void VersionsGrid_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (VersionsGrid.SelectedItem is not Row row)
        {
            DetailText.Text = "";
            _selectedPath = "";
            _selectedRecord = null;
            PathPanel.Visibility = Visibility.Collapsed;
            RefreshLocalState();
            RefreshEditState();
            return;
        }
        var r = row.Record;
        _selectedRecord = r;
        var blocks = new List<string>();
        if (!string.IsNullOrEmpty(r.Description)) blocks.Add($"Описание:\n{r.Description}");
        if (!string.IsNullOrEmpty(r.Changelog) && r.Changelog != r.Description) blocks.Add($"Изменения:\n{r.Changelog}");
        DetailText.Text = string.Join("\n\n", blocks);

        _selectedPath = string.IsNullOrEmpty(r.DiskPath) ? r.LocalPath : FirmwarePathLocalizer.Localize(r.DiskPath, _services.Cfg.RootPath());
        if (string.IsNullOrEmpty(_selectedPath))
        {
            PathPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            PathRun.Text = _selectedPath;
            PathPanel.Visibility = Visibility.Visible;
        }
        RefreshLocalState();
        RefreshEditState();
    }

    // ── Правка выбранной версии: контроллер / счётчик / откат ─────────────────

    /// <summary>Кнопки правки доступны, только когда версия выбрана; подпись «Откатить» меняется на
    /// «Вернуть в активные» для уже откатанной, чтобы одна кнопка работала в обе стороны.</summary>
    private void RefreshEditState()
    {
        var has = _selectedRecord is not null;
        ChangeCtrlBtn.IsEnabled = has;
        EditUsageBtn.IsEnabled = has;
        RollbackBtn.IsEnabled = has;
        RollbackBtn.Content = FwStatus.IsRolledBack(_selectedRecord?.Status) ? "Вернуть в активные" : "Откатить";
        // Выключение доступно у любой НЕ откатанной версии: откатанную сначала возвращают в активные,
        // иначе две разные отметки «не выдаётся» накладывались бы друг на друга и снимать их пришлось
        // бы вслепую в нужном порядке.
        DisableBtn.Visibility = Visibility.Visible;
        DisableBtn.IsEnabled = has && !FwStatus.IsRolledBack(_selectedRecord?.Status);
        DisableBtn.Content = FwStatus.IsDisabled(_selectedRecord?.Status) ? "Включить" : "Выключить";
        // Удаление версии — единственная кнопка этого окна, которую НЕ видно рядовому пользователю
        // (просьба Павлова Н. от 30.12.2026 «надо будет спрятать кнопку» — после того как коллега
        // удалил рабочую версию ПЖ 2.0). Остальное здесь обратимо: «Выключить» и «Откатить» просто
        // меняют состояние и оставляют версию в истории, а удаление убирает запись у всех машин
        // разом. Именно ради этих двух кнопок история открывается чаще всего — закрыв удаление, мы
        // не отнимаем у наладчика ничего из того, зачем он сюда заходит.
        //
        // Вторая кнопка удаления, в Настройках → Прошивки, закрыта и так: вся вкладка видна только
        // администраторам.
        var canDelete = Core.Services.AppSessions.IsAdmin(_services.Cfg.CurrentRole());
        DeleteBtn.Visibility = canDelete ? Visibility.Visible : Visibility.Collapsed;
        DeleteBtn.IsEnabled = has && canDelete;
    }

    /// <summary>Удалить версию из каталога совсем (в отличие от «Откатить», который лишь помечает её
    /// заменённой и оставляет в истории). Запись помечается тумбстоуном, исчезает из всех списков и
    /// поиска на этом ПК и переносит удаление на другие ПК при синхронизации, а не воскресает при
    /// следующем экспорте. Файлы на диске не трогаем — как и «Откатить»/«Сменить контроллер».
    ///
    /// Второй путь удаления обязан вести в ту же корзину, что и первый (docs/firmware-trash.md).
    /// Иначе получилась бы дыра ровно там, где её меньше всего ждут: «удалил не ту версию из истории
    /// — вернуть нечем», при том что из Настроек та же ошибка отменяется в два щелчка. Файлы здесь и
    /// так остаются на месте, поэтому в корзину уходит только запись, а возврат сводится к снятию
    /// отметки.</summary>
    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedRecord is not { Id: int id } r) return;

        // Пока в папку версии пишет долгая операция (сборка LFS, заливка), менять каталог
        // нельзя: на диске остался бы файл, которому в базе больше ничего не отвечает.
        if (BusySubjectGuard.Blocked(_services, r.DiskPath, "Удалить версию")) return;

        var trashDays = _services.Cfg.FirmwareTrashDays();
        var now = DateTime.Now;
        var reply = AppMessageBox.Show(
            $"Удалить версию {r.DisplayVersion} из каталога?\n\n" +
            "Запись исчезнет из истории и поиска на этом компьютере, а при синхронизации — и на других.\n" +
            "Файлы прошивки на диске останутся на месте — при необходимости удалите папку версии вручную.\n\n" +
            (trashDays > 0
                ? $"Вернуть запись можно до {now.AddDays(trashDays):dd.MM.yyyy} — Настройки → Прошивки → Корзина."
                : "Отменить удаление нельзя."),
            "Удалить версию", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        if (trashDays > 0) _services.Db.TrashFwVersion(id, now, trashDays, _services.CurrentUserName, "");
        else _services.Db.TombstoneFwVersion(id);
        // Решение модерации (удаление) уезжает узким каналом с любой машины — см.
        // ConfigSyncService.PushFirmwareAndModerationOnly.
        ConfigSyncService.RecordAndPushModeration(_services, id, _services.CurrentUserName);
        Changed = true;
        _host.InvalidateSearchResults();
        // Версия удалена — показываем ту же историю без неё, выбор сбросится на первую оставшуюся.
        Reload(selectVersionId: null);
        _host.ShowStatus($"Версия {r.DisplayVersion} удалена из каталога",
            category: NotificationCategory.FirmwareCatalogChanged);
    }

    private void ChangeController_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedRecord is not { Id: int id } r) return;

        var models = _services.Db.GetAllControllerModels().Where(c => c.Id is not null).ToList();
        var options = models.Select(c => new PickOptionDialog.Option(c.Id!.Value, c.Name)).ToList();
        if (options.Count == 0) return;

        var picked = PickOptionDialog.Pick(this, "Сменить контроллер",
            $"Контроллер для версии {r.DisplayVersion}:", options, r.ControllerId);
        if (picked is not int newCtrl || newCtrl == r.ControllerId) return;

        // Папка версии на диске ПЕРЕЕЗЖАЕТ вместе с записью (см.
        // HierarchyService.ReassignFwVersionToController): имя контроллера входит в путь, и правка
        // одной лишь записи оставляла бы осиротевшую папку, которую ближайший досмотр диска заводил
        // отдельной записью-фантомом — она тут же попадала в очередь модерации.
        var confirm = AppMessageBox.Show(
            $"Перенести версию {r.DisplayVersion} на другой контроллер?\n\n" +
            "Вместе с записью переедет и папка версии на диске (а также приложенная к этой версии " +
            "папка HMI, если она есть). Общие документы контроллера — Карта ВВ, Инструкция, Карта " +
            "modbus — останутся на месте: на них могут ссылаться другие версии.",
            "Сменить контроллер", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        // Имена читаем ДО переноса: после него GetFwVersionNames вернёт уже новый контроллер.
        var before = _services.Db.GetFwVersionNames(id);
        var oldCtrlId = r.ControllerId;
        var oldCtrlName = before?.ControllerName
                          ?? models.FirstOrDefault(c => c.Id == oldCtrlId)?.Name ?? "";
        var newCtrlName = models.FirstOrDefault(c => c.Id == newCtrl)?.Name ?? "";
        var subtypeSyncId = _services.Db.GetSubtypeSyncId(r.SubtypeId);

        var res = _services.Hierarchy.ReassignFwVersionToController(_services.Cfg.RootPath(), id, newCtrl);
        if (!res.Ok)
        {
            AppMessageBox.Show(
                res.Errors.Count > 0
                    ? "Перенос не выполнен:\n" + string.Join("\n", res.Errors)
                    : "Перенос не выполнен: версия не найдена или контроллер уже такой.",
                "Сменить контроллер", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Журнал переноса — чтобы у коллег это выглядело ПЕРЕНОСОМ (запись + папка), а не «удалили и
        // завели заново»: контроллер входит в натуральный ключ синхронизации, см.
        // ConfigSyncService.ReplayCtrlReassigns.
        _services.Db.RecordCtrlReassign(new ExportedCtrlReassign
        {
            SubtypeSyncId = subtypeSyncId,
            SubtypeName = before?.SubtypeName ?? r.SubtypeName,
            GroupName = before?.GroupName ?? r.GroupName,
            OldControllerSyncId = _services.Db.GetControllerSyncId(oldCtrlId),
            OldControllerName = oldCtrlName,
            NewControllerSyncId = _services.Db.GetControllerSyncId(newCtrl),
            NewControllerName = newCtrlName,
            VersionRaw = r.VersionRaw,
            Ts = Database.NowIsoPreciseTs(),
            Author = _services.CurrentUserName,
        });
        // Своё же событие проигрывать себе не надо — двигаем watermark сразу, как делает call-site
        // переписывания hw в SettingsView.
        _services.Cfg.SetCtrlReassignAppliedAt(Database.NowIsoPreciseTs());

        Changed = true;
        _host.InvalidateSearchResults();
        // Версия уехала на другой контроллер — в истории этой пары её больше нет.
        Reload(selectVersionId: null);
        _host.PushCatalogChange($"Версия {r.DisplayVersion} перенесена на контроллер {newCtrlName}",
            category: NotificationCategory.FirmwareCatalogChanged);
        if (res.Errors.Count > 0)
            AppMessageBox.Show("Версия перенесена, но не всё удалось перенести на диске:\n" + string.Join("\n", res.Errors),
                "Сменить контроллер", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void EditUsage_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedRecord is not { Id: int id } r) return;

        var current = _services.Db.GetLocalFwUsageTotal(id);
        var input = TextPromptDialog.Prompt(this, "Кол-во обращений",
            $"Сколько раз выбирали версию {r.DisplayVersion} (вклад этого компьютера):", current.ToString());
        if (input is null) return;

        if (!int.TryParse(input.Trim(), out var n) || n < 0)
        {
            AppMessageBox.Show("Введите целое число не меньше нуля.", "Кол-во обращений",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _services.Db.SetLocalFwUsageVersionTotal(id, n);
        Changed = true;
        Reload(selectVersionId: id);
    }

    /// <summary>Выключить версию / включить обратно — см. Core/Services/FwStatus.cs о том, чем это
    /// отличается от отката. Состояние уезжает коллегам тем же узким каналом модерации, что и откат:
    /// синхронизация статуса идёт по времени правки (status_changed_at), поэтому и включение обратно
    /// доезжает и не отменяется устаревшим снимком соседней машины.</summary>
    private void DisableToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedRecord is not { Id: int id } r) return;
        if (FwStatus.IsRolledBack(r.Status)) return;

        if (FwStatus.IsDisabled(r.Status))
        {
            if (!_services.Db.EnableFwVersion(id)) return;
            ConfigSyncService.RecordAndPushModeration(_services, id, _services.CurrentUserName);
            Changed = true;
            _host.InvalidateSearchResults();
            Reload(selectVersionId: id);
            _host.ShowStatus($"Версия {r.DisplayVersion} включена", category: NotificationCategory.FirmwareCatalogChanged);
            return;
        }

        var reply = AppMessageBox.Show(
            $"Выключить версию {r.DisplayVersion}?\n\n" +
            "Она перестанет показываться в поиске и выдаче, но останется в истории.\n" +
            "Номер версии остаётся занятым, файлы на диске не трогаются — в отличие от отката.\n" +
            "Включить обратно можно этой же кнопкой.",
            "Выключение версии", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        if (!_services.Db.DisableFwVersion(id)) return;
        ConfigSyncService.RecordAndPushModeration(_services, id, _services.CurrentUserName);
        Changed = true;
        _host.InvalidateSearchResults();
        Reload(selectVersionId: id);
        _host.ShowStatus($"Версия {r.DisplayVersion} выключена", category: NotificationCategory.FirmwareCatalogChanged);
    }

    private void RollbackToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedRecord is not { Id: int id } r) return;

        if (r.Status == "rolled_back")
        {
            var back = AppMessageBox.Show(
                $"Вернуть версию {r.DisplayVersion} в активные?\n\n" +
                "Статус в базе снова станет обычным. Папку на диске, переименованную при откате " +
                "(«_ОТКАТАНО»), при необходимости переименуйте обратно вручную.",
                "Вернуть в активные", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (back != MessageBoxResult.Yes) return;

            if (_services.Db.UnrollbackFwVersion(id))
            {
                Changed = true;
                _host.InvalidateSearchResults();
                Reload(selectVersionId: id);
                _host.ShowStatus($"Версия {r.DisplayVersion} возвращена в активные",
                    category: NotificationCategory.FirmwareCatalogChanged);
            }
            return;
        }

        // Пока в папку версии пишет долгая операция (сборка LFS, заливка), менять каталог
        // нельзя: на диске остался бы файл, которому в базе больше ничего не отвечает.
        if (BusySubjectGuard.Blocked(_services, r.DiskPath, "Откат версии")) return;

        var reply = AppMessageBox.Show(
            $"Откатить версию {r.DisplayVersion}?\n\n" +
            "Запись в базе будет помечена как откатанная.\nСледующая загрузка получит тот же SW-номер заново.\n" +
            "Файлы на диске останутся нетронутыми (папка получит пометку «_ОТКАТАНО»).",
            "Откат версии", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (reply != MessageBoxResult.Yes) return;

        if (_services.Db.RollbackFwVersion(id))
        {
            // Откат — тоже решение модерации и тоже «только вперёд» (active → rolled_back), поэтому
            // едет тем же узким каналом. Обратное действие («Вернуть в активные») выше НЕ едет: это
            // движение назад, которого монотонная синхронизация статуса не выражает ни здесь, ни в
            // обычном дифе fw_versions (см. Database.ApplyModerationDecisions).
            ConfigSyncService.RecordAndPushModeration(_services, id, _services.CurrentUserName);
            Changed = true;
            _host.InvalidateSearchResults();
            Reload(selectVersionId: id);
            _host.ShowStatus($"Версия {r.DisplayVersion} откатана",
                category: NotificationCategory.FirmwareCatalogChanged);
        }
    }

    // ── Локальная копия версии (#12): скачать / закрепить ─────────────────────

    /// <summary>Имя прошивки для локального кэша — ровно то же, что строит поиск при скачивании
    /// (SearchService.ToHierarchyResult), иначе метка .keep и папка версии разъехались бы с тем, куда
    /// кладёт файлы обычная синхронизация.</summary>
    private static string LocalName(FwVersionRecord r) => SearchService.ToHierarchyResult(r).Name;

    /// <summary>Пересчитать доступность и подписи кнопок по состоянию выбранной версии: есть ли она
    /// локально, закреплена ли, доступна ли на диске (только тогда её есть откуда скачать).</summary>
    private void RefreshLocalState()
    {
        var r = _selectedRecord;
        if (r is null)
        {
            LocalStatus.Text = "";
            DownloadBtn.IsEnabled = false;
            PinBtn.IsEnabled = false;
            PinBtn.Content = "Закрепить локально";
            return;
        }

        var name = LocalName(r);
        var isLocal = LocalFirmwareCache.HasVersion(name, r.VersionRaw);
        var isKept = LocalFirmwareCache.IsKept(name, r.VersionRaw);
        // Путь мог быть сохранён на другой машине (её форма шары) — приводим к нашей, иначе кнопка
        // «Скачать» была бы вечно недоступна для чужих прошивок. См. FirmwarePathLocalizer.
        var localDiskPath = FirmwarePathLocalizer.Localize(r.DiskPath, _services.Cfg.RootPath());
        var diskAvailable = !string.IsNullOrEmpty(localDiskPath) && Directory.Exists(localDiskPath);

        LocalStatus.Text = isLocal
            ? (isKept ? "На этом ПК: да · закреплено" : "На этом ПК: да")
            : "На этом ПК: нет";

        // Скачать можно, только когда версия реально лежит на диске (удалённую скачивать неоткуда).
        DownloadBtn.IsEnabled = diskAvailable;
        // Открепить можно всегда, пока метка есть; закрепить — если версия уже локально или её можно
        // сейчас дотянуть с диска.
        PinBtn.Content = isKept ? "Открепить локально" : "Закрепить локально";
        PinBtn.IsEnabled = isKept || isLocal || diskAvailable;
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedRecord is not { } r) return;
        await DownloadAsync(r, pin: false);
    }

    private async void Pin_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedRecord is not { } r) return;
        var name = LocalName(r);
        if (LocalFirmwareCache.IsKept(name, r.VersionRaw))
        {
            // Открепить — метку убираем сразу, файлы не трогаем (ближайшая авто-синхронизация решит,
            // оставлять ли версию как неактуальную).
            LocalFirmwareCache.SetKept(name, r.VersionRaw, false);
            RefreshLocalState();
            return;
        }
        // Закрепить: если версии ещё нет локально — сперва скачиваем её с диска, затем ставим метку.
        await DownloadAsync(r, pin: true);
    }

    /// <summary>Копирует версию с диска в локальный кэш (cleanup:false — не сносит уже лежащую под
    /// рукой текущую версию), при pin ещё и закрепляет её. Долгий сетевой обход — на фоне, кнопки на
    /// это время заблокированы.</summary>
    private async Task DownloadAsync(FwVersionRecord r, bool pin)
    {
        var name = LocalName(r);
        var localDiskPath = FirmwarePathLocalizer.Localize(r.DiskPath, _services.Cfg.RootPath());
        var diskAvailable = !string.IsNullOrEmpty(localDiskPath) && Directory.Exists(localDiskPath);
        var alreadyLocal = LocalFirmwareCache.HasVersion(name, r.VersionRaw);

        if (!diskAvailable && !alreadyLocal)
        {
            AppMessageBox.Show("Этой версии нет на сетевом диске — скачивать неоткуда.",
                "История", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Окно истории больше не модальное — читаем диск, пока по нему может идти перестройка.
        if (diskAvailable && _services.Operations.WholeDiskBusyReason() is { } busyReason)
        {
            AppMessageBox.Show(busyReason, "История", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        DownloadBtn.IsEnabled = false;
        PinBtn.IsEnabled = false;
        LocalStatus.Text = pin ? "Закрепление…" : "Скачивание…";
        try
        {
            if (diskAvailable)
            {
                var result = SearchService.ToHierarchyResult(r, localRoot: _services.Cfg.RootPath());
                // Ход — вниз главного окна: окно истории можно отодвинуть, а сотни мегабайт с шары
                // не должны выглядеть как «программа ничего не делает».
                using (_host.BeginBusy($"Скачивание версии: {r.DisplayVersion}"))
                    await Task.Run(() => FirmwareSync.CopyToLocal(result));
            }
            if (pin) LocalFirmwareCache.SetKept(name, r.VersionRaw, true);
        }
        catch (Exception ex)
        {
            // И сообщением, и уведомлением: окно немодальное, за ним могли уже не следить.
            _host.ShowStatus($"\u26a0 Не удалось скачать версию {r.DisplayVersion}: {ex.Message}",
                12000, NotificationCategory.FirmwareCatalogChanged);
            AppMessageBox.Show($"Не удалось скачать версию на этот компьютер:{Environment.NewLine}{ex.Message}",
                "История", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            RefreshLocalState();
        }
    }

    private void PathLink_Click(object sender, RoutedEventArgs e) => OpenFolder(_selectedPath);

    private void OpenFolder(string path)
    {
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            AppMessageBox.Show($"Папка не существует:\n{path}", "История", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private void VersionsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!DataGridClickGuard.IsOverDataRow(e)) return;
        if (VersionsGrid.SelectedItem is not Row row) return;
        OpenFolder(!string.IsNullOrEmpty(row.Record.DiskPath) ? FirmwarePathLocalizer.Localize(row.Record.DiskPath, _services.Cfg.RootPath()) : row.Record.LocalPath);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
