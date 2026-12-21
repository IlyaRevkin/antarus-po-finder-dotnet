using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AntarusPoFinder.App.Views;
using Xunit;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    private sealed class HighlightedItem : MenuItem
    {
        public void Highlight() => IsHighlighted = true;
    }

    [Fact]
    public void HistoryKindFilterFollowsSourceWhenWindowIsReused() => Ui.Run(() =>
    {
        var versions = new System.Collections.Generic.List<Core.Domain.FwVersionRecord>
        {
            new() { VersionRaw = "2.1.0004.0050", IsOpc = true, RequestNum = "70102", CabinetSn = "Ш1" },
            new() { VersionRaw = "2.1.0004.0004" },
            new() { VersionRaw = "2.1.0004.0003" }
        };
        var history = new HistoryDialog("КНС", versions, Services(), 0, 0, new SilentHost(), isOpc: true);
        Assert.Single(history.VersionsGrid.Items.Cast<object>());
        history.KindFilter.SelectedIndex = 0;
        Assert.Equal(3, history.VersionsGrid.Items.Count);
        history.ShowLine(versions, isOpc: false);
        Assert.Equal(2, history.VersionsGrid.Items.Count);
        history.Close();
    });

    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    [InlineData("Glass")]
    [InlineData("Material")]
    public void TableChrome(string theme) => Ui.Run(() =>
    {
        var services = Services();
        var host = new SilentHost();
        var history = new HistoryDialog("НГР-КНС SMH4", new(), services, 0, 0, host);
        var moderation = new NewVersionsView(services, host);
        var cleanup = new DiskCleanupView(services, host);
        var menu = new ContextMenu();
        var item = new MenuItem { Header = "Скопировать ссылку" };
        menu.Items.Add(item);
        var hovered = new HighlightedItem { Header = "Показать файл", Style = (Style)menu.FindResource(typeof(MenuItem)) };
        menu.Items.Add(hovered);
        hovered.Highlight();
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "Открыть файл", IsEnabled = false });

        void Draw(FrameworkElement element, string name, int width, int height)
        {
            element.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/AntarusPoFinder.App;component/Themes/{theme}.xaml")
            });
            element.Measure(new Size(width, height));
            element.Arrange(new Rect(0, 0, width, height));
            element.UpdateLayout();
            if (Environment.GetEnvironmentVariable("ANTARUS_TABLE_RENDER_DIR") is not { Length: > 0 } dir) return;
            Directory.CreateDirectory(dir);
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(element);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(dir, $"{theme}-{name}.png"));
            encoder.Save(stream);
        }

        var narrow = new DataGrid { FontSize = 16, Style = (Style)menu.FindResource("RoomyDataGrid") };
        narrow.Columns.Add(new DataGridTextColumn { Header = "Контроллер", Width = 90 });
        Draw(new Border { Child = narrow }, "wrapped", 120, 110);
        Draw(history.VersionsGrid, "history", (int)history.Width - 50, 90);
        Draw(moderation.RecentGrid, "moderation", 1100, 100);
        Draw(cleanup.FindingsGrid, "cleanup", 960, 100);
        Draw(menu, "menu", 200, 106);

        foreach (var grid in new[] { history.VersionsGrid, moderation.RecentGrid, cleanup.FindingsGrid, narrow })
        {
            var headers = DesignDescendants(grid).OfType<DataGridColumnHeader>()
                .Where(h => h.Column != null).ToArray();
            Assert.Equal(grid.Columns.Count, headers.Length);
            foreach (var header in headers)
            {
                Assert.False(string.IsNullOrWhiteSpace(header.Content as string));
                var label = DesignDescendants(header).OfType<TextBlock>().Single();
                Assert.Equal(header.Content, label.Text);
                if (grid == narrow) Assert.True(label.ActualHeight > 36);
                var probe = new TextBlock
                {
                    Text = label.Text, FontFamily = label.FontFamily, FontWeight = label.FontWeight,
                    FontSize = label.FontSize, TextWrapping = TextWrapping.Wrap
                };
                probe.Measure(new Size(label.ActualWidth, double.PositiveInfinity));
                var bounds = label.TransformToAncestor(header).TransformBounds(new Rect(label.RenderSize));
                Assert.True(probe.DesiredSize.Height <= label.ActualHeight + 1 && label.ActualWidth > 0 &&
                    bounds.Right <= header.ActualWidth && bounds.Bottom <= header.ActualHeight && bounds.Top >= 0,
                    $"{header.Content} ({label.ActualWidth} × {label.ActualHeight})");
            }
        }
        Assert.Equal(menu.FindResource("BgCardBrush"), menu.Background);
        Assert.Equal(menu.FindResource("TextBrush"), item.Foreground);
        Assert.Equal(menu.FindResource("AccentBrush"), hovered.Background);
        Assert.Equal(menu.FindResource("TextOnAccentBrush"), hovered.Foreground);
        Assert.Equal(hovered.Foreground, DesignDescendants(hovered).OfType<TextBlock>().Single().Foreground);
    });
}
