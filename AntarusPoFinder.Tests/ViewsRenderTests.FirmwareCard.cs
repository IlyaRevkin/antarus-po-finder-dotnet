using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void FirmwareCard_OpcShowsDatedVersionAndModerationMarkers(string theme)
    {
        Ui.Run(() =>
        {
            const string raw = "3.0.0004.0039.20260818_1020";
            var row = new FwVersionRecord { VersionRaw = raw, SubtypeName = "ТГР", CtrlName = "SMH4",
                IsOpc = true, RequestNum = "47137", CabinetSn = "77889" };
            var pending = new FwVersionRecord { VersionRaw = raw, IsOpc = true, RequestNum = "12345", CabinetSn = "54321" };
            var card = ThemedFirmwareCard(null, theme);
            card.Configure(SearchService.ToHierarchyResult(row, moderationVersions: [pending]), new FirmwareCardFlags());
            var bitmap = RenderFirmwareCard(card, 420);
            Assert.True(card.NameLabel.ActualWidth > 100);
            Assert.Equal(raw + "_(47137)_SN77889", card.VersionLabel.Text);
            Assert.Contains(card.VersionLabel.Text, card.VersionLabel.ToolTip.ToString());
            Assert.Contains(raw + "_(12345)_SN54321", card.ModerationVersionsLabel.Text);
            if (Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_RENDER_DIR") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(Path.Combine(directory, $"{theme}-opc.png"));
                encoder.Save(output);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirmwareCard_FirstPixelNeverShowsLoaderActions(bool compact)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetDesignExperimentEnabled(DesignExperiments.FirmwareCard.CompactLayout, compact);
            var card = ThemedFirmwareCard(cfg, "Light");
            card.Configure(FirmwareRenderResult("Pixel"), new FirmwareCardFlags
            {
                SupportsLoader = true, HasLfs = true, HasPsl = true, HasPlcFile = true,
                PlcOpenExtension = ".psl"
            });
            RenderFirmwareCard(card, 520);
            var buttons = FirmwareActionButtons(card);
            Assert.DoesNotContain(buttons, b => Equals(b.Content, "Загрузить в ПЛК") ||
                Equals(b.Content, "Проверить связь с ПЛК") || Equals(b.Content, "ПЛК ▾") || Equals(b.Content, "▾"));
            Assert.Contains(buttons, b => Equals(b.Content, "Открыть проект (PSL)"));
            Assert.DoesNotContain(buttons, b => Equals(b.Content, "Удалённая помощь"));
            Assert.Equal(Visibility.Visible, card.BugIcon.Visibility);
        });
    }

    [Theory]
    [InlineData("Light", false)]
    [InlineData("Light", true)]
    [InlineData("Dark", false)]
    [InlineData("Dark", true)]
    public void FirmwareCard_ModerationBadgeMatchesDatabaseQueue(string theme, bool compact)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetDesignExperimentEnabled(DesignExperiments.FirmwareCard.CompactLayout, compact);
            var group = db.GetAllEquipmentGroups().First(g => g.Name == "НГР");
            var sub = db.GetSubtypesForGroup(group.Id!.Value).First(s => s.Name == "XL");
            var ctrl = db.GetAllModifications().First(m => m.ControllerName == "SMH4").ControllerId;
            var card = ThemedFirmwareCard(cfg, theme);

            int Add(int sw, bool released = false)
            {
                var id = db.AddFwVersion(new FwVersionRecord
                {
                    SubtypeId = sub.Id!.Value, ControllerId = ctrl, HwVersion = 1, SwVersion = sw,
                    VersionRaw = FwVersionNumber.Build(2, 1, 1, sw, includeDate: false).Raw,
                });
                if (released) db.MarkFwVersionReleased(id);
                return id;
            }

            void Check(bool standalone, int inlineCount, int queueCount)
            {
                var result = Assert.Single(SearchService.Search(db, "XL"));
                Assert.Equal(standalone, result.IsOnModeration);
                Assert.Equal(inlineCount, result.ModerationVersions.Count);
                var queue = db.GetModerationQueue();
                Assert.Equal(queueCount, queue.Count);
                Assert.Equal(queue.Count, db.GetUnreleasedFwVersionsCount());
                Assert.All(result.ModerationVersions, v =>
                    Assert.Contains(queue.SelectMany(g => g.Records), r => r.VersionRaw == v));
                card.Configure(result, new FirmwareCardFlags());
                RenderFirmwareCard(card, 520);
                Assert.Equal(queueCount > 0 ? Visibility.Visible : Visibility.Collapsed,
                    card.ModerationPanel.Visibility);
                Assert.Equal(inlineCount > 0 ? Visibility.Visible : Visibility.Collapsed,
                    card.ModerationVersionsLabel.Visibility);
                Assert.Equal(string.Join("\n", result.ModerationVersions.Select(v => $"на модерации: v{v}")),
                    card.ModerationVersionsLabel.Text);
            }

            Add(1);
            Check(standalone: true, inlineCount: 0, queueCount: 1);
            Add(2, released: true);
            Check(standalone: false, inlineCount: 0, queueCount: 0);
            Add(3);
            Check(standalone: false, inlineCount: 1, queueCount: 1);
            var latest = Add(4);
            Check(standalone: false, inlineCount: 1, queueCount: 1);
            db.ReleaseModerationGroup(new[] { latest });
            Check(standalone: false, inlineCount: 0, queueCount: 0);
        });
    }

    public static IEnumerable<object[]> FirmwareCardLayouts()
    {
        foreach (var theme in new[] { "Light", "Dark" })
        foreach (var enabled in new[] { false, true })
        foreach (var scenario in new[] { "LFS", "PSL", "Empty", "Scanning", "Pixel", "NoAutomation", "Kinco" })
            yield return new object[] { theme, enabled, scenario };
    }

    [Theory]
    [MemberData(nameof(FirmwareCardLayouts))]
    public void FirmwareCard_Experiment_RendersLayoutsAndPreservesCommands(string theme, bool enabled, string scenario)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetDesignExperimentEnabled(DesignExperiments.FirmwareCard.CompactLayout, enabled);
            var compact = enabled;
            var flags = new FirmwareCardFlags
            {
                SupportsLoader = scenario is not ("Pixel" or "Kinco"),
                IsSegnetics = scenario != "Kinco",
                HasLfs = scenario is "LFS" or "NoAutomation" or "Scanning",
                HasPsl = scenario is "LFS" or "PSL" or "Pixel" or "NoAutomation",
                HasPlcFile = scenario == "Kinco",
                DiskScanPending = scenario == "Scanning",
                LoaderConnected = scenario != "NoAutomation",
                PlcOpenExtension = scenario is "PSL" or "Pixel" ? ".psl" : ".lfs",
                HasHmi = true, HasParams = true, HasStoredQr = true,
                QrInstructionIconOnly = scenario != "Empty", CanEditTags = true,
                TagsPending = true, DiskMissing = scenario == "Empty",
                ConnectionMode = "usb", ConnectionHint = "TCP/SSH: 192.168.10.50",
                ReplacementNote = "Пересобрано наладчиком, проверьте совместимость перед загрузкой.",
            };
            var card = ThemedFirmwareCard(cfg, theme);
            card.Configure(FirmwareRenderResult(scenario is "Pixel" or "Kinco" ? scenario : "SMH5"), flags);
            var image = RenderFirmwareCard(card, 520);
            var buttons = FirmwareActionButtons(card);
            var decision = FirmwareCardActions.Decide(flags.HasLfs, flags.HasPsl, flags.HasPlcFile,
                flags.SupportsLoader, flags.DiskScanPending);
            Assert.Equal(decision.ShowLoad, buttons.Any(b => Equals(b.Content, "Загрузить в ПЛК")));
            Assert.Equal(decision.ShowOpen, buttons.Any(b => b.Content is string s && s.StartsWith("Открыть прошивку ПЛК") || Equals(b.Content, "Открыть проект (PSL)")));
            Assert.Equal(!compact, buttons.Any(b => Equals(b.Content, "Теги")));
            Assert.Equal(!compact && flags.SupportsLoader, buttons.Any(b => Equals(b.Content, "Проверить связь с ПЛК")));
            Assert.Equal(compact && flags.SupportsLoader && !decision.ShowLoad, buttons.Any(b => Equals(b.Content, "ПЛК ▾")));
            Assert.Equal(flags.SupportsLoader && (compact || decision.ShowLoad) ? 1 : 0,
                buttons.Count(b => Equals(b.Content, "▾") || Equals(b.Content, "ПЛК ▾")));
            Assert.Equal(compact, FirmwareMenuButtons(card).Any(b => Equals(b.Content, "Изменить теги…")));
            Assert.Contains(FirmwareMenuButtons(card), b => Equals(b.Content, "Модерация прошивки"));
            Assert.Equal(Visibility.Visible, card.SourceNameLabel.Visibility);
            Assert.StartsWith("Исходное название: ", card.SourceNameLabel.Text);
            Assert.DoesNotContain("HW:", card.CompatibilityLabel.Text);
            Assert.Equal(compact ? Visibility.Visible : Visibility.Collapsed, card.CompatibilityLabel.Visibility);
            Assert.Equal(compact ? Visibility.Visible : Visibility.Collapsed, card.ReplacementLabel.Visibility);
            Assert.Equal(Visibility.Visible, card.TagsPendingLabel.Visibility);
            Assert.Equal(Visibility.Visible, card.OpcNumbersLabel.Visibility);
            Assert.Equal(Visibility.Visible, card.ModerationPanel.Visibility);

            var events = new List<string>();
            card.LoaderRequested += (_, _) => events.Add("load");
            card.OpenPlcRequested += (_, _) => events.Add("open");
            card.OpenPslRequested += (_, _) => events.Add("psl");
            card.OpenLfsRequested += (_, _) => events.Add("lfs");
            card.PlcLinkCheckRequested += (_, _) => events.Add("check");
            card.OpenHmiRequested += (_, _) => events.Add("hmi");
            card.ParamsRequested += (_, _) => events.Add("params");
            card.InstructionLabelRequested += (_, _) => events.Add("qr");
            card.PrintInstructionLabelRequested += (_, _) => events.Add("print-qr");
            card.TagsEditRequested += (_, _) => events.Add("tags");
            card.ModerationRequested += (_, _) => events.Add("moderation");
            card.CopyNameRequested += (_, _) => events.Add("copy");
            foreach (var button in buttons.Where(b => b.Content is string s && (s == "Загрузить в ПЛК" || s.StartsWith("Открыть") || s == "Параметры")))
                ClickFirmwareButton(button);
            ClickFirmwareButton(buttons.Single(b => Equals(b.Content, "QR инструкции") || AutomationProperties.GetName(b) == "QR инструкции"));
            var printQr = buttons.Single(b => AutomationProperties.GetName(b) == "Печать QR инструкции");
            ClickFirmwareButton(printQr);
            ClickFirmwareButton(printQr);
            Assert.Single(events, e => e == "print-qr");
            ClickFirmwareButton(compact ? FirmwareMenuButtons(card).Single(b => Equals(b.Content, "Изменить теги…")) : buttons.Single(b => Equals(b.Content, "Теги")));
            ClickFirmwareButton(FirmwareMenuButtons(card).Single(b => Equals(b.Content, "Модерация прошивки")));
            ClickFirmwareButton(card.CopyButton);
            Assert.DoesNotContain(buttons, b => Equals(b.Content, "Удалённая помощь"));
            Assert.Equal(decision.ShowLoad ? 1 : 0, events.Count(e => e == "load"));
            Assert.Equal(decision.ShowOpen ? 1 : 0, events.Count(e => e == "open"));
            foreach (var command in new[] { "hmi", "params", "qr", "tags", "moderation", "copy" })
                Assert.Single(events, e => e == command);

            if (compact)
            {
                var details = card.InfoPopupPanel.Children.OfType<TextBox>().ToArray();
                Assert.NotEmpty(details);
                Assert.All(details, t => Assert.True(t.IsReadOnly));
                foreach (var text in new[] { "Исходное название", "Автор", "Дата загрузки", "Файлы", "Теги" })
                    Assert.Contains(details, t => t.Text.StartsWith(text + ":"));
                if (flags.SupportsLoader)
                {
                    try
                    {
                        OpenFirmwareConnectionMenu(card);
                        var headings = card.ConnectionPanel.Children.OfType<TextBlock>().Select(t => t.Text).ToArray();
                        Assert.Equal(new[] { "ДЕЙСТВИЯ", "ПОДКЛЮЧЕНИЕ" }, headings);
                        var menu = card.ConnectionPanel.Children.OfType<Button>().ToArray();
                        var check = menu.Single(b => Equals(b.Content, "Проверить связь с ПЛК"));
                        Assert.Contains("TCP/SSH", check.ToolTip.ToString());
                        Assert.Contains("USB не проверяется", check.ToolTip.ToString());
                        Assert.Contains(menu, b => Equals(b.Content, "✓  USB"));
                        Assert.True(check.IsEnabled);
                        Render((FrameworkElement)card.ConnectionPopup.Child);
                        ClickFirmwareButton(check);
                        Assert.Single(events, e => e == "check");
                        if (decision.ShowLoad)
                        {
                            if (flags.PlcOpenExtension != ".lfs")
                            {
                                ClickFirmwareButton(menu.Single(b => b.Content is string s && (s.StartsWith("Открыть прошивку ПЛК") || s == "Открыть проект (PSL)")));
                                Assert.Single(events, e => e == "open");
                            }
                            if (flags.HasLfs)
                            {
                                ClickFirmwareButton(menu.Single(b => Equals(b.Content, "Открыть прошивку (LFS)")));
                                Assert.Single(events, e => e == "lfs");
                                Assert.DoesNotContain(FirmwareMenuButtons(card), b => Equals(b.Content, "Открыть прошивку (LFS)"));
                            }
                            if (flags.HasPsl)
                            {
                                ClickFirmwareButton(menu.Single(b => Equals(b.Content, "Открыть проект (PSL)")));
                                Assert.Single(events, e => e == "psl");
                            }
                        }
                    }
                    finally { card.ConnectionPopup.IsOpen = false; }
                }
            }
            // Снимки для ручного просмотра опциональны: обычный тест не пишет в репозиторий.
            if (scenario == "LFS" && Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_RENDER_DIR") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var output = File.Create(Path.Combine(directory, $"{theme}-{(enabled ? "on" : "off")}.png"));
                encoder.Save(output);
            }
        });
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void FirmwareCard_Experiment_OffIsPixelIdenticalAndNarrowActionsWrap(string theme)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            var flags = new FirmwareCardFlags
            {
                SupportsLoader = true, HasLfs = true, HasPsl = true, IsSegnetics = true,
                CanEditTags = true, HasHmi = true, HasParams = true, HasStoredQr = true,
                PlcOpenExtension = ".lfs", ConnectionMode = "ethernet",
            };
            var result = FirmwareRenderResult("SMH5");
            var baseline = ThemedFirmwareCard(null, theme);
            baseline.Configure(result, flags);
            var original = FirmwarePixels(RenderFirmwareCard(baseline, 520));
            var card = ThemedFirmwareCard(cfg, theme);
            card.Configure(result, flags);
            card.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            try
            {
                Assert.Equal(original, FirmwarePixels(RenderFirmwareCard(card, 520)));
                cfg.SetDesignExperimentEnabled(DesignExperiments.FirmwareCard.CompactLayout, true);
                var changed = FirmwarePixels(RenderFirmwareCard(card, 520));
                Assert.False(original.SequenceEqual(changed));
                // Каждая группа целиком помещается в строке, вторичные кнопки переходят ниже.
                RenderFirmwareCard(card, 420);
                Assert.Equal(Orientation.Horizontal, card.ActionsPanel.Orientation);
                var groups = card.ActionsPanel.Children.Cast<FrameworkElement>().ToArray();
                Assert.All(groups, group => Assert.True(group.ActualWidth <= card.ActionsPanel.ActualWidth));
                Assert.True(groups.Select(group => group.TransformToAncestor(card.ActionsPanel).Transform(new Point()).Y).Distinct().Count() > 1);
                Assert.Equal(TextWrapping.Wrap, card.NameLabel.TextWrapping);
                Assert.Equal(TextWrapping.Wrap, card.ModerationVersionsLabel.TextWrapping);
                cfg.SetDesignExperimentEnabled(DesignExperiments.FirmwareCard.CompactLayout, false);
                var restored = RenderFirmwareCard(card, 520);
                if (Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_RENDER_DIR") is { Length: > 0 } directory)
                {
                    Directory.CreateDirectory(directory);
                    foreach (var (name, bitmap) in new[] { ("baseline", RenderFirmwareCard(baseline, 520)), ("restored", restored) })
                    {
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using var output = File.Create(Path.Combine(directory, $"{theme}-{name}.png"));
                        encoder.Save(output);
                    }
                }
                Assert.Equal(original, FirmwarePixels(restored));
            }
            finally { card.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); }
        });
    }

    [Theory]
    [InlineData("superadmin")]
    [InlineData("administrator")]
    [InlineData("programmer")]
    [InlineData("naladchik")]
    public void FirmwareCard_Experiment_PreservesRolePermissions(string role)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetRole(role);
            cfg.SetDesignExperimentEnabled(DesignExperiments.FirmwareCard.CompactLayout, true);
            var canEdit = AppSessions.IsAdmin(cfg.CurrentRole());
            var card = new FirmwareCard(cfg);
            card.Configure(FirmwareRenderResult("SMH5"), new FirmwareCardFlags
            {
                SupportsLoader = true, CanEditTags = canEdit,
                CanReplaceFirmware = FirmwareFileReplace.CanReplace(cfg.CurrentRole()),
            });
            RenderFirmwareCard(card, 520);
            Assert.Equal(canEdit, FirmwareMenuButtons(card).Any(b => Equals(b.Content, "Модерация прошивки")));
            Assert.Equal(canEdit, FirmwareMenuButtons(card).Any(b => Equals(b.Content, "Изменить теги…")));
            Assert.DoesNotContain(FirmwareActionButtons(card), b => Equals(b.Content, "Теги"));
            Assert.Equal(FirmwareFileReplace.CanReplace(cfg.CurrentRole()), FirmwareMenuButtons(card).Any(b => b.Content is string s && s.StartsWith("Заменить файл")));
        });
    }

    [Theory]
    [InlineData("Проверяем связь…", true)]
    [InlineData("Удалось. TCP/SSH: 12 мс", false)]
    [InlineData("Не удалось. Проверьте кабель и IP.", false)]
    public void FirmwareCard_Experiment_KeepsDiagnosticsExecutionConnectionAndSync(string message, bool running)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            var isBeta = AppIdentity.IsBeta;
            var card = new FirmwareCard(cfg);
            var result = FirmwareRenderResult("SMH5");
            var flags = new FirmwareCardFlags { SupportsLoader = true, Executions = new[] { "Два насоса" } };
            card.Configure(result, flags);
            card.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            try
            {
                if (isBeta) card.ExecutionCombo.SelectedIndex = 1;
                card.ShowConnectionMode("usb");
                card.SetSyncStatus("Синхронизация с диском…", "AccentBrush");
                card.ShowPlcLinkCheck(message, running);
                cfg.SetDesignExperimentEnabled(DesignExperiments.FirmwareCard.CompactLayout, true);
                RenderFirmwareCard(card, 520);
                Assert.Equal(message, card.PlcLinkResultText.Text);
                Assert.Equal(Visibility.Visible, card.PlcLinkResultText.Visibility);
                Assert.True(card.PlcLinkResultText.IsReadOnly);
                Assert.Equal("Синхронизация с диском…", card.SyncStatusLabel.Text);
                Assert.Equal(isBeta ? "Два насоса" : "", card.SelectedExecution);
                if (isBeta)
                    Assert.Equal(Visibility.Visible, card.ExecutionWarningLabel.Visibility);
                var executions = 0;
                card.ExecutionChanged += (_, _) => executions++;
                OpenFirmwareConnectionMenu(card);
                Assert.Contains(card.ConnectionPanel.Children.OfType<Button>(), b => Equals(b.Content, "✓  USB"));
                var checks = 0;
                card.PlcLinkCheckRequested += (_, _) => checks++;
                var check = card.ConnectionPanel.Children.OfType<Button>().Single(b => Equals(b.Content, "Проверить связь с ПЛК"));
                Assert.Equal(!running, check.IsEnabled);
                // Даже программный Click не может повторить уже выполняющуюся диагностику.
                ClickFirmwareButton(check);
                Assert.Equal(running ? 0 : 1, checks);
                string? mode = null;
                card.ConnectionModeChangeRequested += (_, value) => mode = value;
                ClickFirmwareButton(card.ConnectionPanel.Children.OfType<Button>().Single(b => b.Content is string s && s.EndsWith("Ethernet")));
                Assert.Equal("ethernet", mode);
                // Досмотр файлов перестраивает кнопки, но не теряет состояние операций.
                card.Configure(result, flags with { HasLfs = true });
                Assert.Equal(message, card.PlcLinkResultText.Text);
                Assert.Equal(isBeta ? "Два насоса" : "", card.SelectedExecution);
                Assert.Equal(0, executions);
                RenderFirmwareCard(card, 520);
                OpenFirmwareConnectionMenu(card);
                var rebuilt = card.ConnectionPanel.Children.OfType<Button>().ToArray();
                Assert.Contains(rebuilt, b => Equals(b.Content, "✓  Ethernet"));
                Assert.Equal(!running, rebuilt.Single(b => Equals(b.Content, "Проверить связь с ПЛК")).IsEnabled);
                Assert.All(rebuilt.Where(b => !Equals(b.Content, "Проверить связь с ПЛК")), b => Assert.True(b.IsEnabled));
                var loads = 0;
                card.LoaderRequested += (_, _) => loads++;
                ClickFirmwareButton(FirmwareActionButtons(card).Single(b => Equals(b.Content, "Загрузить в ПЛК")));
                Assert.Equal(1, loads);
                cfg.SetDesignExperimentEnabled(DesignExperiments.FirmwareCard.CompactLayout, false);
                var legacyCheck = FirmwareActionButtons(card).Single(b => Equals(b.Content, "Проверить связь с ПЛК"));
                Assert.Equal(!running, legacyCheck.IsEnabled);
                Assert.Equal(message, card.PlcLinkResultText.Text);
                Assert.Equal("Синхронизация с диском…", card.SyncStatusLabel.Text);
                // Выгруженная карточка отписана; при возврате перечитывает текущий флаг.
                card.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                cfg.SetDesignExperimentEnabled(DesignExperiments.FirmwareCard.CompactLayout, true);
                Assert.Contains(FirmwareActionButtons(card), b => Equals(b.Content, "Проверить связь с ПЛК"));
                card.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                Assert.DoesNotContain(FirmwareActionButtons(card), b => Equals(b.Content, "Проверить связь с ПЛК"));
            }
            finally
            {
                card.ConnectionPopup.IsOpen = false;
                card.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            }
        });
    }

    private static HierarchyResult FirmwareRenderResult(string controller) => new()
    {
        Name = "Шкаф управления пожарными насосами с длинным названием и дополнительными устройствами",
        VersionRaw = "2.1.0005.0002", Controller = controller,
        SourceName = "Проект шкафа для объекта.lfs", AuthorName = "Программист",
        UploadDate = new DateTime(2026, 12, 11), Tags = "насосная, пожарка, дополнительный тег",
        IsOpc = true, RequestNum = "47137", CabinetSn = "778899",
        IsOnModeration = true, ModerationVersions = new[] { "2.1.0005.0003 — требуется проверка конфигурации и совместимости" },
        FirmwareDir = @"C:\firmware",
    };

    private static FirmwareCard ThemedFirmwareCard(ConfigService? cfg, string theme)
    {
        var card = new FirmwareCard(cfg);
        card.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/AntarusPoFinder.App;component/Themes/{theme}.xaml"),
        });
        return card;
    }

    private static Button[] FirmwareActionButtons(FirmwareCard card) => DesignDescendants(card.ActionsPanel).OfType<Button>().ToArray();
    private static Button[] FirmwareMenuButtons(FirmwareCard card) => card.MorePanel.Children.OfType<Button>().ToArray();
    private static void ClickFirmwareButton(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void OpenFirmwareConnectionMenu(FirmwareCard card)
    {
        var arrow = FirmwareActionButtons(card).Single(b => Equals(b.Content, "▾") || Equals(b.Content, "ПЛК ▾"));
        ClickFirmwareButton(arrow);
        // Без PresentationSource WPF откладывает фактическое открытие Popup до Loaded.
        // Обработчик уже построил содержимое: проверяем и рисуем его отдельно.
        Assert.NotEmpty(card.ConnectionPanel.Children.Cast<UIElement>());
    }

    private static RenderTargetBitmap RenderFirmwareCard(FirmwareCard card, double width)
    {
        card.Measure(new Size(width, double.PositiveInfinity));
        card.Arrange(new Rect(0, 0, width, card.DesiredSize.Height));
        card.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)width, (int)Math.Ceiling(card.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(card);
        return bitmap;
    }

    private static byte[] FirmwarePixels(BitmapSource bitmap)
    {
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }

    private static List<string> MoreMenuTexts(FirmwareCard card) =>
        card.MorePanel.Children.OfType<Button>().Select(b => b.Content?.ToString() ?? "").ToList();

    /// <summary>Инструкция в карточке — только «Открыть». Правка docx, PDF для печати, сама печать
    /// и папка инструкции переехали на страницу «Инструкции»: в карточке они стояли вперемешку с
    /// ежедневными действиями, а нужны автору документа. Дословно: «уберем печать инструкции, в
    /// целом уберем функционал по инструкции оттуда… ну максимум стоит оставить открыть».</summary>
    [Theory]
    [InlineData(true, true, "Откроется интерактивная инструкция (HTML) этой версии")]
    [InlineData(true, false, "Откроется инструкция этой версии")]
    [InlineData(false, true, "Откроется инструкция этой версии")]
    public void FirmwareCard_InstructionMenuKeepsOnlyOpen(
        bool preferInteractive, bool hasHtml, string hint)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var card = ThemedFirmwareCard(new ConfigService(db), "Light");
            card.Configure(FirmwareRenderResult("SMH5"), new FirmwareCardFlags
            {
                HasInstructions = true,
                HasInstructionDocx = true,
                HasInstructionPrintable = true,
                PreferInteractiveInstructions = preferInteractive,
                HasInstructionHtml = hasHtml,
            });
            RenderFirmwareCard(card, 520);
            var items = MoreMenuTexts(card);
            Assert.Contains("Открыть инструкцию", items);
            Assert.DoesNotContain("Открыть инструкцию для печати (PDF)", items);
            Assert.DoesNotContain("Печать инструкции", items);
            Assert.DoesNotContain("Редактировать инструкцию (docx)", items);
            Assert.DoesNotContain("Открыть папку с инструкцией", items);
            Assert.DoesNotContain("Открыть интерактивную инструкцию", items);

            var open = card.MorePanel.Children.OfType<Button>()
                .First(b => (b.Content?.ToString() ?? "") == "Открыть инструкцию");
            Assert.Equal(hint, open.ToolTip?.ToString());
        });
    }

    /// <summary>«История версий» и «Открыть папку с файлами» из меню «Ещё» ушли: первая стала
    /// значком при номере версии (её смотрят часто), вторая — кнопкой ряда действий, где в подписи
    /// прямо сказано, что папка локальная. Папка на сетевом диске пунктом и осталась — её открывают
    /// заметно реже, и путать две папки больше не на чем.</summary>
    [Fact]
    public void FirmwareCard_HistoryAndLocalFolderLeftTheMoreMenu()
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var card = ThemedFirmwareCard(new ConfigService(db), "Light");
            card.Configure(FirmwareRenderResult("SMH5"), new FirmwareCardFlags());
            RenderFirmwareCard(card, 520);

            var items = MoreMenuTexts(card);
            Assert.DoesNotContain("История версий", items);
            Assert.DoesNotContain("Открыть папку с файлами", items);

            var buttons = card.ActionsPanel.Children.OfType<Button>().Select(b => b.Content?.ToString() ?? "").ToList();
            Assert.Contains("Папка на этом ПК", buttons);
            Assert.Equal(Visibility.Visible, card.HistoryIcon.Visibility);
        });
    }
}
