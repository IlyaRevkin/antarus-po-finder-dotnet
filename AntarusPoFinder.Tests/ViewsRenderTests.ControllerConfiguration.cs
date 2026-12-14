using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    [Theory]
    [InlineData("Dark", 640, 440)]
    [InlineData("Light", 1040, 680)]
    public void ControllerConfiguration_Renders(string theme, int width, int height)
    {
        Ui.Run(() => {
            var config = new ControllerConfiguration { Devices = new() { new() { Name = "SMH4", IsController = true, AnalogInputs = 2, ComPorts = 1 }, new() { Name = "FMR", DigitalInputs = 4 } } };
            var window = new ControllerConfigurationWindow(config, config.MakeSignals(Array.Empty<InstructionDraft.Signal>()));
            var root = Assert.IsType<DockPanel>(window.Content);
            root.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri($"pack://application:,,,/AntarusPoFinder.App;component/Themes/{theme}.xaml") });
            root.Measure(new Size(width, height)); root.Arrange(new Rect(0, 0, width, height)); root.UpdateLayout();
            var tabs = Assert.Single(root.Children.OfType<TabControl>());
            Assert.Equal(2, tabs.Items.Count);
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(root);
            var directory = Environment.GetEnvironmentVariable("ANTARUS_CONTROLLER_RENDER");
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
                using var output = File.Create(Path.Combine(directory, $"controller-{theme}-{width}.png"));
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); encoder.Save(output);
                tabs.SelectedIndex = 1; root.Measure(new Size(width, height)); root.Arrange(new Rect(0, 0, width, height)); root.UpdateLayout();
                var signals = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); signals.Render(root);
                using var second = File.Create(Path.Combine(directory, $"controller-signals-{theme}-{width}.png"));
                var secondEncoder = new PngBitmapEncoder(); secondEncoder.Frames.Add(BitmapFrame.Create(signals)); secondEncoder.Save(second);
            }
        });
    }
}
