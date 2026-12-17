using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AntarusPoFinder.MobileServer;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void MobileServerWindow_Renders(string theme)
    {
        Ui.Run(() =>
        {
            using var root = new TempRoot();
            var window = new ServerWindow();
            window.OpenSettings(Path.Combine(root.Path, "connections.json"));
            if (theme == "Dark")
                ((Button)window.FindName("ThemeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("9877", ((TextBox)window.FindName("Port")).Text);
            Assert.False(((TextBox)window.FindName("Schematics")).IsEnabled);
            var label = (TextBlock)((Button)window.FindName("Start")).Content;
            Assert.Same(window.FindResource("TextOnAccentBrush"), label.Foreground);
            var view = (FrameworkElement)window.Content;
            view.SetResourceReference(Control.BackgroundProperty, "BgBrush");
            view.Measure(new Size(850, 640));
            view.Arrange(new Rect(0, 0, 850, 640));
            view.UpdateLayout();
            var bitmap = new RenderTargetBitmap(850, 640, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(view);
            var output = Environment.GetEnvironmentVariable("ANTARUS_MOBILE_RENDER_DIR");
            if (string.IsNullOrEmpty(output)) return;
            Directory.CreateDirectory(output);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(output, $"server-{theme}.png"));
            encoder.Save(stream);
        });
    }
}
