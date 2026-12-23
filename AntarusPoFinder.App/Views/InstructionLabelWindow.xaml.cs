using System.Diagnostics;
using System.Windows.Threading;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

/// <summary>«QR и этикетка» — печать наклейки со ссылкой на инструкцию, чтобы наладчик у шкафа
/// открыл документ телефоном, а не искал его по диску. Открывается кнопкой прямо с карточки версии.
///
/// Что попадает в QR — решает <see cref="LabelLinkBuilder"/>: веб-ссылка, если администратор задал
/// адрес диска инструкций (Настройки → Печать), иначе сетевой путь к самому файлу. Второй вариант с
/// телефона не открыть, поэтому окно честно говорит, что именно зашито в код.
///
/// <b>Макет правится здесь же, с живым предпросмотром.</b> Раньше настраивались только ширина и
/// высота, и в настройках — отсюда «что 97, что 90, что 100 ставлю, верх обрезается»: подобрать
/// поля под непечатаемую кромку принтера вслепую нельзя, а других ручек не было. Теперь справа
/// стоят все параметры <see cref="LabelLayout"/>, и каждое изменение сразу перерисовывает ту самую
/// этикетку, которая уйдёт на принтер. Сохранение — отдельной кнопкой: подгонка под одну наклейку
/// не должна менять настройку у всех.</summary>
public partial class InstructionLabelWindow : Window
{
    private readonly AppServices _services;
    private readonly IAppHost _host;
    private string _qrContent = "";
    private readonly string _pdfQrContent;
    private readonly string _pdfExplanation;
    private readonly string? _originalInstructionFile;
    private string? _formatWarning;
    private readonly string _title;
    private readonly string _subtitle;
    private LabelLayout _layout;
    /// <summary>Сколько раз в этом окне жали «Печать» — для подписи «уже N-й раз».</summary>
    private int _printCount;
    private DispatcherTimer? _toastTimer;
    private DispatcherTimer? _flashTimer;
    private int _toastLeftMs;
    private const int ToastTotalMs = 2600;
    private const int ToastStepMs = 60;

    /// <summary>Пока поля заполняются из настроек, их TextChanged не должен пересобирать этикетку и
    /// уж тем более читать полузаполненную форму.</summary>
    private bool _filling;

    /// <summary>Версия как она записана в иерархии: по ней из нескольких интерактивных инструкций
    /// в общей папке контроллера выбирается своя (см. InstructionLabelLink.Select). Подпись на
    /// этикетке для этого не годится — LabelPlanner её переписывает.</summary>
    private readonly string _versionRaw;

    private static string LabelSubtitle(AppServices services, int fwVersionId, string subtitle) =>
        LabelPlanner.VersionText(subtitle, fwVersionId > 0 ? services.Db.GetFwVersionById(fwVersionId) : null);

    public InstructionLabelWindow(AppServices services, IAppHost host, string title, string subtitle,
        string? instructionFile, int fwVersionId = 0, string instructionRecordPath = "")
    {
        InitializeComponent();
        _services = services;
        _host = host;
        _title = title;
        _subtitle = LabelSubtitle(services, fwVersionId, subtitle);
        _versionRaw = subtitle ?? "";
        _layout = LabelLayout.FromConfig(services.Cfg);

        var (content, explanation) = ResolveQrContent(services, instructionFile, fwVersionId, instructionRecordPath);
        _pdfQrContent = content;
        _originalInstructionFile = instructionFile;

        HeaderText.Text = $"{title}\n{subtitle}".Trim();
        // Печатать наклейку до готовности документа — нормально и задумано: ссылка постоянная, по
        // ней сейчас откроется заглушка, а потом ровно тот же QR откроет саму инструкцию.
        // Что именно откроется по коду — говорим прямо, и по-разному для разных поводов: обещание
        // «когда документ допишут» на шкафу, которому инструкции не положено, было бы ожиданием,
        // которое никогда не сбудется (см. StubKind).
        _pdfExplanation = InstructionStub.KindOf(instructionFile) switch
        {
            StubKind.InDevelopment =>
                "Инструкция ещё в разработке — по ссылке пока откроется страница «Инструкция в разработке». "
                + "Ссылка постоянная: когда документ допишут, тот же код откроет его, наклейку переделывать не нужно.\n"
                + explanation,
            StubKind.NotPlanned =>
                "На этот шкаф инструкции не выпускается — по ссылке откроется страница с телефоном сервисной службы. "
                + "Страница общая для всех таких шкафов, ссылка постоянная.\n"
                + explanation,
            _ => explanation,
        };

        _filling = true;
        SelectTag(LinkFormatCombo, services.Cfg.InstructionLabelFormat());
        _filling = false;
        UpdateSelectedLink();

        FillLayoutInputs(_layout);
        Redraw();
    }

