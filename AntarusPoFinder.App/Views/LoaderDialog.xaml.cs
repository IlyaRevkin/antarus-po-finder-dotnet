using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Threading;
using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

/// <summary>Интерактивная загрузка проекта в ПЛК и отдельная сборка .psl → .lfs через Segnetics
/// Loader Automation. Searcher хранит только UI операции и локальную копию исходника; подключение к
/// ПЛК, сборку PSL и загрузку выполняет production-пайплайн Loader.
///
/// Окно КОМПАКТНОЕ и запускается САМО. Раньше оператор, нажав на карточке «Загрузить в ПЛК»,
/// попадал в окно 760×610 с пятью кнопками внизу и обязан был нажать вторую кнопку «Загрузить» —
/// притом что файл уже выбран карточкой и выбирать было нечего. Теперь работа стартует при
/// открытии, всё необязательное (сменить файл, подготовка ПЛК, журнал) убрано под «Дополнительно» и
/// «Подробности», а внизу максимум две кнопки: «Свернуть» и «Остановить» во время работы, «Закрыть»
/// после.
///
/// Недоступность Automation проверяется ДО открытия окна (см. <see cref="EnsureAvailable"/>):
/// пустое окно с красным баннером и неработающей кнопкой оператору ничего не объясняло.
///
/// ⚠️ Окно НЕ модальное (жалоба владельца: «когда идёт загрузка LFS или форматирование, окно
/// блокирует работу основного окна — не хочу чтобы так было»). Заливка идёт минутами, и всё это
/// время наладчик был отрезан от поиска, карточек и подготовки следующей версии. Что из этого
/// следует:
///
/// • Ход операции дублируется ВНИЗ главного окна (<see cref="IAppHost.BeginBusy"/>) — свернув окно,
///   человек всё равно видит, что программа занята и чем.
/// • Итог уходит уведомлением с категорией (колокольчик хранит историю), потому что окна перед
///   глазами может уже не быть. Провал вдобавок разворачивает окно и поднимает его — ошибку нельзя
///   потерять из-за выключенной категории уведомлений.
/// • Защиту «второй раз не запустишь», которую раньше давала сама модальность, теперь держит
///   <see cref="LongOperationRegistry"/>: Segnetics Loader на машине один, и вторая операция
///   получает внятный отказ вместо гонки за один USB.
/// • Крестик во время работы СВОРАЧИВАЕТ окно, а не отменяет операцию: закрытое окно раньше молча
///   рвало заливку, а при немодальном окне промахнуться по крестику стало гораздо проще.</summary>
public partial class LoaderDialog : Window
{
    private readonly ConfigService _cfg;
    private readonly IFirmwareLoaderBackend _backend;
    private readonly bool _isBuild;
    private readonly Stopwatch _operationStopwatch = new();
    private readonly DispatcherTimer _operationElapsedTimer;

    /// <summary>Оболочка: индикатор внизу главного окна и уведомления. null в тестах/отладке —
    /// тогда окно работает как раньше, просто без дублирования хода наружу.</summary>
    private readonly IAppHost? _host;

    /// <summary>Реестр долгих операций: пока право не отпущено, вторую загрузку не пустят.</summary>
    private readonly LongOperationRegistry? _registry;

    /// <summary>Что сообщить вызывающему по итогу. Раньше вызывающий просто читал Succeeded после
    /// ShowDialog(); немодальное окно возвращается из метода сразу, поэтому итог — обратным вызовом.</summary>
    private readonly Action<bool>? _onFinished;

    private LoaderJob _job;
    private CancellationTokenSource? _cts;
    private LoaderWorkspace? _workspace;
    private readonly List<string> _logLines = new();
    private int _attemptLogStart;
    private string? _lastLogMessage;
    private LoaderLogLevel _lastLogLevel;
    private DateTime _lastLogAtUtc;
    private bool _running;
    private bool _everStarted;
    private ILongOperationLease? _lease;
    private IBusyScope? _busy;

    /// <summary>Как подключение выглядело на старте ЭТОЙ заливки: что выбрано у нас и что стояло
    /// у Loader. Уезжает в журнал заливки отдельным полем — по нему видно расхождение, которое из
    /// текста ошибки не вычитывается.</summary>
    private LoaderConnectionState? _connectionState;
    private LoaderConnectionApplyResult? _initialConnectionSettings;
    private EthernetConnectionProfile? _ethernetProfile;
    private readonly List<LoaderSettingsSnapshot> _connectionSettings = new();

    /// <summary>Текущий запуск форматирует проект и обновляет ядро ПЛК — от этого зависит, безопасно
    /// ли его обрывать (см. LongOperationRules.SafeToCancel).</summary>
    private bool _formatsController;

    /// <summary>Оператор нажал «Остановить». Нужно, чтобы отличить остановку от провала в итоге:
    /// пайплайн Loader на отмену отвечает обычным неуспехом, без OperationCanceledException.</summary>
    private bool _cancelRequested;

    /// <summary>Вид операции для реестра и правил отмены.</summary>
    private LongOperationKind Kind => _isBuild ? LongOperationKind.LfsBuild : LongOperationKind.PlcDeploy;

    /// <summary>Как операция называется человеку — в индикаторе, в уведомлении, в чужом отказе
    /// («Segnetics Loader уже занят: …»).</summary>
    private string OperationTitle =>
        (_isBuild ? "Сборка LFS: " : "Загрузка в ПЛК: ") + _job.DisplayVersion;

    /// <summary>Папка версии, в которую операция пишет. Пока она занята, версию нельзя откатить,
    /// удалить или перезалить (см. LongOperationRules.SubjectBusyReason).</summary>
    private string SubjectKey => SubjectKeyFor(_job);

    private static readonly TimeSpan WorkspaceRetention = TimeSpan.FromDays(7);
    private static readonly TimeSpan ImmediateDuplicateWindow = TimeSpan.FromSeconds(1);

    /// <summary>Операция завершилась успехом. Для сборки это значит, что .lfs уже лежит в папке
    /// версии (см. <see cref="PublishedLfs"/>) — вызывающий код может обновить свою выдачу.</summary>
    public bool Succeeded { get; private set; }

    /// <summary>Пути, по которым реально сохранён собранный .lfs.</summary>
    public IReadOnlyList<string> PublishedLfs { get; private set; } = Array.Empty<string>();

    /// <summary>Ответ на вопрос «форматировать ли ПЛК», заданный ДО открытия этого окна (см.
    /// <see cref="PlcPreparationDialog"/>). null — вопрос не задавали (сборка LFS).</summary>
    private readonly PlcPreparationAnswer? _preparation;

    /// <summary>Окно открыто только ради снимка (см. UiSnapshotService): операция не запускается.
    /// Нужно потому, что стилизацию полосы иначе не проверить ничем — на страницах её нет, а на
    /// живой заливке её видит только наладчик у шкафа.</summary>
    private readonly bool _snapshotOnly;

