using System.IO;
using System.Reflection;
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
using ZXing;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    [Theory]
    [InlineData("Dark", "Pdf")]
    [InlineData("Light", "Pdf")]
    [InlineData("Dark", "Interactive")]
    [InlineData("Light", "Interactive")]
    [InlineData("Dark", "Missing")]
    [InlineData("Light", "Missing")]
    public void InstructionLabel_FormatSettingsRender(string theme, string state)
    {
        Ui.Run(() =>
        {
            using var temp = new TempDb();
            using var root = new TempRoot();
            using var db = new Database(temp.Path);
            var cfg = new ConfigService(db);
            cfg.SetRootPath(root.Path);
            cfg.SetInstructionBaseUrl("https://example.invalid");
            cfg.SetS3Endpoint("https://example.invalid");
            cfg.SetS3Bucket("bucket");
            cfg.SetS3Publish(false);
            var folder = VersionLayout.SlotFolder(Path.Combine(root.Path, "ПО", "ПЖ", "SMH5", "2.1.0042.0001"),
                HierarchyFolders.Instructions);
            Directory.CreateDirectory(folder);
            var pdf = Path.Combine(folder, "instruction.pdf");
            using (var doc = new PdfSharp.Pdf.PdfDocument()) { doc.AddPage(); doc.Save(pdf); }
            var html = Path.ChangeExtension(pdf, ".html");
            if (state != "Missing") File.WriteAllText(html, "<!doctype html><html><body>Инструкция</body></html>");
            cfg.SetInstructionLabelFormat(state == "Pdf" ? InstructionLinkFormat.Pdf : InstructionLinkFormat.Interactive);
            var window = new InstructionLabelWindow(new AppServices(db, cfg, new HierarchyService(db)),
                new SilentHost(), "ПЖ 2.0 / SMH5", "2.1.0042.0001", pdf);
            window.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri($"pack://application:,,,/AntarusPoFinder.App;component/Themes/{theme}.xaml") });
            window.SetResourceReference(Control.ForegroundProperty, "TextBrush");
            var content = (FrameworkElement)window.Content;
            ((Panel)content).SetResourceReference(Panel.BackgroundProperty, "BgBrush");
            content.Measure(new Size(868, 565));
            content.Arrange(new Rect(0, 0, 868, 565));
            content.UpdateLayout();
            var explanation = ((TextBlock)window.FindName("LinkText")).Text;
            Assert.Contains(state == "Interactive" ? ".html" : ".pdf", explanation);
            if (state == "Missing") Assert.Contains("старая ссылка на PDF", explanation);
            var combo = (ComboBox)window.FindName("LinkFormatCombo");
            Assert.IsType<string>(((ComboBoxItem)combo.SelectedItem).Content);
            Assert.True(combo.ActualWidth > 200);
            var bitmap = new RenderTargetBitmap(900, 600, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);
            var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
            var decoded = new BarcodeReaderGeneric { Options = { TryHarder = true } }.Decode(
                new RGBLuminanceSource(pixels, bitmap.PixelWidth, bitmap.PixelHeight, RGBLuminanceSource.BitmapFormat.BGRA32));
            Assert.NotNull(decoded);
            Assert.Equal(InstructionPublisher.PlannedUrl(cfg.S3(), state == "Interactive" ? html : pdf, root.Path), decoded.Text);
            // CopyLink_Click берёт этот же payload: изображение не должно расходиться с полем окна.
            var payload = typeof(InstructionLabelWindow).GetField("_qrContent", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window);
            Assert.Equal(payload, decoded.Text);
            var output = Environment.GetEnvironmentVariable("ANTARUS_LABEL_RENDER_DIR");
            if (!string.IsNullOrWhiteSpace(output))
            {
                Directory.CreateDirectory(output);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(output, $"label-{theme}-{state}.png"));
                encoder.Save(file);
            }
            window.Close();
        });
    }
}
