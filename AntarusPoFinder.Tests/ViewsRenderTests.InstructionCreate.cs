using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AntarusPoFinder.App;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    [Fact]
    public void Instructions_CreateActionAndFirmwareKindFilterAreVisible()
    {
        Ui.Run(() =>
        {
            using var temp = new TempDb();
            using var db = new Database(temp.Path);
            var cfg = new ConfigService(db);
            var view = new InstructionQueueView(new AppServices(db, cfg, new HierarchyService(db)), new SilentHost());
            var root = Assert.IsType<DockPanel>(view.Content);
            var top = Assert.IsType<StackPanel>(root.Children[0]);
            var createRow = top.Children.OfType<WrapPanel>().Single();
            var create = createRow.Children.OfType<Button>().Single();
            Assert.Equal("Создать инструкцию", create.Content);
            Assert.Contains("выберите", top.Children.OfType<TextBlock>().Skip(1).First().Text, StringComparison.OrdinalIgnoreCase);
            var filter = createRow.Children.OfType<ComboBox>().Single();
            var export = root.Children.OfType<WrapPanel>().Single().Children.OfType<Button>()
                .Single(b => b.Name == "ExportMissingInstructionsButton");
            Assert.Equal("Без инструкции в CSV…", export.Content);
            Assert.Equal("ExportMissingInstructionsButton", System.Windows.Automation.AutomationProperties.GetAutomationId(export));

            // Две версии с одинаковым состоянием: фильтр должен различать обычную и ОПЦ.
            var rowType = typeof(InstructionQueueView).GetNestedType("Row", BindingFlags.NonPublic)!;
            var listType = typeof(System.Collections.Generic.List<>).MakeGenericType(rowType);
            var rows = (IList)Activator.CreateInstance(listType)!;
            rows.Add(Activator.CreateInstance(rowType, new object[] { new FwVersionRecord { VersionRaw = "обычная", IsOpc = false }, "Нужно написать" })!);
            rows.Add(Activator.CreateInstance(rowType, new object[] { new FwVersionRecord { VersionRaw = "опция", IsOpc = true, RequestNum = "12345", CabinetSn = "67890" }, "Нужно написать" })!);
            Assert.Equal("опция_(12345)_SN67890", rowType.GetProperty("Number")!.GetValue(rows[1]));
            typeof(InstructionQueueView).GetField("_rows", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, rows);
            var grid = (DataGrid)typeof(InstructionQueueView).GetField("_grid", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
            filter.SelectedIndex = 1;
            Assert.Single((IEnumerable)grid.ItemsSource);
            filter.SelectedIndex = 2;
            Assert.Single((IEnumerable)grid.ItemsSource);
            filter.SelectedIndex = 0;
            Assert.Equal(2, ((IEnumerable)grid.ItemsSource).Cast<object>().Count());
            foreach (var theme in new[] { "Dark", "Light" })
            {
                view.Resources.MergedDictionaries.Clear();
                view.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/AntarusPoFinder.App;component/Themes/{theme}.xaml"),
                });
                view.SetResourceReference(Control.BackgroundProperty, "BgBrush");
                view.SetResourceReference(Control.ForegroundProperty, "TextBrush");
                foreach (var width in new[] { 1000, 1400 })
                {
                    view.Measure(new Size(width, 700));
                    view.Arrange(new Rect(0, 0, width, 700));
                    view.UpdateLayout();
                    Assert.True(export.ActualWidth > 0);
                    var position = export.TranslatePoint(new Point(), view);
                    Assert.InRange(position.X + export.ActualWidth, 0, width);
                    Assert.InRange(position.Y + export.ActualHeight, 0, 700);
                    var bitmap = new RenderTargetBitmap(width, 700, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(view);
                    var output = Environment.GetEnvironmentVariable("INSTRUCTIONS_RENDER_DIR");
                    if (string.IsNullOrWhiteSpace(output)) continue;
                    Directory.CreateDirectory(output);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(output, $"instructions-{theme}-{width}.png"));
                    encoder.Save(file);
                }
            }
        });
    }
}