    public LoaderDialog(
        ConfigService cfg,
        LoaderJob job,
        PlcPreparationAnswer? preparation = null,
        IAppHost? host = null,
        LongOperationRegistry? registry = null,
        ILongOperationLease? lease = null,
        Action<bool>? onFinished = null,
        bool snapshotOnly = false)
    {
        _snapshotOnly = snapshotOnly;
        InitializeComponent();
        _cfg = cfg;
        _job = job;
        _preparation = preparation;
        _host = host;
        _registry = registry;
        _lease = lease;
        _onFinished = onFinished;
        _isBuild = job.Operation == LoaderOperation.Build;
        _backend = FirmwareLoaderFactory.Create(cfg.LoaderExePath());
        ApplyEquipmentMotif();

        _operationElapsedTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _operationElapsedTimer.Tick += (_, _) => UpdateOperationElapsedText();

        var version = string.IsNullOrEmpty(_backend.DisplayVersion) ? "" : $" v{_backend.DisplayVersion}";
        Title = _isBuild ? $"Сборка LFS через Segnetics Loader{version}" : $"Загрузка через Segnetics Loader{version}";
        HeaderLabel.Text = _isBuild
            ? $"Сборка LFS из PSL: {job.DisplayVersion}"
            : $"Загрузка в ПЛК: {job.DisplayVersion}";

        // Галочка теперь ПОКАЗЫВАЕТ уже принятое решение (и позволяет передумать перед повтором), а
        // не принимает его молча за наладчика: вопрос задан отдельным окном до открытия этого.
        PrepareControllerCheck.IsChecked = _preparation is { } answer
            ? PlcPreparation.FormatFor(answer)
            : cfg.LoaderFormatAndUpdateDefault();
        // Подготовка ПЛК относится только к заливке: сборка к контроллеру не подключается вообще.
        if (_isBuild) PrepareControllerCheck.Visibility = Visibility.Collapsed;

        AdvancedExpander.Expanded += (_, _) => AdvancedArrow.Text = "▾";
        AdvancedExpander.Collapsed += (_, _) => AdvancedArrow.Text = "▸";
        DetailsExpander.Expanded += (_, _) => { DetailsArrow.Text = "▾"; ScrollLogToEnd(); };
        DetailsExpander.Collapsed += (_, _) => DetailsArrow.Text = "▸";

        RefreshSourceLabels();
        RefreshPreparationLabel();
        SetRunning(false);

        if (!_backend.IsAvailable)
        {
            ShowUnavailable();
            return;
        }

        if (_preparation is { } chosen) AppendLog(PlcPreparation.LogLine(chosen));

        // КАКОЙ ФАЙЛ УХОДИТ В ПЛК — первой строкой журнала. Причину окирпичивания SMH5 искали
        // дважды и дважды не там, потому что по журналу нельзя было сказать даже этого: виден был
        // только результат. Вместе со строкой «План загрузки» (её присылает сам Loader, см.
        // SegneticsLoaderBackend.DescribePlan) этого достаточно, чтобы сравнить заливку из Finder с
        // ручной, не гадая.
        if (!string.IsNullOrWhiteSpace(job.SourcePath))
            AppendLog(AntarusPoFinder.Core.Loader.DeployArtifact.LogLine(job.SourcePath));

        // Взяли не тот Loader, что прописан в настройках (или настройки нет вовсе) — наладчик обязан
        // видеть, чем именно грузит. Раньше это была ошибка «Loader не найден»; теперь — строка в
        // журнале и рабочая загрузка встроенной копией.
        if (SegneticsLoaderResolver.Resolve(cfg.LoaderExePath()) is { } resolvedExe &&
            SegneticsLoaderResolver.UsesFallback(cfg.LoaderExePath(), resolvedExe))
            AppendLog($"Указанный в настройках Loader недоступен — работаем встроенным: {resolvedExe}",
                LoaderLogLevel.Warning);

        AppendLog(_isBuild
            ? "Исходник будет скопирован в локальную рабочую область; на диск уедет только готовый LFS."
            : "Файл будет скопирован в локальную рабочую область перед запуском Loader.");

        // Старт сразу после первой отрисовки: оператор видит окно с прогрессом, а не пустую форму,
        // которую надо «завести» второй кнопкой.
        // В режиме снимка окно только ПОКАЗЫВАЕТСЯ: лезть в Segnetics Loader ради картинки нельзя.
        if (!_snapshotOnly)
            Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => _ = RunAsync()));

        Task.Run(() =>
        {
            try { LoaderWorkspace.CleanupOlderThan(ConfigService.LocalLoader, WorkspaceRetention); }
            catch (Exception)
            {
                // Уборка старых рабочих областей — обслуживание, а не часть загрузки в ПЛК: файл мог
                // быть занят предыдущим запуском Loader. Сообщать оператору не о чем, а прервать
                // из-за этого саму загрузку тем более нельзя — уберём при следующем открытии окна.
            }
        });
    }

    /// <summary>Проверка доступности Automation ОДНИМ местом на всех вызывающих: причина
    /// показывается до открытия окна, обычным сообщением, а не красным баннером внутри окна, из
    /// которого всё равно ничего не запустить.</summary>
    public static bool EnsureAvailable(Window? owner, ConfigService cfg)
    {
        var backend = FirmwareLoaderFactory.Create(cfg.LoaderExePath());
        if (backend.IsAvailable) return true;
        AppMessageBox.Show(
            backend.UnavailableReason ?? "Segnetics Loader Automation недоступен.",
            "Segnetics Loader", MessageBoxButton.OK, MessageBoxImage.Error);
        return false;
    }

    /// <summary>Папка версии, которую займёт задание. Сетевая папка — главная: именно в неё уезжает
    /// собранный .lfs, и именно её нельзя трогать, пока операция идёт. Её может не быть (сборка из
    /// произвольного файла) — тогда берём папку самого исходника, чтобы ключ всё равно был не пустым
    /// и двойной запуск по тому же файлу отсекался.</summary>
    private static string SubjectKeyFor(LoaderJob job)
    {
        if (!string.IsNullOrWhiteSpace(job.NetworkFolder)) return LongOperationSubject.Folder(job.NetworkFolder);
        var source = job.SourcePath ?? "";
        if (source.Length == 0) return LongOperationSubject.None;
        try { return LongOperationSubject.Folder(Path.GetDirectoryName(source)); }
        catch (Exception) { return LongOperationSubject.None; }
    }

    /// <summary>Загрузка в ПЛК с карточки версии. Возвращается СРАЗУ: окно немодальное, работа идёт
    /// сама, итог приходит уведомлением и (если попросили) в <paramref name="onFinished"/>.
    /// Результат метода — «запустилось ли», а не «получилось ли».</summary>
    public static bool StartDeploy(
        Window? owner, ConfigService cfg, LoaderJob job,
        IAppHost? host = null, LongOperationRegistry? registry = null, Action<bool>? onFinished = null) =>
        Start(owner, cfg, job with { Operation = LoaderOperation.Deploy }, host, registry, onFinished);

    /// <summary>Сборка .lfs из .psl без подключения к ПЛК (модерация, догрузка после выкладки).</summary>
    public static bool StartBuild(
        Window? owner, ConfigService cfg, LoaderJob job,
        IAppHost? host = null, LongOperationRegistry? registry = null, Action<bool>? onFinished = null) =>
        Start(owner, cfg, job with { Operation = LoaderOperation.Build }, host, registry, onFinished);

    private static bool Start(
        Window? owner, ConfigService cfg, LoaderJob job,
        IAppHost? host, LongOperationRegistry? registry, Action<bool>? onFinished)
    {
        if (job.Operation == LoaderOperation.Deploy && !Services.FirmwareSandboxGuard.CanDeployToPlc(Services.FirmwareSandboxGuard.Active))
        {
            AppMessageBox.Show("Загрузка в ПЛК из тестовой копии отключена: состояние версии может устареть после создания снимка.", "Тестовая копия", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (!EnsureAvailable(owner, cfg)) return false;

        // Право на операцию берём ДО всех вопросов: спрашивать про форматирование, чтобы потом
        // сказать «Loader занят», — издевательство. Отказ показывается обычным сообщением, а не
        // молча гасит кнопку: человек должен понять, почему ничего не произошло.
        var kind = job.Operation == LoaderOperation.Build
            ? LongOperationKind.LfsBuild
            : LongOperationKind.PlcDeploy;
        var title = (job.Operation == LoaderOperation.Build ? "Сборка LFS: " : "Загрузка в ПЛК: ") + job.DisplayVersion;
        ILongOperationLease? lease = null;
        if (registry is not null &&
            !registry.TryBegin(kind, SubjectKeyFor(job), title, out lease, out var refusal))
        {
            AppMessageBox.Show(refusal, LongOperationRules.Caption(kind),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        // Общая точка для обычной и компактной карточек. Отмена не запускает Loader.
        if (!EthernetProfileSelection.BeforeStart(cfg, job.Operation,
                last => EthernetProfileDialog.Ask(owner, cfg, last), out var ethernetProfile))
        {
            lease?.Dispose();
            return false;
        }

        // ПЕРЕНОС ВЫБОРА ПОДКЛЮЧЕНИЯ — ДО вопроса про форматирование, а не внутри заливки.
        //
        // Раньше он делался в PrepareConnectionAsync, то есть уже после того, как окно подготовки
        // успело прочитать настройки Loader и написать по ним своё предупреждение. Получалось
        // ровно то, на что жаловался наладчик 19.11.2026: в карточке USB, а окно в ту же секунду
        // пишет «Loader настроен на Ethernet». Теперь выбор доезжает первым, и вопрос задаётся уже
        // по действительному состоянию — а если перенести не удалось, об этом прямо сказано.
        // Сборка LFS не подключается к ПЛК и не должна менять его настройки.
        var initialConnection = job.Operation == LoaderOperation.Deploy ? ApplyConnectionChoiceWithResult(cfg, ethernetProfile) : default;
        var connection = initialConnection.State;
        if (ethernetProfile is not null && connection is { Honored: false })
        {
            AppMessageBox.Show(connection.Trouble ?? connection.Summary, "Подключение ETH",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            lease?.Dispose();
            return false;
        }

        // Вопрос про форматирование — ДО открытия окна операции: окно стартует загрузку само, и
        // спрашивать внутри него было бы уже поздно (см. PlcPreparation).
        PlcPreparationAnswer? preparation = null;
        if (PlcPreparation.ShouldAsk(job.Operation))
        {
            var answer = PlcPreparationDialog.Ask(owner, job.DisplayVersion, cfg.LoaderFormatAndUpdateDefault(),
                job.ControllerName, connection);
            if (PlcPreparation.IsCancelled(answer))
            {
                lease?.Dispose();
                return false;
            }
            preparation = answer;
            cfg.SetLoaderFormatAndUpdateDefault(PlcPreparation.FormatFor(answer));
        }

        var dialog = new LoaderDialog(cfg, job, preparation, host, registry, lease, onFinished)
        {
            // Хозяин — ГЛАВНОЕ окно, а не то, откуда нажали. Кнопка «Собрать LFS» живёт в модальном
            // окне модерации, и повесив окно операции на него, мы бы снова заперли программу: закрыть
            // модерацию, не оборвав сборку, стало бы нельзя. С главным окном в хозяевах окно операции
            // переживает закрытие модерации и не теряется за главным.
            Owner = MainWindowOwner(owner),
            _initialConnectionSettings = initialConnection.Apply,
            _connectionState = connection,
            _ethernetProfile = ethernetProfile,
        };
        dialog.Show();
        return true;
    }

    /// <summary>Перенести выбранное в программе подключение в настройки самого Segnetics Loader и
    /// вернуть то, что из этого вышло, — состояние, посчитанное перечитыванием файла.
    ///
    /// Публичный и статический, потому что звать его обязаны ВСЕ, кто показывает человеку способ
    /// подключения: окно загрузки, страница настроек и карточка версии. Иначе переключатель снова
    /// начнёт жить отдельно от того, чем грузят на самом деле.</summary>
    public static LoaderConnectionState ApplyConnectionChoice(ConfigService cfg) => ApplyConnectionChoiceWithResult(cfg).State;

    private static (LoaderConnectionApplyResult Apply, LoaderConnectionState State) ApplyConnectionChoiceWithResult(
        ConfigService cfg, EthernetConnectionProfile? ethernetProfile = null)
    {
        var mode = LoaderConnectionSettings.ParseMode(cfg.LoaderConnectionMode());
        return LoaderConnectionSettings.ApplyAndDescribe(mode, cfg.LoaderPlcIp(), cfg.LoaderNetworkAdapter(),
            ethernetProfile: ethernetProfile);
    }

    /// <summary>Главное окно приложения, если оно есть и это не оно само нас открыло. Отдельный
    /// метод, потому что Application.Current в тестах и отладочных прогонах бывает null.</summary>
    private static Window? MainWindowOwner(Window? fallback)
    {
        var main = Application.Current?.MainWindow;
        if (main is not null && main.IsLoaded) return main;
        return fallback;
    }

    // ── Запуск операции ───────────────────────────────────────────────────

    private async Task RunAsync()
    {
        if (_running) return;

        if (!_backend.IsAvailable)
        {
            ShowUnavailable();
            return;
        }

        // Повтор («Запустить заново» / «Повторить попытку») — это НОВАЯ операция: право на прошлую
        // уже отпущено в finally, и его надо взять снова. За это время коллега мог начать заливку
        // с другой карточки — тогда честный отказ, а не тихая гонка за один и тот же Loader.
        if (_lease is null && _registry is not null)
        {
            if (!_registry.TryBegin(Kind, SubjectKey, OperationTitle, out _lease, out var refusal))
            {
                AppendLog(refusal, LoaderLogLevel.Warning);
                StageLabel.Text = "Не запускалось";
                AppMessageBox.Show(refusal, LongOperationRules.Caption(Kind),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
        }

        var source = _job.SourcePath?.Trim() ?? "";
        if (string.IsNullOrEmpty(source) || !File.Exists(source))
        {
            ReleaseLease();
            FinishWithError(string.IsNullOrEmpty(source)
                ? "Файл для загрузки не выбран."
                : $"Файл не найден:\n{source}");
            return;
        }

        var prepareController = !_isBuild && PrepareControllerCheck.IsChecked == true;
        if (!_isBuild && prepareController != _cfg.LoaderFormatAndUpdateDefault())
            _cfg.SetLoaderFormatAndUpdateDefault(prepareController);
        RefreshPreparationLabel();

        _everStarted = true;
        _formatsController = prepareController;
        // Итоги ПРОШЛОЙ попытки к этой не относятся: «Повторить попытку» после остановки иначе
        // отчиталась бы об остановке снова, даже если на этот раз всё прошло.
        Succeeded = false;
        // Отпечаток прошлой попытки к этой не относится: иначе повтор после смены файла ушёл бы в
        // хранилище с хешем того, что заливали до смены, — ровно той записи, которой верить нельзя.
        _fingerprint = null;
        _cancelRequested = false;
        SetRunning(true);
        _cts = new CancellationTokenSource();
        var cancellationToken = _cts.Token;
        var progress = new Progress<LoaderProgress>(OnProgress);

        // Ход операции дублируется вниз главного окна: окно можно свернуть и уйти в поиск, но
        // «программа чем-то занята и чем именно» должно оставаться на виду.
        _busy = _host?.BeginBusy(OperationTitle);
        _host?.ShowStatus(
            (_isBuild ? "Запущена сборка LFS: " : "Запущена загрузка в ПЛК: ") + _job.DisplayVersion +
            ". Программой можно пользоваться — ход виден внизу.",
            6000, _isBuild ? NotificationCategory.LoaderBuild : NotificationCategory.PlcTransferStarted, Reveal);

        var outcome = LoaderOutcome.Failed;
        var outcomeMessage = "";
        try
        {
            if (_isBuild) await RunBuildAsync(progress, cancellationToken);
            else await RunDeployAsync(source, prepareController, progress, cancellationToken);
            outcome = Succeeded ? LoaderOutcome.Succeeded
                : _cancelRequested ? LoaderOutcome.Cancelled
                : LoaderOutcome.Failed;
            outcomeMessage = _lastLogMessage ?? "";
        }
        catch (OperationCanceledException ex)
        {
            var message = string.IsNullOrWhiteSpace(ex.Message) || ex.Message == "The operation was canceled."
                ? "Операция отменена."
                : ex.Message;
            AppendLog(message, LoaderLogLevel.Warning);
            Progress.IsIndeterminate = false;
            PercentLabel.Text = "";
            StageLabel.Text = "Остановлено";
            outcome = LoaderOutcome.Cancelled;
            outcomeMessage = message;
        }
        catch (Exception ex)
        {
            AppendLog(ex.Message, LoaderLogLevel.Error);
            ShowFailedState("Ошибка", ex.Message);
            outcome = LoaderOutcome.Failed;
            outcomeMessage = ex.Message;
        }
        finally
        {
            SaveLogToWorkspace();
            SetRunning(false);
            _cts?.Dispose();
            _cts = null;
            _busy?.Dispose();
            _busy = null;
            // Право отпускаем ЗДЕСЬ, а не при закрытии окна: операция кончилась, версия свободна, и
            // держать её занятой только потому, что оператор не закрыл окно с журналом, нельзя.
            ReleaseLease();
            ReportOutcome(outcome, outcomeMessage);
            BringUpWhenFinished(outcome);
        }
    }

    /// <summary>Показать окно, когда операция закончилась.
    ///
    /// Просьба Ильи дословно: «если загрузка завершена, то окно открывалось поверх, а то часто:
    /// загружаю одну прошивку, сворачиваю окно, загружаю другую, сворачиваю — и в итоге куча
    /// свёрнутых окон с завершённой загрузкой».
    ///
    /// Окно нарочно разрешают свернуть и уйти работать дальше — ход виден внизу главного окна. Но
    /// «свернул и забыл» означает, что про КОНЕЦ операции человек тоже не узнаёт: окно так и висит
    /// свёрнутым, а рядом открывается следующее. Поэтому по завершении окно разворачивается само.
    ///
    /// ⚠️ Только когда операция ЗАКОНЧИЛАСЬ, и ни секундой раньше. Выдёргивать окно наверх посреди
    /// работы нельзя: человек в это время в другой программе, и украденный фокус у него уедет в
    /// середину чужого набора текста.
    ///
    /// Отменённую операцию тоже показываем: отмену жмут осознанно, но результат («остановлено на
    /// середине» против «успели дописать») всё равно надо увидеть.</summary>
    private void BringUpWhenFinished(LoaderOutcome outcome)
    {
        try
        {
            if (!IsLoaded) return;
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }
        catch (InvalidOperationException)
        {
            // Окно успели закрыть, пока операция доигрывала, — показывать нечего и незачем.
        }
    }

    private enum LoaderOutcome { Succeeded, Cancelled, Failed }

    /// <summary>Сказать человеку, чем всё кончилось, ДАЖЕ ЕСЛИ окна перед глазами уже нет.
    ///
    /// ⚠️ Провал вдобавок разворачивает и поднимает окно. Уведомление одно спасти не может: категорию
    /// «Прошивки и параметры» разрешено выключить в настройках, и тогда ShowStatus не покажет ничего
    /// вовсе (см. MainWindowViewModel.ShowStatus). Модальное окно раньше показывало отказ в лицо —
    /// потерять ошибку заливки из-за настройки уведомлений было бы прямым ухудшением.</summary>
    private void ReportOutcome(LoaderOutcome outcome, string message)
    {
        var what = _isBuild ? "Сборка LFS" : "Загрузка в ПЛК";
        switch (outcome)
        {
            case LoaderOutcome.Succeeded:
                _host?.ShowStatus($"✓ {what} завершена: {_job.DisplayVersion}",
                    8000, _isBuild ? NotificationCategory.LoaderBuild : NotificationCategory.PlcTransferCompleted, Reveal);
                break;

            case LoaderOutcome.Cancelled:
                _host?.ShowStatus($"{what} остановлена: {_job.DisplayVersion}",
                    8000, _isBuild ? NotificationCategory.LoaderBuild : NotificationCategory.PlcTransferFailed, Reveal);
                break;

            default:
                var tail = string.IsNullOrWhiteSpace(message) ? "" : " — " + message;
                _host?.ShowStatus($"⚠ {what} не удалась: {_job.DisplayVersion}{tail}",
                    12000, _isBuild ? NotificationCategory.LoaderBuild : NotificationCategory.PlcTransferFailed, Reveal);
                Reveal();
                break;
        }

        _onFinished?.Invoke(outcome == LoaderOutcome.Succeeded);

        // СЛЕД ЗАЛИВКИ — в очередь на отправку в хранилище. Молча и всегда, включая успешные
        // операции: беда SMH5 в том и состоит, что заливка выглядит удачной, а контроллер умирает
        // позже, при снятии питания. Разбор этой беды дважды упёрся в то, что следов не осталось
        // вовсе (см. LoaderDiagnostics).
        QueueDiagnostics(outcome, message);
    }

    /// <summary>Положить журнал этой операции в очередь на выгрузку. Ничего не бросает и ничего не
    /// показывает человеку: диагностика не имеет права ни мешать заливке, ни отвлекать от неё.</summary>
    private void QueueDiagnostics(LoaderOutcome outcome, string message)
    {
        try
        {
            LoaderDiagnostics.Enqueue(ConfigService.AppData, new LoaderDiagnostics.Entry
            {
                At = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Machine = Environment.MachineName,
                User = Environment.UserName,
                AppVersion = AppIdentity.ProductName + " " + AppUpdateService.CurrentVersionText,
                LoaderVersion = _backend.DisplayVersion ?? "",
                Operation = _isBuild ? "build" : "deploy",
                Controller = _job.ControllerName,
                Equipment = _job.EquipmentName,
                Version = _job.VersionName,
                Artifact = _job.SourcePath,
                ArtifactType = System.IO.Path.GetExtension(_job.SourcePath ?? "").TrimStart('.').ToLowerInvariant(),
                ArtifactSha256 = _fingerprint?.Short ?? "",
                ArtifactLength = _fingerprint?.Length ?? -1,
                Preparation = _preparation is { } chosen ? chosen.ToString() : "",
                Connection = _connectionState is { } conn
                    ? $"{LoaderConnectionSettings.ModeToConfig(conn.Chosen)}/" +
                      $"{LoaderConnectionSettings.ModeToConfig(conn.InLoader)} {conn.Agreement}" +
                      // «Не перенесено» — отдельная пометка: по «ethernet/ Unknown» в журнале от
                      // 24.11.2026 было не понять, прочитать не смогли или записать.
                      (conn.TransferProblem is { Length: > 0 } ? " NotTransferred" : "")
                    : "",
                ConnectionSettings = _connectionSettings.Count > 0 ? _connectionSettings.ToArray() : null,
                Ok = outcome == LoaderOutcome.Succeeded,
                Outcome = outcome + (string.IsNullOrWhiteSpace(message) ? "" : ": " + message),
                Seconds = (int)_operationStopwatch.Elapsed.TotalSeconds,
                Log = string.Join(Environment.NewLine, _logLines),
            });
        }
        catch (Exception)
        {
            // Диагностика — побочная задача. Её отказ не должен быть виден там, где человек ждёт
            // результата заливки.
        }
    }

    /// <summary>Показать окно операции и поднять его. Это же действие уезжает кнопкой «Показать» в
    /// запись истории уведомлений — свёрнутое окно оттуда достаётся одним нажатием.</summary>
    private void Reveal()
    {
        // Запись в истории уведомлений живёт дольше окна: её «Показать» могут нажать через час,
        // когда окно давно закрыто. Show() у закрытого окна бросает InvalidOperationException —
        // ловим, а не рассчитываем только на IsLoaded.
        if (!IsLoaded) return;
        try
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Show();
            Activate();
        }
        catch (InvalidOperationException)
        {
            // Окно уже закрыто — показывать нечего, а падать из-за нажатия в истории тем более.
        }
    }

    private void ReleaseLease()
    {
        _lease?.Dispose();
        _lease = null;
    }

    /// <summary>Готовит ПОДКЛЮЧЕНИЕ перед заливкой: переносит выбор наладчика (USB/Ethernet, адрес,
    /// сетевой адаптер) в настройки самого Loader и, если попросили, проверяет связь заранее.
    ///
    /// Почему перенос, а не параметр запроса — см. <see cref="LoaderConnectionSettings"/>: Automation
    /// параметры подключения в запросе не принимает вовсе. Почему проверка связи — см.
    /// <see cref="PlcLinkCheck"/>: минута ожидания ради «CONNECTION_FAILED» из-за невоткнутого шнурка.
    ///
    /// Возвращает false, только если наладчик сам отказался продолжать после «связи нет»: запретить
    /// заливку из-за неудачной пробы программа не вправе — он может знать лучше (ПЛК ещё грузится,
    /// адрес временный).</summary>
    /// <summary>Чем показан ход заливки: цвет полосы, значок и подпись под ней.
    ///
    /// Просьба Ильи (бета 2.0): «так как у нас компания делает насосные станции блочные тепловые
    /// пункты КНС и тп… загрузку прошивки полосу у нгр кпч отображать как насосную станцию… КНС как
    /// будто качает из канализации».
    ///
    /// Смысл не в украшении: заливка идёт минуты, и всё это время на экране одна полоса с
    /// процентами, по которой не видно, в какой шкаф льём. Мотив отвечает на это боковым зрением, а
    /// подпись словами — прямо. Что за объект, решает EquipmentMotifResolver по названиям из
    /// справочника; незнакомое оборудование выглядит ровно как раньше.
    ///
    /// Цвета берутся из ТЕМЫ (DynamicResource), а не задаются числами: приложение живёт в четырёх
    /// темах, и захардкоженный синий в «Стекле» выглядел бы заплаткой.</summary>
    private void ApplyEquipmentMotif()
    {
        var motif = EquipmentMotifResolver.For(_job.EquipmentName, _job.ControllerName);
        if (motif == EquipmentMotif.Neutral) return;

        var caption = EquipmentMotifResolver.Caption(motif);
        MotifLabel.Text = caption;
        MotifChip.Visibility = Visibility.Visible;

        // Ключ кисти, а не кисть: тему могут переключить прямо во время заливки.
        var brushKey = EquipmentMotifArt.BrushKey(motif);

        // ⚠️ У ПОЖАРНОГО ШКАФА ПОЛОСА — ЭТО ВОДА, А НЕ ОГОНЬ.
        // Оранжевым красится всё остальное: подпись, схема, пламя под полосой. Сама заливка идёт
        // акцентом (синим): иначе по трубе «течёт огонь», и смысл переворачивается — вода должна
        // гасить пламя, а не подменять его.
        Progress.SetResourceReference(ForegroundProperty,
            motif == EquipmentMotif.Fire ? "AccentBrush" : brushKey);
        // Метка выбирает ДВИЖЕНИЕ полосы: вентиль, ручной насос, нагрев или тушение пожара
        // (разбирается триггерами стиля FlowProgressBar).
        // Метка выбирает ДВИЖЕНИЕ полосы: у пожарного шкафа вода бежит от гидранта и гасит
        // огоньки в трубе, у насосной идёт ровным потоком, у КНС — толчками, у задвижки
        // поворачивается вентиль (разбирается триггерами стиля FlowProgressBar).
        //
        // Отдельной картинки над полосой больше нет. Была схема «знак → стрелка → знак», и она не
        // объясняла ничего: «не понимаю, зачем рисунок со стрелочкой сверху». Весь рассказ про
        // объект теперь в самой полосе, а знак объекта — на карточке.
        Progress.Tag = EquipmentMotifArt.BarTag(motif);
        MotifChip.SetResourceReference(BorderBrushProperty, brushKey);
        MotifLabel.SetResourceReference(ForegroundProperty, brushKey);
        // Значок мотива рядом с полосой БОЛЬШЕ НЕ ПОКАЗЫВАЕТСЯ: у самой полосы теперь есть
        // рабочее колесо насоса (стиль FlowProgressBar), и два разных кружка подряд читались как
        // мусор. Мотив остаётся в трёх местах, и этого достаточно: подпись-чип в заголовке, схема
        // объекта над полосой и цвет полосы.
        MotifIcon.Visibility = Visibility.Collapsed;

    }

    private async Task<bool> PrepareConnectionAsync(CancellationToken cancellationToken)
    {
        var mode = LoaderConnectionSettings.ParseMode(_cfg.LoaderConnectionMode());
        if (mode == PlcConnectionMode.Ethernet && _ethernetProfile is null
            && !EthernetProfileSelection.BeforeStart(_cfg, LoaderOperation.Deploy,
                last => EthernetProfileDialog.Ask(this, _cfg, last), out _ethernetProfile))
            return false;
        var ip = _cfg.LoaderPlcIp();
        if (mode == PlcConnectionMode.Ethernet && _ethernetProfile is { } profile)
            ip = profile.AddressMode == EthernetAddressMode.Dhcp ? "" : profile.IpAddress;
        var adapter = _cfg.LoaderNetworkAdapter();

        var (applied, state) = LoaderConnectionSettings.ApplyAndDescribe(mode, ip, adapter,
            ethernetProfile: _ethernetProfile);
        _connectionSettings.Clear();
        if (_initialConnectionSettings is { } initial)
        {
            RecordConnectionSettings(initial, "preparation");
            _initialConnectionSettings = null;
        }
        RecordConnectionSettings(applied, "deploy");
        _connectionState = state;
        ConnectionWarningText.Text = state.Trouble ?? "";
        ConnectionWarningBox.Visibility = state.Trouble is null ? Visibility.Collapsed : Visibility.Visible;
        if (applied.Applied && applied.ChangedKeys.Count > 0)
            AppendLog($"Выбор подключения перенесён в настройки Loader ({string.Join(", ", applied.ChangedKeys)}).");
        else if (!applied.Applied && !string.IsNullOrEmpty(applied.Message) && state.TransferProblem is null)
            AppendLog(applied.Message, LoaderLogLevel.Warning);

        // ОДНА строка состояния, и она же — та самая, что видит человек в настройках и в окне
        // подготовки. Раньше журнал писал «Подключение: USB», даже когда в Loader осталось
        // прежнее: строка про выбор и строка про причину отказа противоречили друг другу
        // (тикет от 19.11.2026).
        AppendLog(state.Summary, state.Trouble is not null || state.Agreement switch
        {
            LoaderConnectionAgreement.Unknown when mode != PlcConnectionMode.Unspecified => true,
            _ => false,
        } ? LoaderLogLevel.Warning : LoaderLogLevel.Info);

        if (mode == PlcConnectionMode.Ethernet && _ethernetProfile is not null)
        {
            AppendLog($"Профиль ETH: {_ethernetProfile.Name} — {_ethernetProfile.Summary}.");
            if (!state.Honored) return false;
        }

        // Проверяем связь по ДЕЙСТВУЮЩЕМУ режиму, а не по выбранному: если выбор до Loader не
        // доехал, заливка всё равно пойдёт по его настройкам, и проверять надо именно их.
        if (state.Effective != PlcConnectionMode.Ethernet || !_cfg.LoaderCheckLink() || string.IsNullOrWhiteSpace(ip))
            return true;

        StageLabel.Text = "Проверяем связь с ПЛК…";
        AppendLog($"Проверяем связь с {ip}…");
        var link = await PlcLinkCheck.CheckAsync(ip, _cfg.LoaderLinkTimeoutMs(), cancellationToken);
        AppendLog($"{link.Message} ({link.ElapsedMs} мс)", link.Reachable ? LoaderLogLevel.Success : LoaderLogLevel.Warning);
        if (link.Reachable) return true;

        var answer = AppMessageBox.Show(
            link.Message + "\n\nЗапустить загрузку всё равно?",
            "Связь с ПЛК", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        return answer == MessageBoxResult.Yes;
    }

    private void RecordConnectionSettings(LoaderConnectionApplyResult result, string stage)
    {
        if (result.SettingsBefore is { } before) _connectionSettings.Add(before with { Stage = stage + ":before" });
        if (result.SettingsAfter is { } after) _connectionSettings.Add(after with { Stage = stage + ":after" });
    }

    private async Task RunDeployAsync(
        string source, bool prepareController, IProgress<LoaderProgress> progress, CancellationToken cancellationToken)
    {
        if (!await PrepareConnectionAsync(cancellationToken))
        {
            AppendLog("Загрузка не запущена: подключение не подтверждено.", LoaderLogLevel.Warning);
            Progress.IsIndeterminate = false;
            PercentLabel.Text = "";
            StageLabel.Text = "Не запускалось";
            return;
        }

        var workspace = LoaderWorkspace.Create(ConfigService.LocalLoader, _job.VersionName);
        _workspace = workspace;
        AppendLog($"Рабочая область: {workspace.Dir}");

        var localSource = await Task.Run(() => workspace.Import(source), cancellationToken);
        AppendLog($"Локальная копия готова: {localSource}", LoaderLogLevel.Success);

        // ОТПЕЧАТОК ТОГО, ЧТО УЕДЕТ В ПЛК. Считается здесь, а не на карточке версии, по двум
        // причинам. Первая: в контроллер уходит именно эта копия, и хеш источника отвечал бы на
        // другой вопрос. Вторая: сюда приходит и повторная попытка, и заливка после смены файла —
        // каждый прогон делает свою рабочую область и свой импорт, значит и свой отпечаток, а не
        // тянет запись от прошлого раза (см. DeployFingerprint).
        _fingerprint = await DeployFingerprint.ComputeAsync(localSource, cancellationToken);
        AppendLog(_fingerprint.LogLine, _fingerprint.Ok ? LoaderLogLevel.Info : LoaderLogLevel.Warning);

        var isPslSource = string.Equals(
            Path.GetExtension(source), LoaderFiles.PslExtension, StringComparison.OrdinalIgnoreCase);
        var outputLfsPath = isPslSource
            ? Path.Combine(workspace.OutputDir, LoaderFiles.LfsNameFor(source))
            : null;

        var request = new LoaderRequest
        {
            Operation = LoaderOperation.Deploy,
            SourcePath = localSource,
            WorkspaceDir = workspace.Dir,
            OutputPath = outputLfsPath,
            VersionName = _job.VersionName,
            Options = new LoaderOptions { FormatAndUpdateFirmware = prepareController },
        };

        var result = await _backend.RunAsync(request, progress, cancellationToken);

        // Собранный по ходу заливки LFS сохраняем В ПАПКУ ВЕРСИИ НА ДИСКЕ, а не только в локальной
        // копии — иначе следующий наладчик на другой машине снова увидит один .psl. Неудача
        // публикации — предупреждение, а не провал операции: прошивка в контроллере уже лежит, и
        // рисовать «Ошибка» после успешной заливки было бы прямой ложью.
        if (result.Success && outputLfsPath is not null)
        {
            if (!File.Exists(outputLfsPath) || !result.Artifacts.Any(path => PathsEqual(path, outputLfsPath)))
                AppendLog("Loader не вернул собранный LFS — в папке версии он не появится.", LoaderLogLevel.Warning);
            else
                await PublishBuiltLfsAsync(outputLfsPath);
        }

        AppendLog(result.Message, result.Success ? LoaderLogLevel.Success : LoaderLogLevel.Error);
        if (result.Success)
        {
            Succeeded = true;
            Progress.IsIndeterminate = false;
            Progress.Value = 100;
            PercentLabel.Text = "100%";
            StageLabel.Text = "Загрузка завершена";
            StageTone("SuccessBrush");
        }
        else
        {
            ShowFailedState("Ошибка", result.Message);
        }
    }

    private async Task RunBuildAsync(IProgress<LoaderProgress> progress, CancellationToken cancellationToken)
    {
        var plan = new LfsConversionPlan(_job.SourcePath, LfsPublisher.Plan(_job.NetworkFolder, _job.LocalFolder));
        var result = await LfsConversionService.BuildAndPublishAsync(
            _backend, plan, ConfigService.LocalLoader, _job.VersionName, progress, cancellationToken,
            workspace => _workspace = workspace);

        foreach (var warning in result.Warnings) AppendLog(warning, LoaderLogLevel.Warning);
        PublishedLfs = result.Published;

        switch (result.Status)
        {
            case LfsConversionStatus.Built:
                Succeeded = true;
                AppendLog(result.Message, LoaderLogLevel.Success);
                Progress.IsIndeterminate = false;
                Progress.Value = 100;
                PercentLabel.Text = "100%";
                StageLabel.Text = "LFS собран";
                StageTone("SuccessBrush");
                break;

            case LfsConversionStatus.Cancelled:
                AppendLog(result.Message, LoaderLogLevel.Warning);
                Progress.IsIndeterminate = false;
                PercentLabel.Text = "";
                StageLabel.Text = "Остановлено";
                break;

            default:
                AppendLog(result.Message, LoaderLogLevel.Error);
                ShowFailedState("Ошибка сборки", result.Message);
                break;
        }
    }

    private async Task PublishBuiltLfsAsync(string builtLfs)
    {
        var plan = LfsPublisher.Plan(_job.NetworkFolder, _job.LocalFolder);
        var published = await Task.Run(() => LfsPublisher.PublishAll(builtLfs, plan));
        PublishedLfs = published.Published;
        foreach (var path in published.Published)
            AppendLog($"Собранный LFS сохранён: {path}", LoaderLogLevel.Success);
        foreach (var warning in published.Warnings)
            AppendLog(warning, LoaderLogLevel.Warning);
    }

    // ── Состояние окна ────────────────────────────────────────────────────

    private void SetRunning(bool running)
    {
        _running = running;
        StopBtn.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        StopBtn.IsEnabled = running;
        MinimizeBtn.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        CloseBtn.Visibility = running ? Visibility.Collapsed : Visibility.Visible;

        // Что будет, если нажать «Остановить» — видно ровно пока есть что останавливать.
        CancelPolicyBox.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        if (running)
        {
            CancelPolicyLabel.Text = LongOperationRules.CancelHint(Kind, _formatsController);
            CancelPolicyLabel.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                LongOperationRules.SafeToCancel(Kind, _formatsController) ? "TextMutedBrush" : "WarningBrush");
            CancelPolicyBox.SetResourceReference(
                System.Windows.Controls.Border.BorderBrushProperty,
                LongOperationRules.SafeToCancel(Kind, _formatsController) ? "BorderBrush2" : "WarningBrush");
        }
        // «Рабочая папка» и «Сохранить журнал…» нужны только по итогу — до первого запуска их
        // показывать нечему, во время работы они только отвлекают.
        MoreBtn.Visibility = !running && _everStarted ? Visibility.Visible : Visibility.Collapsed;
        OpenWorkspaceItem.IsEnabled = _workspace is not null && Directory.Exists(_workspace.Dir);
        SaveLogItem.IsEnabled = _logLines.Count > 0;

        ChangeSourceBtn.IsEnabled = !running;
        RestartBtn.IsEnabled = !running && _backend.IsAvailable;
        PrepareControllerCheck.IsEnabled = !running;

        if (running)
        {
            // Итог прошлой попытки больше не про текущую: и кнопку повтора, и подсказку убираем.
            _attemptLogStart = _logLines.Count;
            HideRetry();
            StartOperationElapsedTimer();
            Progress.IsIndeterminate = false;
            Progress.Value = 0;
            PercentLabel.Text = "0%";
            StageLabel.Text = "Запуск…";
            StageTone(null);
        }
        else
        {
            StopOperationElapsedTimer();
            // Операция закончилась — активной становится «Закрыть», а не то, на чём остался фокус
            // (после авто-старта это «Запустить заново» в «Дополнительно»: Enter/пробел по привычке
            // запускал загрузку ВТОРОЙ раз вместо закрытия окна — жалоба «после загрузки выделенной
            // должна быть кнопка Закрыть»). IsDefault=true даёт и подсветку, и реакцию на Enter;
            // IsCancel на кнопке остаётся, поэтому Esc закрывает окно как раньше.
            CloseBtn.IsDefault = true;
            // В конструкторе SetRunning(false) зовётся ДО показа окна — там Focus() вернул бы false
            // и ничего не сделал, поэтому его там и не пробуем: важен только вызов по итогу
            // операции, когда окно уже открыто.
            if (IsLoaded) CloseBtn.Focus();
        }
    }

    private void ShowUnavailable()
    {
        UnavailableBanner.Visibility = Visibility.Visible;
        UnavailableReasonLabel.Text = _backend.UnavailableReason ?? "";
        if (_backend.UnavailableReason is { Length: > 0 } reason) AppendLog(reason, LoaderLogLevel.Error);
        StageLabel.Text = "Не запускалось";
        PercentLabel.Text = "";
        SetRunning(false);
    }

    /// <summary>Провал показывается сразу с раскрытым журналом: разбираться без него всё равно
    /// невозможно, а лишний клик по «Подробности» в этот момент — издевательство. Вместе с журналом
    /// появляются «Повторить попытку» внизу и подсказка, что проверить руками.</summary>
    private void ShowFailedState(string stage, string? failure = null)
    {
        // Считаем ОДИНАКОВЫЕ отказы подряд: по журналам заливок видно, как одну и ту же ошибку
        // получают по пятнадцать раз, нажимая «Повторить». С третьего раза подсказка скажет об
        // этом прямо (LoaderFailureHint).
        var text = failure ?? "";
        _sameFailureInARow = string.Equals(text, _lastFailure, StringComparison.Ordinal)
            ? _sameFailureInARow + 1
            : 1;
        _lastFailure = text;

        Progress.IsIndeterminate = false;
        PercentLabel.Text = "";
        StageLabel.Text = stage;
        StageTone(null);
        DetailsExpander.IsExpanded = true;
        ShowRetry();
    }

    /// <summary>Кнопка повтора и подсказка по отказу.
    ///
    /// Подсказка — не украшение. Журналы заливок (LoaderDiagnostics) показали, что при отказе
    /// подключения наладчик жмёт «Повторить» по пятнадцать раз подряд, получая одну и ту же ошибку:
    /// прежняя подсказка была одна на все случаи и не отвечала на вопрос «что именно сейчас не
    /// так». Теперь причина разбирается (LoaderFailureHint) и предлагается действие — вплоть до
    /// переключения подключения прямо отсюда. При ошибке разбора PSL менять подключение незачем.</summary>
    private void ShowRetry()
    {
        RetryBtn.Visibility = _backend.IsAvailable ? Visibility.Visible : Visibility.Collapsed;
        if (LoaderFailureHint.ForProject(_lastFailure, _logLines.Skip(_attemptLogStart)) is { } hint)
        {
            FailureHintLabel.Text = hint;
            SwitchConnectionBtn.Visibility = Visibility.Collapsed;
            FailureHintBox.Visibility = Visibility.Visible;
            return;
        }
        if (_isBuild) return;

        // Состояние берём ТО, С КОТОРЫМ ШЛИ НА ЗАЛИВКУ (_connectionState посчитано в
        // PrepareConnectionAsync), а не один выбранный режим: подсказке надо знать не только что
        // выбрано, но и доехал ли выбор до Loader. Пока она этого не знала, при выбранном Ethernet
        // и заливке по USB окно писало «Loader настроен на USB» и предлагало переключить на уже
        // выбранный Ethernet — тикет от 24.11.2026.
        var mode = LoaderConnectionSettings.ParseMode(_cfg.LoaderConnectionMode());
        var state = _connectionState ?? LoaderConnectionSettings.Describe(mode, mode);
        var advice = LoaderFailureHint.For(_lastFailure, state, _sameFailureInARow);

        FailureHintLabel.Text = advice.Text;
        _switchTo = advice.Remedy;
        SwitchConnectionBtn.Content = LoaderFailureHint.ButtonCaption(advice.Remedy);
        SwitchConnectionBtn.Visibility = advice.HasButton ? Visibility.Visible : Visibility.Collapsed;
        FailureHintBox.Visibility = Visibility.Visible;
    }

    /// <summary>Переключить подключение и сразу повторить. Два действия одной кнопкой намеренно:
    /// разделённые, они означают «сходи в настройки, вернись и нажми повтор» — то есть ровно тот
    /// путь, которым не ходят.</summary>
    private void SwitchConnection_Click(object sender, RoutedEventArgs e)
    {
        // ВЫБОР УЖЕ СТОИТ ПРАВИЛЬНЫЙ, а Loader грузил по-своему: переключать у себя нечего, и
        // «повторить» даст ту же ошибку (так и вышло у наладчика 24.11.2026 — те же две попытки с
        // разницей в минуту). Открываем сам Loader, где режим и надо выбрать.
        if (LoaderFailureHint.OpensLoader(_switchTo))
        {
            OpenLoaderGui();
            return;
        }

        var target = LoaderFailureHint.TargetMode(_switchTo);
        if (!EthernetProfileSelection.BeforeStart(_cfg, LoaderOperation.Deploy,
                last => EthernetProfileDialog.Ask(this, _cfg, last), out var profile, target))
            return;
        _ethernetProfile = profile;
        _cfg.SetLoaderConnectionMode(LoaderConnectionSettings.ModeToConfig(target));
        AppendLog($"Подключение переключено на {LoaderConnectionSettings.ModeCaption(target)} — пробуем снова.");

        HideRetry();
        Restart_Click(sender, e);
    }

    /// <summary>Открыть окно самого Segnetics Loader — там, где перенести выбор подключения в его
    /// настройки не получилось. Не нашли окно (стоит только Automation из нашей поставки) — честно
    /// говорим это и называем файл настроек, а не отправляем человека «посмотреть где-нибудь».</summary>
    private void OpenLoaderGui()
    {
        var gui = SegneticsLoaderResolver.ResolveGui(_cfg.LoaderExePath());
        if (gui is null)
        {
            AppMessageBox.Show(
                "Окно Segnetics Loader на этой машине не найдено — программа пользуется только его "
                + "Automation. Режим подключения хранится в файле:\n\n"
                + LoaderConnectionSettings.DefaultSettingsPath
                + "\n\nОткройте Loader, которым обычно грузите ПЛК, и выберите режим в нём.",
                "Настройки Segnetics Loader", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(gui) { UseShellExecute = true });
            AppendLog($"Открыт Segnetics Loader: {gui}. Выберите в нём режим подключения и повторите загрузку.");
        }
        catch (Exception ex)
        {
            AppMessageBox.Show($"Не удалось открыть Segnetics Loader:\n{ex.Message}",
                "Настройки Segnetics Loader", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void HideRetry()
    {
        RetryBtn.Visibility = Visibility.Collapsed;
        FailureHintBox.Visibility = Visibility.Collapsed;
        SwitchConnectionBtn.Visibility = Visibility.Collapsed;
    }

    /// <summary>Отпечаток файла, ушедшего в ПЛК в ТЕКУЩЕМ прогоне. Хранится полем, потому что
    /// запись диагностики собирается уже после операции, когда рабочей области может не быть.</summary>
    private DeployFingerprint? _fingerprint;

    /// <summary>Текст последнего отказа и сколько раз подряд он повторился. Повтор считается именно
    /// по тексту: одна и та же ошибка подряд — признак, что человек жмёт кнопку, ничего не меняя,
    /// и подсказке пора сказать об этом прямо.</summary>
    private string? _lastFailure;
    private int _sameFailureInARow;
    private LoaderFailureHint.Remedy _switchTo = LoaderFailureHint.Remedy.None;

    private void FinishWithError(string message)
    {
        AppendLog(message, LoaderLogLevel.Error);
        ShowFailedState("Ошибка", message);
        SetRunning(false);
    }

    private void RefreshSourceLabels()
    {
        var source = _job.SourcePath ?? "";
        var name = string.IsNullOrEmpty(source) ? "не выбран" : Path.GetFileName(source);
        SourceLabel.Text = $"Файл: {name}";
        SourceLabel.ToolTip = string.IsNullOrEmpty(source) ? null : source;
        AdvancedSourceLabel.Text = string.IsNullOrEmpty(source) ? "Файл не выбран." : $"Файл: {source}";
    }

    /// <summary>Строка про подготовку ПЛК. Авто-старт применяет ЗАПОМНЕННОЕ значение галки, поэтому
    /// оператор обязан видеть его до и во время работы, а не узнавать по факту форматирования.</summary>
    private void RefreshPreparationLabel()
    {
        if (_isBuild)
        {
            PreparationLabel.Visibility = Visibility.Collapsed;
            return;
        }

        var prepare = PrepareControllerCheck.IsChecked == true;
        PreparationLabel.Visibility = Visibility.Visible;
        PreparationLabel.Text = prepare
            ? "Подготовка ПЛК: форматирование проекта и обновление ядра — включено (запомненная настройка)."
            : "Подготовка ПЛК: без форматирования и обновления ядра (запомненная настройка).";
        PreparationLabel.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty, prepare ? "WarningBrush" : "TextMutedBrush");
    }

    // ── Кнопки ────────────────────────────────────────────────────────────

    /// <summary>Остановка. Для заливки с форматированием сперва спрашиваем: оборвать её посреди
    /// обновления ядра — оставить контроллер без рабочей прошивки. Кнопку при этом не прячем и не
    /// гасим: бывает, что оборвать всё равно надо (не тот файл, не тот ПЛК), — но нажать её человек
    /// должен осознанно, а не потому, что «Остановить» стоит там же, где всегда.</summary>
    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (!LongOperationRules.SafeToCancel(Kind, _formatsController))
        {
            var answer = AppMessageBox.Show(
                LongOperationRules.CancelConfirmation(OperationTitle),
                "Остановить операцию", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
        }

        _cancelRequested = true;
        _cts?.Cancel();
        StopBtn.IsEnabled = false;
        StageLabel.Text = "Отправляю команду отмены…";
    }

    /// <summary>Убрать окно с глаз, не трогая операцию. Свёрнутое окно остаётся кнопкой на панели
    /// задач, ход виден внизу главного окна, а по итогу придёт уведомление — потерять операцию,
    /// свернув её, нельзя.</summary>
    private void Minimize_Click(object sender, RoutedEventArgs e) => MinimizeAndExplain();

    private void MinimizeAndExplain()
    {
        WindowState = WindowState.Minimized;
        _host?.ShowStatus(
            $"{OperationTitle} продолжается — ход внизу, окно на панели задач.",
            6000, _isBuild ? NotificationCategory.LoaderBuild : NotificationCategory.PlcTransferStarted, Reveal);
    }

    private void Restart_Click(object sender, RoutedEventArgs e) => _ = RunAsync();

    private void ChangeSource_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выберите проект для загрузки",
            Filter = _isBuild
                ? "Исходник Segnetics (*.psl)|*.psl|Все файлы (*.*)|*.*"
                : "Проекты Segnetics (*.lfs;*.psl)|*.lfs;*.psl|Все файлы (*.*)|*.*",
        };
        var current = _job.SourcePath ?? "";
        if (!string.IsNullOrEmpty(current))
        {
            var directory = Path.GetDirectoryName(current);
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                dialog.InitialDirectory = directory;
        }
        if (dialog.ShowDialog() != true) return;

        _job = _job with { SourcePath = dialog.FileName };
        RefreshSourceLabels();
        AppendLog($"Выбран другой файл: {dialog.FileName}");
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (MoreBtn.ContextMenu is not { } menu) return;
        menu.PlacementTarget = MoreBtn;
        menu.IsOpen = true;
    }

    private void OpenWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace is null || !Directory.Exists(_workspace.Dir)) return;
        try { Process.Start(new ProcessStartInfo(_workspace.Dir) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            AppendLog($"Не удалось открыть папку: {ex.Message}", LoaderLogLevel.Warning);
        }
    }

    private void SaveLog_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Сохранить журнал операции",
            Filter = "Текстовый файл (*.txt)|*.txt|Все файлы (*.*)|*.*",
            FileName = $"loader_{LoaderFileStem()}.txt",
        };
        if (dialog.ShowDialog() != true) return;

        try { File.WriteAllLines(dialog.FileName, _logLines); }
        catch (Exception ex)
        {
            AppMessageBox.Show($"Не удалось сохранить файл:\n{ex.Message}", "Segnetics Loader",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // ── Прогресс и журнал ─────────────────────────────────────────────────

    private void OnProgress(LoaderProgress value)
    {
        if (value.Percent >= 0)
        {
            Progress.IsIndeterminate = false;
            Progress.Value = Math.Clamp(value.Percent, 0, 100);
            PercentLabel.Text = $"{Progress.Value:0}%";
            // Тот же процент — в индикатор внизу главного окна: свёрнутое окно операции не должно
            // означать «непонятно, сколько ещё ждать».
            _busy?.Report((int)Progress.Value, 100);
        }
        else if (Progress.Value == 0)
        {
            Progress.IsIndeterminate = true;
            PercentLabel.Text = "";
        }

        if (value.UpdatesStage)
        {
            StageLabel.Text = value.Stage;
            if (_busy is not null && !string.IsNullOrWhiteSpace(value.Stage))
                _busy.Text = $"{OperationTitle} — {value.Stage}";
        }
        if (value.Percent < 100 && !string.IsNullOrWhiteSpace(value.Message))
            AppendLog(value.Message, value.Level);
    }

    private void StartOperationElapsedTimer()
    {
        _operationElapsedTimer.Stop();
        _operationStopwatch.Restart();
        ElapsedLabel.Text = FormatOperationElapsed(TimeSpan.Zero);
        ElapsedLabel.Visibility = Visibility.Visible;
        _operationElapsedTimer.Start();
    }

    private void StopOperationElapsedTimer()
    {
        if (_operationStopwatch.IsRunning) _operationStopwatch.Stop();
        _operationElapsedTimer.Stop();
        UpdateOperationElapsedText();
    }

    private void UpdateOperationElapsedText() =>
        ElapsedLabel.Text = FormatOperationElapsed(_operationStopwatch.Elapsed);

    private static string FormatOperationElapsed(TimeSpan elapsed)
    {
        var totalMinutes = Math.Max(0, (int)elapsed.TotalMinutes);
        return $"{totalMinutes:00}:{elapsed.Seconds:00}";
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void AppendLog(string message, LoaderLogLevel level = LoaderLogLevel.Info)
    {
        var normalizedMessage = message.TrimEnd();
        var nowUtc = DateTime.UtcNow;
        if (level == _lastLogLevel &&
            string.Equals(normalizedMessage, _lastLogMessage, StringComparison.Ordinal) &&
            nowUtc - _lastLogAtUtc <= ImmediateDuplicateWindow)
        {
            return;
        }

        _lastLogMessage = normalizedMessage;
        _lastLogLevel = level;
        _lastLogAtUtc = nowUtc;

        var line = $"{DateTime.Now:HH:mm:ss}  {normalizedMessage}";
        _logLines.Add(line);

        var paragraph = new Paragraph(new Run(line))
        {
            Margin = new Thickness(0, 0, 0, 2),
        };
        paragraph.SetResourceReference(TextElement.ForegroundProperty, level switch
        {
            LoaderLogLevel.Success => "SuccessBrush",
            LoaderLogLevel.Warning => "WarningBrush",
            LoaderLogLevel.Error => "ErrorBrush",
            _ => "TextBrush",
        });
        LogDocument.Blocks.Add(paragraph);
        ScrollLogToEnd();
        SaveLogItem.IsEnabled = true;
    }

    /// <summary>Прокрутить лог к последней строке.
    ///
    /// Почему через Dispatcher, а не сразу после Blocks.Add: ScrollToEnd отталкивается от высоты
    /// содержимого, а она на этот момент ещё не пересчитана — прокрутка уезжает на конец
    /// ПРЕДЫДУЩЕЙ строки, и свежее сообщение остаётся под нижней кромкой. Отсюда и жалоба: лог
    /// отстаёт ровно на одну строку, а при заливке ПЛК важна как раз последняя. Отложенный на
    /// DispatcherPriority.Loaded вызов приходит уже после перерасчёта вёрстки.
    ///
    /// Пока «Подробности» свёрнуты, LogBox не измерен вовсе и прокручивать нечего — поэтому
    /// прокрутка повторяется при раскрытии панели: иначе оператор, открывший её посреди работы,
    /// видит начало лога вместо того, что происходит сейчас.</summary>
    private void ScrollLogToEnd()
    {
        if (!DetailsExpander.IsExpanded) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => LogBox.ScrollToEnd()));
    }

    private void SaveLogToWorkspace()
    {
        if (_workspace is null || _logLines.Count == 0) return;
        try { File.WriteAllLines(_workspace.LogPath, _logLines); }
        catch (Exception ex)
        {
            AppendLog($"Не удалось сохранить журнал в рабочую область: {ex.Message}", LoaderLogLevel.Warning);
        }
    }

    private string LoaderFileStem()
    {
        var stem = string.Join("_", _job.VersionName.Split(
            Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrEmpty(stem) ? DateTime.Now.ToString("yyyyMMdd_HHmmss") : stem;
    }

    /// <summary>Крестик во время работы СВОРАЧИВАЕТ окно, а не рвёт операцию.
    ///
    /// Раньше окно было модальным и стояло перед глазами до конца — закрыть его посреди заливки
    /// можно было только намеренно. Немодальное окно живёт среди остальных, промахнуться по крестику
    /// вместо «Свернуть» стало легко, и молча оборванная на середине заливка контроллера — слишком
    /// дорогая цена за такой промах. Оборвать по-прежнему можно, но кнопкой «Остановить», которая
    /// про форматирование ещё и переспросит.</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_running)
        {
            e.Cancel = true;
            MinimizeAndExplain();
            return;
        }

        _cts?.Cancel();
        _operationElapsedTimer.Stop();
        ReleaseLease();
        base.OnClosing(e);
    }

    /// <summary>Цвет строки состояния лоадера. Заливка в контроллер — операция, за которой человек
    /// стоит и ждёт: «Загрузка завершена» серым, тем же цветом, что и «Проверяем связь с ПЛК…»,
    /// приходится ЧИТАТЬ, чтобы понять, чем всё кончилось. Зелёный виден боковым зрением.
    ///
    /// Цвет обязательно СБРАСЫВАЕТСЯ на каждом новом шаге (Stage ниже), иначе зелёное «завершена»
    /// осталось бы висеть над следующим запуском и врало бы о нём.</summary>
    private void StageTone(string? brushKey)
    {
        StageLabel.Foreground = brushKey is null
            ? (System.Windows.Media.Brush)FindResource("TextMutedBrush")
            : (System.Windows.Media.Brush)FindResource(brushKey);
    }

    /// <summary>Окно загрузки «как оно выглядит», без запуска операции — для автоматического
    /// прогона по экранам (UiSnapshotService). Отдельной фабрикой, а не публичным флагом в обычном
    /// конструкторе: случайно открыть рабочее окно в режиме «ничего не делать» нельзя.</summary>
    public static LoaderDialog CreateForSnapshot(LoaderJob job, int percent = 0)
    {
        var dialog = new LoaderDialog(new ConfigService(new Core.Data.Database(ConfigService.DbPath)), job,
            snapshotOnly: true);
        // Процент ставится намеренно: на пустой полосе отраслевой стилизации почти не видно, и
        // снимок с нулём отвечал не на тот вопрос. Заливку, пламя под ней и струи имеет смысл
        // смотреть ровно так, как их видит человек во время заливки.
        dialog.Progress.IsIndeterminate = false;
        dialog.Progress.Value = percent;
        return dialog;
    }
}