    // ── Доехал ли файл до хостинга ───────────────────────────────────────────
    // Наклейку печатают и клеят на шкаф — если файла на хостинге нет, QR ведёт в пустоту, и узнать
    // об этом надо ДО печати, а не от наладчика через месяц.

    private string? _instructionFile;

    private void UpdateSelectedLink()
    {
        var link = InstructionLabelLink.Select(ReadTag(LinkFormatCombo, InstructionLinkFormat.Pdf),
            _pdfQrContent, _originalInstructionFile, _services.InstructionS3(), _services.InstructionRoot(),
            _services.Cfg.StubLayouts(), _versionRaw);
        _qrContent = link.Content;
        _instructionFile = link.DocumentPath;
        _formatWarning = link.Warning;
        LinkText.Text = link.Warning is not null ? link.Warning + "\n" + _pdfExplanation
            : _instructionFile == _originalInstructionFile ? _pdfExplanation : $"В QR: {_qrContent}";
        if (link.Warning is not null) LinkText.SetResourceReference(ForegroundProperty, "WarningBrush");
        else LinkText.ClearValue(ForegroundProperty);
        ShowHostingState();
    }

    private void LinkFormat_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || _services is null) return;
        UpdateSelectedLink();
        Redraw();
    }

    /// <summary>Ключ объекта на хостинге для этой инструкции, или null — файла нет, хостинг не
    /// настроен, файл лежит вне диска прошивок.</summary>
    private string? HostingKey()
    {
        if (string.IsNullOrWhiteSpace(_instructionFile)) return null;
        var settings = _services.InstructionS3();
        if (!settings.HasAddress) return null;

        var relative = LabelLinkBuilder.RelativeTo(_services.InstructionRoot(), _instructionFile);
        return relative is null ? null : settings.KeyFor(InstructionPublisher.AsPublishedName(relative));
    }

    /// <summary>Что мы знаем о файле на хостинге прямо сейчас — по кэшу наблюдений, без сети:
    /// открытие окна не должно ждать ответа хранилища.</summary>
    private void ShowHostingState()
    {
        var key = HostingKey();
        if (key is null)
        {
            HostingStateText.Text = "";
            CheckHostingBtn.IsEnabled = false;
            return;
        }

        CheckHostingBtn.IsEnabled = _services.InstructionS3().CanPublish;
        HostingStateText.Text = _services.Db.GetHostingCheck(key) switch
        {
            { Present: true } seen => $"На хостинге есть (проверено {seen.CheckedAt})",
            { Present: false } seen => $"На хостинге НЕ найден (проверено {seen.CheckedAt})",
            _ => "На хостинге — не проверялось",
        };
    }

    /// <summary>«Открыть на хостинге» — открыть в браузере ровно тот адрес, который зашит в QR.
    ///
    /// Раньше кнопка называлась «Проверить» и печатала строчку «на хостинге есть». Верить ей на
    /// слово никто не обязан: наклейку клеят на шкаф, и цена ошибки — выезд. Открытая страница
    /// отвечает на вопрос сама и заодно показывает, ТОТ ли это документ, а не просто «файл по ключу
    /// существует».
    ///
    /// HEAD перед открытием остаётся: он дешёвый, обновляет кэш наблюдений (его читает значок в
    /// списке версий) и позволяет не подсовывать браузеру 404. Если хранилище не ответило — всё
    /// равно открываем: недоступность нашего API не означает недоступности публичного адреса.</summary>
    private async void CheckHosting_Click(object sender, RoutedEventArgs e)
    {
        if (HostingKey() is not { } key) return;

        CheckHostingBtn.IsEnabled = false;
        HostingStateText.Text = "Спрашиваю хранилище…";
        try
        {
            var settings = _services.InstructionS3();
            var url = S3Client.PublicUrl(settings, key);
            var presence = await new S3Client().HeadAsync(settings, key);
            if (presence.Ok)
            {
                _services.Db.SaveHostingCheck(key, presence.Exists, url);
                ShowHostingState();
                if (!presence.Exists)
                {
                    AppMessageBox.Show(
                        "На хостинге этого файла нет — открывать нечего.\n\n" +
                        "Инструкция выкладывается на страницу «Хранилище». Пока файла там нет, QR с " +
                        "наклейки у наладчика не откроется.",
                        "QR и этикетка", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            else
            {
                // «Не смогли спросить» — это не «нет»: в кэш такое не пишем, иначе значок соврал бы.
                HostingStateText.Text = $"Не удалось проверить: {presence.Error}";
            }

            OpenInBrowser(url);
        }
        finally
        {
            CheckHostingBtn.IsEnabled = true;
        }
    }

    private void OpenInBrowser(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            AppMessageBox.Show($"Не удалось открыть браузер: {ex.Message}\n\nАдрес: {url}",
                "QR и этикетка", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ── Макет ────────────────────────────────────────────────────────────────

    private void FillLayoutInputs(LabelLayout v)
    {
        _filling = true;
        try
        {
            WidthInput.Text = Num(v.WidthMm);
            HeightInput.Text = Num(v.HeightMm);
            MarginLeftInput.Text = Num(v.Margins.Left);
            MarginTopInput.Text = Num(v.Margins.Top);
            MarginRightInput.Text = Num(v.Margins.Right);
            MarginBottomInput.Text = Num(v.Margins.Bottom);
            SelectTag(RotationCombo, v.Rotation);
            OffsetXInput.Text = Num(v.OffsetXMm);
            OffsetYInput.Text = Num(v.OffsetYMm);
            QrInput.Text = Num(v.QrMm);
            TitlePtInput.Text = Num(v.TitlePt);
            CaptionPtInput.Text = Num(v.CaptionPt);
            ShowLinkCheck.IsChecked = v.ShowLink;
            ShowFrameCheck.IsChecked = v.ShowFrame;
            SelectTag(QrStyleCombo, v.Style);
            SelectTag(QrPlaceCombo, v.QrPlace);
            ShowHeadlineCheck.IsChecked = v.ShowHeadline;
            HeadlineInput.Text = v.HeadlineText;
            SelectTag(HeadlinePlaceCombo, v.HeadlinePlace);
            SelectTag(HeadlineAlignCombo, v.HeadlineAlign);
            NoteInput.Text = v.NoteText;
            HoleTextInput.Text = v.HoleText;
        }
        finally
        {
            _filling = false;
        }
    }

    /// <summary>Значения перечислений лежат в Tag пунктов списка (см. XAML): выбор человека и
    /// значение настройки связаны напрямую, без порядковых номеров, которые ломаются от любой
    /// перестановки пунктов местами.</summary>
    private static void SelectTag<T>(ComboBox combo, T value) where T : struct, Enum
    {
        var wanted = value.ToString();
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
        {
            if (!string.Equals(item.Tag as string, wanted, StringComparison.OrdinalIgnoreCase)) continue;
            combo.SelectedItem = item;
            return;
        }
        combo.SelectedIndex = 0;
    }

    private static T ReadTag<T>(ComboBox combo, T fallback) where T : struct, Enum =>
        combo.SelectedItem is ComboBoxItem { Tag: string tag } &&
        Enum.TryParse<T>(tag, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : fallback;

    private static string Num(double value) => value.ToString("0.##", CultureInfo.CurrentCulture);

    /// <summary>Недописанное число («3,» посреди набора) не должно ни ронять предпросмотр, ни
    /// прыгать на подставленный ноль — оставляем прежнее значение до тех пор, пока в поле не
    /// появится что-то разбираемое.</summary>
    private static double Read(TextBox box, double fallback)
    {
        var raw = (box.Text ?? "").Trim().Replace(',', '.');
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }

    private LabelLayout ReadLayout() => new LabelLayout
    {
        WidthMm = Read(WidthInput, _layout.WidthMm),
        HeightMm = Read(HeightInput, _layout.HeightMm),
        Margins = new LabelMargins(
            Read(MarginLeftInput, _layout.Margins.Left),
            Read(MarginTopInput, _layout.Margins.Top),
            Read(MarginRightInput, _layout.Margins.Right),
            Read(MarginBottomInput, _layout.Margins.Bottom)),
        Rotation = ReadTag(RotationCombo, _layout.Rotation),
        OffsetXMm = Read(OffsetXInput, _layout.OffsetXMm),
        OffsetYMm = Read(OffsetYInput, _layout.OffsetYMm),
        QrMm = Read(QrInput, _layout.QrMm),
        TitlePt = Read(TitlePtInput, _layout.TitlePt),
        CaptionPt = Read(CaptionPtInput, _layout.CaptionPt),
        ShowLink = ShowLinkCheck.IsChecked == true,
        ShowFrame = ShowFrameCheck.IsChecked == true,
        Style = ReadTag(QrStyleCombo, _layout.Style),
        QrPlace = ReadTag(QrPlaceCombo, _layout.QrPlace),
        ShowHeadline = ShowHeadlineCheck.IsChecked == true,
        HeadlinePlace = ReadTag(HeadlinePlaceCombo, _layout.HeadlinePlace),
        HeadlineAlign = ReadTag(HeadlineAlignCombo, _layout.HeadlineAlign),
        // Текст читается СЫРЫМ, без Clamped-обрезки на каждое нажатие клавиши: иначе набор длинной
        // подписи обрубался бы прямо под пальцами. Приведение к рабочему виду делает Clamped ниже.
        HeadlineText = HeadlineInput.Text ?? "",
        NoteText = NoteInput.Text ?? "",
        HoleText = HoleTextInput.Text ?? "",
    }.Clamped();

    private void Layout_Changed(object sender, RoutedEventArgs e)
    {
        if (_filling) return;
        _layout = ReadLayout();
        Redraw();
    }

    /// <summary>Подставить в макет то, что уже настроено у принтера: размер листа и непечатаемую
    /// кромку. Дословная просьба — «чтобы он сам подогнал, отцентровал, отступы настроил те, которые
    /// у принтера уже настроены, а не с нуля мы это всё выставляли».
    ///
    /// Правится ТОЛЬКО форма (размер, поля, сдвиг), настройка по умолчанию — нет: как и любая другая
    /// подгонка в этом окне, она станет общей лишь после «Сохранить как настройки по умолчанию».
    /// Драйвер принтера мы при этом не трогаем вовсе — только спрашиваем.</summary>
    private void ReadFromPrinter_Click(object sender, RoutedEventArgs e)
    {
        var probe = PrinterPageProbe.Read(_services.Cfg.LabelPrinter());
        if (probe.Setup is not { } setup)
        {
            ShowPrinterFit($"Не удалось спросить драйвер: {probe.Error}. Размер и поля остались прежними; " +
                           "принтер выбирается в Настройки → Печать.");
            return;
        }

        var fit = PrinterPageFit.Apply(ReadLayout(), setup);
        _layout = fit.Layout;
        FillLayoutInputs(_layout);
        Redraw();

        // Про «сохранить, чтобы было и у коллег» здесь больше не пишем: размер, поля, поворот и сдвиг
        // теперь не синхронизируются вовсе (ConfigSyncService.SkipSettingsKeys) — они описывают ЭТОТ
        // принтер, и обещать, что считанное с него доедет до соседей, было бы неправдой.
        ShowPrinterFit(fit.Text + "\nЭто настройки данной машины: «Сохранить как настройки по умолчанию» " +
                       "запомнит их здесь, коллегам они не уедут.");
        _host.ShowStatus($"С принтера считано: наклейка {_layout.SizeCaption()} мм, поля {_layout.MarginsCaption()} мм",
            category: NotificationCategory.SettingsChanged);
    }

    private void ShowPrinterFit(string text)
    {
        PrinterFitText.Text = text;
        PrinterFitText.Visibility = Visibility.Visible;
    }

    private void SaveLayout_Click(object sender, RoutedEventArgs e)
    {
        _layout.SaveTo(_services.Cfg);
        _services.Cfg.SetInstructionLabelFormat(ReadTag(LinkFormatCombo, InstructionLinkFormat.Pdf));
        _host.ShowStatus($"Макет этикетки сохранён: {_layout.SizeCaption()} мм, поля {_layout.MarginsCaption()} мм",
            category: NotificationCategory.SettingsChanged);
    }

    private void ResetLayout_Click(object sender, RoutedEventArgs e)
    {
        _layout = new LabelLayout();
        FillLayoutInputs(_layout);
        Redraw();
        // Отчёт «что считано с принтера» относился к прежним числам — после сброса он врёт.
        PrinterFitText.Visibility = Visibility.Collapsed;
    }

    private void Redraw()
    {
        LabelHost.Content = BuildLabel(out var plan);
        ShowHoleHint();

        // Раскладка сама ужимает то, что не помещается, — значит, обрезанного содержимого не будет
        // ни при каких настройках. Но молчать о том, что напечатается не ровно заказанное, нельзя:
        // человек ставит «сторону QR 85» и должен видеть здесь же, что реально уйдёт 55.
        WarningText.Text = plan.WarningText;
        WarningBox.Visibility = plan.Warnings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var printer = _services.Cfg.LabelPrinter();
        var rotation = _layout.Rotation switch
        {
            LabelRotation.Clockwise90 => " · повёрнута по часовой",
            LabelRotation.CounterClockwise90 => " · повёрнута против часовой",
            _ => "",
        };
        PrinterText.Text = (string.IsNullOrWhiteSpace(printer) ? "Принтер: по умолчанию" : $"Принтер: {printer}")
                           + $" · этикетка {_layout.SizeCaption()} мм · поля {_layout.MarginsCaption()} мм"
                           + $" · QR {Num(plan.Qr.W)} мм" + rotation
                           + " · сменить принтер — Настройки → Печать";
    }

    /// <summary>Как именно ляжет подпись в центре кода. В предпросмотре она мелкая, и разбиение на
    /// строки на глаз читается плохо — а от него зависит, влезет подпись или выродится в точки.</summary>
    private void ShowHoleHint()
    {
        var hole = _layout.EffectiveHoleText();
        if (hole.Length == 0)
        {
            HoleHintText.Text = _layout.FancyQr
                ? "Пусто — код печатается сплошным, без окошка."
                : "У классического кода окошка в центре нет.";
            return;
        }

        var lines = QrHoleText.Wrap(hole);
        HoleHintText.Text = lines.Count == 1
            ? "Печатается одной строкой."
            : $"Печатается в {lines.Count} строки: {string.Join(" / ", lines)}";
    }

    /// <summary>«ИНСТ» в окошке кода — не украшение: наклейки на шкафу оказываются рядом (паспорт,
    /// ОТК, инструкция), и по одному взгляду должно быть понятно, куда ведёт именно эта.</summary>
    private FrameworkElement BuildLabel() => BuildLabel(out _);

    private FrameworkElement BuildLabel(out LabelPlan plan) =>
        LabelPrinter.BuildLabel(_layout, _qrContent, _title, _subtitle, _qrContent, _layout.EffectiveHoleText(), out plan);

    // ── Содержимое кода ──────────────────────────────────────────────────────

    /// <summary>Что зашить в QR и как это объяснить человеку. Ссылка считается от корня диска
    /// прошивок: относительный путь файла инструкции надо брать от него, иначе адрес соберётся с
    /// чужим хвостом.
    ///
    /// <b>Сборку содержимого делает ядро</b> (<see cref="FirmwareQrCodes.Build"/>) — здесь остаётся
    /// только объяснение словами. Раньше правило «сначала веб-ссылка, иначе сетевой путь» жило
    /// прямо тут; теперь по нему же заполняется таблица сохранённых кодов, и две реализации одного
    /// правила разошлись бы ровно в том месте, где наклейка из базы перестала бы совпадать с
    /// наклейкой с живого диска.
    ///
    /// <b>Сохранённый код.</b> При известном номере версии содержимое проходит через
    /// <see cref="FirmwareQrSweep.Ensure"/>: ответ тот же, но попутно обновляется строка в
    /// <c>fw_qr_codes</c>, а если диска под рукой нет (резолвер документа вернул пусто), берётся
    /// посчитанное заранее — ровно ради этого таблица и заведена. Номер версии неизвестен (0) —
    /// считаем на месте, записывать нечего и некуда.</summary>
    private static (string Content, string Explanation) ResolveQrContent(AppServices services, string? file,
        int fwVersionId, string instructionRecordPath)
    {
        var baseUrl = services.InstructionBaseUrl();
        var root = services.InstructionRoot();
        var translit = services.Cfg.Translit();

        // Ссылка обязана совпасть с тем, что реально ляжет на хостинг, причём в двух местах сразу:
        // справочник написаний тот же (см. TranslitMap), и расширение — тоже итоговое. Инструкция в
        // формате Word уезжает туда собранным PDF (см. InstructionPublisher), и наклейка, ведущая на
        // .docx, вела бы в пустоту — при том что напечатана и наклеена она обычно раньше, чем кто-то
        // это заметит. Обе тонкости живут внутри FirmwareQrCodes.Build.
        // Test IDs do not identify rows in the ordinary database. Never reuse or write its QR ledger.
        var useLedger = fwVersionId > 0 && !services.IsInstructionTestProfile();
        var payload = useLedger
            ? FirmwareQrSweep.Ensure(services.Db, fwVersionId, syncId: "", sourcePath: file ?? "",
                instructionPath: instructionRecordPath, options: QrOptions(services), toUnc: ToUnc)
            : FirmwareQrCodes.Build(
                new FirmwareQrCodes.Inputs(file ?? "", instructionRecordPath, baseUrl, root, translit.Signature),
                translit, ToUnc);

        if (payload.HasContent)
        {
            if (payload.Kind == FirmwareQrCodes.PayloadKind.Url) return (payload.Content, $"В QR: {payload.Content}");

            var why = string.IsNullOrWhiteSpace(baseUrl)
                ? "Веб-адрес диска инструкций не задан (Настройки → Печать), поэтому в QR — сетевой путь: с компьютера откроется, с телефона нет."
                : "Файл лежит вне настроенного диска инструкций, поэтому в QR — сетевой путь, а не ссылка.";
            return (payload.Content, $"{why}\nВ QR: {payload.Content}");
        }

        // ⚠️ ТОЛЬКО БЕТА. Сюда попадают, когда построить ссылку не из чего ПРЯМО СЕЙЧАС: документа
        // не нашли (диск отвалился) и у версии не записан путь. Последнее, что мы про эту версию
        // знали, всё равно лежит в базе — и это ровно то, ради чего таблица заведена.
        if (useLedger && FirmwareQrSweep.LastKnown(services.Db, fwVersionId) is { Length: > 0 } last)
            return (last, "Сетевой диск сейчас недоступен — показан сохранённый код этой версии.\n"
                          + $"В QR: {last}");

        return ("", "Файл инструкции не найден — печатать нечего.");
    }

    /// <summary>Печать той же этикетки с сохранённым макетом без открытия окна предпросмотра.</summary>
    public static void PrintDirect(AppServices services, IAppHost host, string title, string subtitle,
        string? instructionFile, int fwVersionId = 0, string instructionRecordPath = "")
    {
        try
        {
            var (content, _) = ResolveQrContent(services, instructionFile, fwVersionId, instructionRecordPath);
            var link = InstructionLabelLink.Select(services.Cfg.InstructionLabelFormat(), content, instructionFile,
                services.InstructionS3(), services.InstructionRoot(), services.Cfg.StubLayouts(), subtitle);
            content = link.Content;
            if (string.IsNullOrEmpty(content))
            {
                AppMessageBox.Show("Печатать нечего: файл инструкции не найден.", "QR и этикетка",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (link.Warning is not null)
                AppMessageBox.Show(link.Warning, "QR и этикетка", MessageBoxButton.OK, MessageBoxImage.Warning);
            var layout = LabelLayout.FromConfig(services.Cfg);
            var label = LabelPrinter.BuildLabel(layout, content, title, LabelSubtitle(services, fwVersionId, subtitle), content, layout.EffectiveHoleText(), out _);
            var outcome = LabelPrinter.Print(label, services.Cfg.LabelPrinter(), $"Этикетка — {title}", layout);
            host.ShowStatus(outcome.Message, category: NotificationCategory.UserActions);
            if (!outcome.Ok)
                AppMessageBox.Show(outcome.Message, "QR и этикетка", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            AppMessageBox.Show($"Не удалось отправить QR на печать: {ex.Message}", "QR и этикетка",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Настройки, от которых зависит ссылка, одной записью — чтобы окно и фоновый проход
    /// собирали её из ОДНИХ И ТЕХ ЖЕ значений (см. FirmwareQrSweep.Options).</summary>
    internal static FirmwareQrSweep.Options QrOptions(AppServices services) => new(
        services.InstructionBaseUrl(forLedger: true),
        string.Equals(Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX"), "1", StringComparison.Ordinal)
            ? services.InstructionRoot() : services.Cfg.RootPath(),
        services.Cfg.Translit(),
        LabelLayout.FromConfig(services.Cfg).EffectiveHoleText());

    /// <summary>Локальный путь → сетевой. Ядру этот перевод передаётся функцией: он завязан на
    /// Windows-API подключённых дисков и живёт в приложении.</summary>
    private static string ToUnc(string path) => NetworkPathHelper.TryResolveUnc(path) ?? path;

    /// <summary>Печать уже идёт. Второе нажатие в это время — не второе задание, а то же самое,
    /// повторённое человеком, который не дождался реакции.</summary>
    private bool _printing;

    /// <summary>Сколько кнопка остаётся недоступной ПОСЛЕ печати.
    ///
    /// Жалоба дословно: «нажал на кнопку, так как комп обрабатывал процесс, окно печати сразу не
    /// вылезло — он нажал вторую, и напечаталось 2 этикетки». Между нажатием и появлением окна
    /// печати проходит заметное время, и всё это время кнопка выглядит живой. Пяти секунд хватает,
    /// чтобы человек увидел результат первого нажатия; больше — начнёт мешать тому, кому наклейка
    /// нужна во втором экземпляре.</summary>
    private static readonly TimeSpan PrintCooldown = TimeSpan.FromSeconds(5);

    private void Print_Click(object sender, RoutedEventArgs e)
    {
        // Защёлка на случай, если нажатие уже стояло в очереди ввода, пока окно не отвечало:
        // отключённая кнопка такой клик не получит, но проверка здесь дешевле веры в это.
        if (_printing) return;

        if (string.IsNullOrEmpty(_qrContent))
        {
            AppMessageBox.Show("Печатать нечего: файл инструкции не найден.", "QR и этикетка",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _printing = true;
        PrintBtn.IsEnabled = false;

        if (_formatWarning is not null)
            AppMessageBox.Show(_formatWarning, "QR и этикетка", MessageBoxButton.OK, MessageBoxImage.Warning);

        // Печать идёт синхронно и держит поток интерфейса, поэтому отложенным вызовом даём окну
        // перерисоваться: иначе человек не увидит, что кнопка погасла, и это и есть та самая
        // причина второго нажатия.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                // Печатаем СВЕЖИЙ визуал, а не тот, что показан в окне: показанный уже «занят»
                // деревом предпросмотра, и печать чужого визуального родителя в WPF не работает.
                var outcome = LabelPrinter.Print(BuildLabel(), _services.Cfg.LabelPrinter(),
                    $"Этикетка — {_title}", _layout);
                _lastPrintOk = outcome.Ok;
                _host.ShowStatus(outcome.Message, category: NotificationCategory.UserActions);
                ShowPrintState(outcome);
                if (!outcome.Ok)
                    AppMessageBox.Show(outcome.Message, "QR и этикетка", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                ReleasePrintLockAfterCooldown();
                CloseAfterPrintIfAsked();
            }
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>Закрыть окно само, если человек так настроил (Настройки → Печать).
    ///
    /// Закрываем с задержкой, а не мгновенно: на экране должна успеть мелькнуть строка «отправлено
    /// на такую-то очередь». Окно, исчезающее в ту же секунду, выглядит как сбой, а не как
    /// выполненная работа — и человек жмёт печать ещё раз, то есть мы вернули бы ровно ту беду, от
    /// которой только что защитились.
    ///
    /// Неудачную печать не закрываем НИКОГДА: там на экране причина отказа, и уносить её — значит
    /// оставить человека с вопросом «почему не напечаталось» и без единой подсказки.</summary>
    private void CloseAfterPrintIfAsked()
    {
        if (!_services.Cfg.LabelPrintAutoClose()) return;
        if (!_lastPrintOk) return;

        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (IsLoaded) Close();
        };
        timer.Start();
    }

    /// <summary>Чем кончилась последняя печать — нужно закрытию по настройке (см. выше).</summary>
    private bool _lastPrintOk;

    /// <summary>Вернуть кнопку в строй не сразу, а переждав <see cref="PrintCooldown"/>: задание уже
    /// у спулера, но бумага ещё не выехала, и именно в этот промежуток жмут второй раз.</summary>
    private void ReleasePrintLockAfterCooldown()
    {
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = PrintCooldown };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _printing = false;
            // Окно могло закрыться, пока ждали, — тогда трогать кнопку уже нечего.
            if (IsLoaded) PrintBtn.IsEnabled = true;
        };
        timer.Start();
    }

    /// <summary>Ответ на «нажал печать — и ничего не произошло».
    ///
    /// Формулировка намеренно осторожная: WPF отдаёт задание спулеру и возвращается, бумага может
    /// не выехать (принтер выключен, кончилась лента). Писать «напечатано» значило бы врать, поэтому
    /// пишем «отправлено на &lt;очередь&gt;». Счётчик повторов нужен потому, что без принтера перед
    /// глазами люди жмут кнопку ещё раз, а потом получают стопку наклеек.
    ///
    /// Ответ даётся ДВАЖДЫ и по-разному. Плашка поверх окна — для того, кто смотрит в окно; она
    /// крупная, по центру и гаснет сама. Позеленевшая кнопка — для того, кто уже отвернулся к
    /// принтеру и вернулся взглядом через секунду. Прежняя подпись в ряду кнопок не годилась ни
    /// тому, ни другому: в узком окне она вылезала за край, а замечали её редко.</summary>
    private void ShowPrintState(LabelPrinter.PrintOutcome outcome)
    {
        if (!outcome.Ok)
        {
            _printCount = 0;
            ShowToast("Не ушло на принтер", outcome.Message, ok: false);
            return;
        }

        _printCount++;
        var where = string.IsNullOrWhiteSpace(outcome.Printer) ? "" : $"на «{outcome.Printer}»";
        var again = _printCount > 1 ? $" · уже {_printCount}-й раз" : "";
        ShowToast("Отправлено на принтер",
            $"{where}{(where.Length > 0 ? " · " : "")}{DateTime.Now:HH:mm:ss}{again}", ok: true);
        FlashPrintButton();
    }

    /// <summary>Показать плашку и погасить её через пару секунд.
    ///
    /// Таймер один на окно и перезапускается: если нажать «Печать» дважды подряд, вторая плашка не
    /// должна гаснуть по таймеру первой — иначе второй ответ мигнёт и исчезнет, и это будет выглядеть
    /// хуже, чем отсутствие ответа.</summary>
    private void ShowToast(string title, string detail, bool ok)
    {
        PrintToastTitle.Text = title;
        PrintToastTitle.SetResourceReference(ForegroundProperty, ok ? "SuccessBrush" : "ErrorBrush");
        PrintToastDetail.Text = detail;
        PrintToast.Visibility = Visibility.Visible;
        PrintToast.Opacity = 1;
        PrintToastBar.Value = 100;

        _toastTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ToastStepMs) };
        _toastTimer.Tick -= ToastTick;
        _toastTimer.Tick += ToastTick;
        _toastLeftMs = ToastTotalMs;
        _toastTimer.Start();
    }

    private void ToastTick(object? sender, EventArgs e)
    {
        _toastLeftMs -= ToastStepMs;
        if (_toastLeftMs <= 0)
        {
            _toastTimer?.Stop();
            PrintToast.Visibility = Visibility.Collapsed;
            PrintToast.Opacity = 0;
            return;
        }

        PrintToastBar.Value = 100.0 * _toastLeftMs / ToastTotalMs;
        // Гасим плавно только в конце: мигание с первой же миллисекунды читается как сбой отрисовки.
        if (_toastLeftMs < 500) PrintToast.Opacity = _toastLeftMs / 500.0;
    }

    /// <summary>Кнопка зеленеет на пару секунд и возвращается к своему обычному виду.
    ///
    /// Фон задаётся локально и потом СНИМАЕТСЯ (ClearValue), а не возвращается «нужным» цветом:
    /// цвет кнопки задаёт тема, и запомненное здесь значение после смены темы было бы чужим.</summary>
    private void FlashPrintButton()
    {
        PrintBtn.SetResourceReference(BackgroundProperty, "SuccessBrush");
        _flashTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _flashTimer.Tick -= FlashTick;
        _flashTimer.Tick += FlashTick;
        _flashTimer.Stop();
        _flashTimer.Start();
    }

    private void FlashTick(object? sender, EventArgs e)
    {
        _flashTimer?.Stop();
        PrintBtn.ClearValue(BackgroundProperty);
    }

    private void CopyLink_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_qrContent)) return;
        // Буфер обмена может быть занят другим приложением — ClipboardSafe повторит попытку, а
        // молчаливый отказ здесь не повод показывать окно ошибки.
        Services.ClipboardSafe.TrySetTextWithNote(_qrContent, this, _host, "Ссылка скопирована");
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>Открыть окно для конкретной прошивки. Файл инструкции ищется тем же резолвером, что и
    /// пункты «открыть/печать инструкции» на карточке — QR обязан вести на тот же документ.</summary>
    public static void ShowFor(Window? owner, AppServices services, IAppHost host,
        string title, string subtitle, string? instructionFile, int fwVersionId = 0,
        string instructionRecordPath = "")
    {
        var dlg = new InstructionLabelWindow(services, host, title, subtitle, instructionFile,
            fwVersionId, instructionRecordPath) { Owner = owner };
        dlg.ShowDialog();
    }
}
