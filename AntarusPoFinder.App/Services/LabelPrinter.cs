using System.IO;
using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AntarusPoFinder.Core.Services;
using QRCoder;

namespace AntarusPoFinder.App.Services;

/// <summary>Печать этикетки с QR-кодом на принтер этикеток.
///
/// Почему не «отправить файл на печать ассоциацией», как это делается с PDF инструкции: этикетки нет
/// как файла — её надо СОБРАТЬ (QR + подписи) под конкретный размер наклейки. WPF это умеет напрямую:
/// собранный визуал печатается PrintDialog.PrintVisual, а размер задаётся в миллиметрах и переводится
/// в аппаратно-независимые единицы (мм × 96 / 25.4). Никаких внешних библиотек для этого не нужно.
///
/// Принтер выбирается по ИМЕНИ из настроек (per-machine): пусто — принтер Windows по умолчанию.
/// Неизвестное имя (принтер отключили/переименовали) не должно ронять печать: молча падаем на
/// принтер по умолчанию, вызывающий сообщает об этом человеку.</summary>
public static class LabelPrinter
{
    /// <summary>Миллиметры в аппаратно-независимые единицы WPF (1/96 дюйма).</summary>
    public static double MmToDiu(double mm) => mm * 96.0 / 25.4;

    public static BitmapSource MakeQr(string content, int pixelsPerModule = 12)
    {
        var data = new QRCodeGenerator().CreateQrCode(content, QRCodeGenerator.ECCLevel.Q);
        var bytes = new PngByteQRCode(data).GetGraphic(pixelsPerModule);
        var bmp = new BitmapImage();
        using var ms = new MemoryStream(bytes);
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    /// <summary>Пункты типографские в единицы WPF (1 pt = 1/72 дюйма, DIU = 1/96).</summary>
    public static double PtToDiu(double pt) => pt * 96.0 / 72.0;

    /// <summary>Шрифт этикетки задаётся ЯВНО: визуал собирается вне окна, и наследовать ему шрифт
    /// не от кого — а расчёт компоновки считает ширину символов именно для этой гарнитуры.</summary>
    private static readonly FontFamily LabelFont = new("Segoe UI");

    /// <summary>Сама этикетка. Верстается на белом фоне и чёрным текстом ЯВНО, без ресурсов темы:
    /// печатается она на бумагу, и в тёмной теме приложения этикетка иначе ушла бы на принтер белым
    /// по чёрному.
    ///
    /// <b>Здесь ничего не решается.</b> Где что лежит и каким кеглем печатается — считает
    /// <see cref="LabelPlanner"/> в Core; этот метод только раскладывает элементы по готовым
    /// прямоугольникам. Раньше вёрстку делал WPF-Grid со звёздочными строками, а размер кода
    /// считался отдельной формулой, которая про рамку, отступы и настоящую высоту блока ссылки не
    /// знала — отсюда «увеличил QR, обрезался текст; убрал сдвиг, обрезан QR». Теперь расчёт один и
    /// тот же и для предпросмотра, и для принтера, и он проверяется тестами без окна.
    ///
    /// <paramref name="holeText"/> — короткая подпись в окошке по центру кода (обычно «РЭ»); пусто
    /// — окна нет.</summary>
    public static FrameworkElement BuildLabel(LabelLayout layout, string qrContent,
        string title, string subtitle, string caption, string holeText = "") =>
        BuildLabel(layout, qrContent, title, subtitle, caption, holeText, out _);

    /// <summary>То же самое, но отдаёт и саму раскладку — окну предпросмотра нужны её предупреждения
    /// («сторона QR уменьшена», «кегль ссылки уменьшен»): настройку мы не запрещаем, но и молчать о
    /// том, что напечатается не ровно заказанное, не имеем права.</summary>
    public static FrameworkElement BuildLabel(LabelLayout layout, string qrContent,
        string title, string subtitle, string caption, string holeText, out LabelPlan plan)
    {
        var physical = layout.Clamped();
        var element = BuildDesign(physical, qrContent, title, subtitle, caption, holeText, out plan);
        return Rotate(element, physical);
    }

    /// <summary>Кладёт готовый макет на наклейку с поворотом — для рулонных принтеров, где наклейка
    /// едет узкой стороной вперёд (см. <see cref="LabelRotation"/>). Сама компоновка про поворот не
    /// знает: она посчитана на перевёрнутой стороне, а здесь её просто разворачивают целиком, вместе
    /// с рамкой и кодом. Внешний холст — всегда физический размер наклейки: именно он и уходит в
    /// задание печати (см. <see cref="LabelPrintJob"/>).</summary>
    private static FrameworkElement Rotate(FrameworkElement design, LabelLayout physical)
    {
        if (physical.Rotation == LabelRotation.None) return design;

        var w = MmToDiu(physical.WidthMm);
        var h = MmToDiu(physical.HeightMm);
        var transform = new TransformGroup();
        transform.Children.Add(new RotateTransform(physical.Rotation == LabelRotation.Clockwise90 ? 90 : -90));
        transform.Children.Add(physical.Rotation == LabelRotation.Clockwise90
            ? new TranslateTransform(w, 0)
            : new TranslateTransform(0, h));
        design.RenderTransform = transform;

        var page = new Canvas { Width = w, Height = h, Background = Brushes.White, ClipToBounds = true };
        page.Children.Add(design);
        Layout(page, w, h);
        return page;
    }

    private static FrameworkElement BuildDesign(LabelLayout layout, string qrContent,
        string title, string subtitle, string caption, string holeText, out LabelPlan plan)
    {
        var v = layout.ForDesign();
        plan = LabelPlanner.Plan(v, title, subtitle, caption);
        plan = WarnAboutModuleSize(plan, qrContent, v);
        plan = WarnAboutHoleText(plan, qrContent, v, holeText);

        var page = new Canvas
        {
            Width = MmToDiu(v.WidthMm),
            Height = MmToDiu(v.HeightMm),
            Background = Brushes.White,
            // Страховка поверх расчёта: раскладка гарантирует, что всё внутри, но живой текст может
            // оказаться чуть шире оценки — за край этикетки не должно уйти ничего и никогда.
            ClipToBounds = true,
        };

        if (plan.Frame is { } frame) AddFrame(page, frame);
        if (!plan.Qr.IsEmpty) Place(page, BuildQrVisual(v, qrContent, MmToDiu(plan.Qr.W), holeText), plan.Qr);
        if (plan.HasHeadline) Place(page, BuildHeadline(plan, v), plan.Headline);
        if (plan.HasTitle) Place(page, BuildTexts(plan, title, subtitle, v.NoteText), plan.Title);
        if (plan.HasCaption) Place(page, BuildCaption(plan, caption), plan.Caption);

        Layout(page, page.Width, page.Height);
        return page;
    }

    /// <summary>Проверка «возьмёт ли это обычная камера», которую может сделать только App: число
    /// модулей знает лишь тот, кто уже закодировал ссылку, а QRCoder живёт здесь, а не в Core.
    /// Молчать нельзя: код на 20 мм с длинной ссылкой выглядит в предпросмотре нормально, а
    /// телефоном не берётся — ровно та жалоба, из-за которой наклейку и переделывали.</summary>
    private static LabelPlan WarnAboutModuleSize(LabelPlan plan, string qrContent, LabelLayout layout)
    {
        if (plan.Qr.IsEmpty || string.IsNullOrEmpty(qrContent)) return plan;

        int modules;
        try { modules = QrArt.ModuleCountWithQuietZone(qrContent); }
        catch (Exception) { return plan; }

        if (!LabelPlanner.ModulesAreReadable(plan.Qr.W, modules, out var moduleMm))
        {
            var text = $"Клетка кода — {moduleMm:0.00} мм при нужных {LabelPlanner.MinModuleMm:0.0} мм: телефон, скорее всего, " +
                       "его не возьмёт. Увеличьте наклейку или сторону QR, либо сократите ссылку " +
                       "(веб-адрес диска инструкций — на странице «Хранилище»).";
            return Warn(plan, text);
        }

        // «Точки» — единственный вид, где соседние клетки не смыкаются, и на 203 dpi каждая теряет по
        // краю печатную точку. Пока клетка крупная, это только вид; ближе к пределу — уже риск.
        if (layout.Style == QrStyle.Dots && moduleMm < DotsComfortableModuleMm)
            return Warn(plan, $"Вид «точки» при клетке {moduleMm:0.00} мм печатается на грани: точки не смыкаются и " +
                              "на термопринтере теряют по краю. Надёжнее «скруглённый» или код покрупнее.");

        return plan;
    }

    /// <summary>Клетка, ниже которой вид «точки» перестаёт быть просто украшением.</summary>
    private const double DotsComfortableModuleMm = 0.6;

    /// <summary>Подпись в центре кода тоже может выродиться: плашке расти некуда, и слишком длинная
    /// подпись (даже разложенная в три строки) уходит в кегль, который на 203 dpi не разобрать. Молчать
    /// об этом нельзя — увидят это уже на наклеенной этикетке.</summary>
    private static LabelPlan WarnAboutHoleText(LabelPlan plan, string qrContent, LabelLayout layout, string holeText)
    {
        if (plan.Qr.IsEmpty || string.IsNullOrWhiteSpace(holeText) || !layout.FancyQr) return plan;

        int modules;
        try { modules = QrArt.ModuleCountWithQuietZone(qrContent); }
        catch (Exception) { return plan; }
        if (modules <= 0) return plan;

        var step = MmToDiu(plan.Qr.W) / modules;
        var codeSide = (modules - 2 * QrArt.QuietModules) * step;
        var (_, _, inner) = QrArt.HoleGeometry(codeSide, step);
        var pt = QrArt.FitFontSize(Core.Services.QrHoleText.Format(holeText), inner) * 72.0 / 96.0;

        return pt >= MinHolePt
            ? plan
            : Warn(plan, $"Подпись в центре кода печатается кеглем {pt:0.#} пт — на принтере этикеток её будет не " +
                         "разобрать. Сократите подпись или увеличьте сторону кода.");
    }

    /// <summary>Кегль, ниже которого подпись в плашке уже не читается на 203 dpi.</summary>
    private const double MinHolePt = 5;

    private static LabelPlan Warn(LabelPlan plan, string text) =>
        plan with { Warnings = plan.Warnings.Concat(new[] { text }).ToList() };

    /// <summary>Подпись назначения («Руководство по эксплуатации»). Полужирная и во всю ширину — её
    /// задача объяснить наклейку с одного взгляда, до того как человек полезет за телефоном.
    /// Выравнивание задаётся настройкой: по центру наклейка выглядит опрятнее, но там, где подпись
    /// стоит колонкой рядом с кодом, её чаще хотят прижать к тому же краю, что и название.</summary>
    private static FrameworkElement BuildHeadline(LabelPlan plan, LabelLayout layout)
    {
        var block = Text(layout.EffectiveHeadline(), plan.HeadlinePt, bold: true);
        block.TextAlignment = layout.HeadlineAlign switch
        {
            HeadlineAlignment.Left => TextAlignment.Left,
            HeadlineAlignment.Right => TextAlignment.Right,
            _ => TextAlignment.Center,
        };
        block.TextTrimming = TextTrimming.CharacterEllipsis;
        return new Viewbox
        {
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            Child = new StackPanel { Width = MmToDiu(plan.Headline.W), Children = { block } },
        };
    }

    /// <summary>Рамка идёт по границе печатной области, а не по краю этикетки: у самого края её
    /// съедала непечатаемая кромка принтера. Обводка рисуется по центру контура, поэтому
    /// прямоугольник ужимается на её толщину.</summary>
    private static void AddFrame(Canvas page, LabelBox box)
    {
        var t = MmToDiu(LabelPlanner.FrameMm);
        var rect = new System.Windows.Shapes.Rectangle
        {
            Width = Math.Max(0, MmToDiu(box.W) - t),
            Height = Math.Max(0, MmToDiu(box.H) - t),
            Stroke = Brushes.Black,
            StrokeThickness = t,
        };
        Canvas.SetLeft(rect, MmToDiu(box.X) + t / 2);
        Canvas.SetTop(rect, MmToDiu(box.Y) + t / 2);
        page.Children.Add(rect);
    }

    /// <summary>Заголовок и подзаголовок в отведённом прямоугольнике. Кегль уже подобран расчётом;
    /// Viewbox поверх него — вторая линия обороны: если настоящий текст всё-таки оказался выше
    /// оценки, он ужмётся целиком, а не обрежется по нижней строке.</summary>
    private static FrameworkElement BuildTexts(LabelPlan plan, string title, string subtitle, string note)
    {
        var stack = new StackPanel { Width = MmToDiu(plan.Title.W) };
        if (!string.IsNullOrWhiteSpace(title)) stack.Children.Add(Text(title, plan.TitlePt, bold: true));
        // Своя строка человека идёт после версии тем же кеглем — место под неё отвела раскладка
        // (LabelPlanner.TextBlockHeightMm), здесь только раскладывается.
        var gap = new Thickness(0, MmToDiu(LabelPlanner.CaptionGapMm), 0, 0);
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            // Узкая этикетка: уменьшаем весь блок номера, не разрезая дату или SN.
            var version = Text(subtitle, plan.SubtitlePt, bold: false);
            version.TextWrapping = TextWrapping.NoWrap;
            stack.Children.Add(new Viewbox
            {
                Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left, Margin = gap, Child = version
            });
        }
        if (!string.IsNullOrWhiteSpace(note))
        {
            var extra = Text(note, plan.SubtitlePt, bold: false);
            extra.Margin = gap;
            stack.Children.Add(extra);
        }

        return new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Child = stack };
    }

    /// <summary>Ссылка под кодом. Здесь Viewbox не годится: ужатый адрес на 4 пт всё равно не
    /// прочитать, поэтому лишнее честно отсекается многоточием — расчёт об этом предупреждает.</summary>
    private static FrameworkElement BuildCaption(LabelPlan plan, string caption)
    {
        var text = Text(caption, plan.CaptionPt, bold: false);
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        return new Border { Child = text, ClipToBounds = true };
    }

    private static TextBlock Text(string value, double pt, bool bold) => new()
    {
        Text = value,
        FontFamily = LabelFont,
        FontSize = PtToDiu(pt),
        FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
        Foreground = Brushes.Black,
        TextWrapping = TextWrapping.Wrap,
        // Межстрочный интервал фиксируется тем же коэффициентом, по которому считалась высота блока
        // в LabelPlanner: иначе расчёт и отрисовка разъедутся ровно на разницу интервалов.
        LineHeight = PtToDiu(pt) * 1.25,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
    };

    /// <summary>Поставить элемент точно в прямоугольник раскладки (миллиметры → единицы WPF).</summary>
    private static void Place(Canvas page, FrameworkElement element, LabelBox box)
    {
        element.Width = MmToDiu(box.W);
        element.Height = MmToDiu(box.H);
        Canvas.SetLeft(element, MmToDiu(box.X));
        Canvas.SetTop(element, MmToDiu(box.Y));
        page.Children.Add(element);
    }

    /// <summary>Код внутри этикетки: рисованный (см. <see cref="QrArt"/>) или обычная растровая
    /// матрица, если фирменный вид выключили. Растровый вариант оставлен именно как запасной: если
    /// какой-то сканер вдруг заупрямится на скруглённом коде, галочку снимают и печатают привычный.</summary>
    private static FrameworkElement BuildQrVisual(LabelLayout layout, string content, double side, string holeText)
    {
        if (layout.FancyQr) return QrArt.Build(content, side, holeText, layout.Style);

        var image = new Image { Source = MakeQr(content), Width = side, Height = side };
        // Пиксельный QR не должен размываться интерполяцией при печати — иначе телефон его хуже ловит.
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        return image;
    }

    /// <summary>Разметка «вручную»: визуал, который никогда не был на экране, сам себя не измеряет, и
    /// на печать ушёл бы пустым прямоугольником.</summary>
    public static void Layout(FrameworkElement element, double width, double height)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
    }

    /// <summary>Итог отправки на печать. <paramref name="Printer"/> — имя очереди, в которую
    /// задание реально ушло (не то, что записано в настройках: если настроенный принтер не
    /// найден, задание уходит в принтер по умолчанию, и человеку важно увидеть именно это).
    /// Пусто, когда очередь определить не удалось.</summary>
    public sealed record PrintOutcome(bool Ok, string Message, string Printer = "");

    /// <summary>Печать без диалога выбора принтера: наладчику незачем каждый раз подтверждать окно —
    /// принтер задан в Настройки → Печать. Возврат — что сказать человеку в статус-строке.
    ///
    /// <b>Задание описывается целиком</b> — лист ровно в наклейку, одна копия, одна страница на лист,
    /// односторонняя. Почему это обязательно и откуда бралась лишняя пустая наклейка — разобрано в
    /// <see cref="LabelPrintJob"/>.</summary>
    public static PrintOutcome Print(FrameworkElement label, string printerName, string jobName,
        LabelLayout layout)
    {
        try
        {
            var dlg = new PrintDialog();
            var note = "";
            if (!string.IsNullOrWhiteSpace(printerName))
            {
                var queue = TryFindQueue(printerName);
                if (queue is not null) dlg.PrintQueue = queue;
                else note = $" (принтер «{printerName}» не найден — печать на принтер по умолчанию)";
            }

            if (DescribeJob(dlg.PrintQueue, LabelPrintJob.SheetFor(layout)) is { } ticket) dlg.PrintTicket = ticket;

            dlg.PrintVisual(label, jobName);
            // Имя очереди читаем ПОСЛЕ настройки диалога: к этому моменту тут либо выбранный
            // принтер, либо подставленный системой по умолчанию. Печать в WPF асинхронна —
            // «напечаталось» мы знать не можем, только «ушло в очередь», так и говорим.
            var queueName = SafeQueueName(dlg);
            var where = string.IsNullOrWhiteSpace(queueName) ? "" : $" на «{queueName}»";
            return new PrintOutcome(true, $"Этикетка отправлена{where}{note}", queueName);
        }
        catch (Exception ex)
        {
            return new PrintOutcome(false, $"Не удалось напечатать: {ex.Message}");
        }
    }

    /// <summary>Имя очереди печати из диалога. Обращение к <c>PrintQueue</c> лезет в спулер и умеет
    /// бросать, если очередь пропала между выбором и печатью, — для подписи под кнопкой это не повод
    /// превращать удачную печать в ошибку.</summary>
    private static string SafeQueueName(PrintDialog dlg)
    {
        try { return dlg.PrintQueue?.FullName ?? ""; }
        catch { return ""; }
    }

    /// <summary>Тикет задания под конкретную наклейку. Строится поверх ТЕКУЩИХ настроек очереди
    /// (перечитанных — см. PrinterPageProbe про заводской снимок), чтобы не сбить человеку лоток,
    /// плотность и скорость печати, и переопределяет только то, что относится к листу и к числу
    /// оттисков.
    ///
    /// Драйвер проверяет заказ сам (<see cref="PrintQueue.MergeAndValidatePrintTicket"/>): принтеру,
    /// который такой лист не умеет, спорить с нами не придётся — он подставит ближайший поддерживаемый.
    /// Не вышло вовсе (нет очереди, драйвер отказал) — печатаем как раньше, без тикета: лучше
    /// этикетка с прежней болячкой, чем несостоявшаяся печать.</summary>
    private static PrintTicket? DescribeJob(PrintQueue? queue, LabelSheet sheet)
    {
        if (queue is null) return null;
        try
        {
            // Очередь по умолчанию сюда приходит не через TryFindQueue и потому не перечитана — а
            // тикет задания собирается поверх настроек человека (см. PrinterPageProbe про снимок).
            try { queue.Refresh(); } catch (Exception) { /* нет прав перечитать — берём что есть */ }

            var straight = Validate(queue, sheet.WidthDiu, sheet.HeightDiu, PageOrientation.Portrait);
            if (straight is null || Matches(straight, sheet.WidthDiu, sheet.HeightDiu)) return straight;

            // Наклейка шире, чем выше, а драйвер описывает бумагу только «по-книжному» и вернул
            // стороны переставленными. Тогда тот же лист заказывается вторым законным способом:
            // бумага книжная, а разворачивает её ориентация. Не помогло и это — печатаем с тем, что
            // драйвер согласовал: хуже прежнего (когда лист не задавался вовсе) точно не будет.
            return Validate(queue, sheet.HeightDiu, sheet.WidthDiu, PageOrientation.Landscape) ?? straight;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static PrintTicket? Validate(PrintQueue queue, double widthDiu, double heightDiu,
        PageOrientation orientation)
    {
        var wanted = new PrintTicket
        {
            PageMediaSize = new PageMediaSize(widthDiu, heightDiu),
            PageOrientation = orientation,
            // Двустороннюю и «две страницы на лист» в тикет очереди кладёт печать паспорта и
            // инструкции (см. DuplexPrinting) и возвращает обратно лишь после того, как очередь
            // опустеет. Этикетка, напечатанная в это окно, наследовала их — и печаталась то
            // половинкой, то с пустым оборотом.
            PagesPerSheet = LabelPrintJob.Pages,
            Duplexing = Duplexing.OneSided,
            CopyCount = 1,
            PageScalingFactor = 100,
        };

        return queue.MergeAndValidatePrintTicket(queue.UserPrintTicket, wanted).ValidatedPrintTicket;
    }

    /// <summary>Согласился ли драйвер печатать ровно тот лист, что мы заказали. Полмиллиметра —
    /// допуск на округление: размер бумаги идёт в схему печати целыми микронами.</summary>
    private static bool Matches(PrintTicket ticket, double widthDiu, double heightDiu)
    {
        if (ticket.PageMediaSize is not { Width: { } w, Height: { } h }) return true;
        var tolerance = MmToDiu(0.5);
        return Math.Abs(w - widthDiu) < tolerance && Math.Abs(h - heightDiu) < tolerance;
    }

    /// <summary>Имена принтеров, установленных на этой машине. Пустой список — служба печати
    /// недоступна; окно настроек в этом случае просто оставляет «принтер по умолчанию».</summary>
    public static string[] InstalledPrinters()
    {
        try
        {
            using var server = new LocalPrintServer();
            var queues = server.GetPrintQueues(new[] { EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections });
            var names = new System.Collections.Generic.List<string>();
            foreach (var q in queues)
            {
                names.Add(q.Name);
                q.Dispose();
            }
            return names.ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>Сервер печати здесь СОЗНАТЕЛЬНО не оборачивается в using, в отличие от
    /// <see cref="InstalledPrinters"/>: там наружу уходят только строки, а здесь — сама очередь, и
    /// живёт она лишь пока жив её сервер. Освободив сервер, мы вернули бы очередь, на которой
    /// PrintVisual падает, — то есть печать на ЯВНО ВЫБРАННЫЙ принтер не работала бы вовсе.</summary>
    private static PrintQueue? TryFindQueue(string name)
    {
        try
        {
            var server = new LocalPrintServer();
            foreach (var q in server.GetPrintQueues(new[] { EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections }))
            {
                if (!string.Equals(q.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    q.Dispose();
                    continue;
                }

                // Перечитываем очередь: до Refresh она отдаёт настройки из снимка перечисления, то
                // есть заводские, а не выставленные человеком (подробно — в PrinterPageProbe). Тикет
                // задания собирается поверх них, и без этого печать шла бы мимо настроек принтера.
                try { q.Refresh(); } catch (Exception) { /* нет прав перечитать — печатаем как есть */ }
                return q;
            }
        }
        catch (Exception)
        {
            // Служба печати недоступна — вызывающий напечатает на принтер по умолчанию.
        }
        return null;
    }
}
