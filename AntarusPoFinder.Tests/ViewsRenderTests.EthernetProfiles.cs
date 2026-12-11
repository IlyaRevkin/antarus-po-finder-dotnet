using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    [Theory]
    [InlineData(false, "ethernet")]
    [InlineData(true, "ethernet")]
    [InlineData(false, "usb")]
    [InlineData(true, "usb")]
    public void FirmwareCard_BothLayouts_DeployRequestsUseTheEthSelectionGate(bool compact, string mode)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetDesignExperimentEnabled(DesignExperiments.FirmwareCard.CompactLayout, compact);
            cfg.SetLoaderConnectionMode(mode);
            var card = ThemedFirmwareCard(cfg, "Dark");
            card.Configure(FirmwareRenderResult("SMH5"), new FirmwareCardFlags
            {
                SupportsLoader = true, HasLfs = true, IsSegnetics = true,
                LoaderConnected = true, ConnectionMode = mode,
            });
            RenderFirmwareCard(card, 520);
            var requests = 0;
            var prompts = 0;
            card.LoaderRequested += (_, _) =>
            {
                requests++;
                EthernetProfileSelection.BeforeStart(cfg, LoaderOperation.Deploy, _ =>
                {
                    prompts++;
                    return new() { Name = "DHCP" };
                }, out _);
            };
            ClickFirmwareButton(FirmwareActionButtons(card).Single(b => Equals(b.Content, "Загрузить в ПЛК")));
            Assert.Equal(1, requests);
            Assert.Equal(mode == "ethernet" ? 1 : 0, prompts);
        });
    }

    [Theory]
    [InlineData("Light", false)]
    [InlineData("Dark", false)]
    [InlineData("Light", true)]
    [InlineData("Dark", true)]
    public void EthernetProfileDialog_RendersFirstAndSavedProfiles_InBothThemes(string theme, bool existing)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            var profile = new EthernetConnectionProfile
            {
                Name = "Шкаф насосной", AddressMode = EthernetAddressMode.Static,
                IpAddress = "192.168.10.10", SubnetMask = "255.255.255.0", Gateway = "192.168.10.1",
            };
            if (existing)
            {
                cfg.SaveLoaderEthernetProfile(new() { Name = "DHCP" });
                cfg.UseLoaderEthernetProfile(profile);
                cfg.SetLoaderEthernetProfileAdapter(profile.Id, "adapter-id");
            }
            var dialog = new EthernetProfileDialog(cfg, cfg.LastLoaderEthernetProfile(),
                [new("adapter-id", "Переходник ПЛК", "192.168.10.2", true)]);
            dialog.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/AntarusPoFinder.App;component/Themes/{theme}.xaml"),
            });
            Render(dialog);
            Assert.NotNull(dialog.Icon);
            Assert.Equal(existing ? Visibility.Visible : Visibility.Collapsed, dialog.StaticFields.Visibility);
            Assert.Equal(existing ? profile.Id : null, (dialog.ProfilesBox.SelectedItem as EthernetConnectionProfile)?.Id);
            Assert.Equal(existing ? "192.168.10.10" : "", dialog.IpBox.Text);
            Assert.Equal(existing ? "adapter-id" : "", dialog.SelectedAdapter);
            var content = (FrameworkElement)dialog.Content;
            content.Measure(new Size(572, double.PositiveInfinity));
            content.Arrange(new Rect(new Point(), content.DesiredSize));
            content.UpdateLayout();
            Assert.InRange(content.ActualHeight, 300, 800);
            if (Environment.GetEnvironmentVariable("ANTARUS_ETH_RENDER_DIR") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
                var height = (int)Math.Ceiling(content.DesiredSize.Height);
                var bitmap = new RenderTargetBitmap(572, height, 96, 96, PixelFormats.Pbgra32);
                var background = new DrawingVisual();
                using (var context = background.RenderOpen())
                    context.DrawRectangle(dialog.Background, null, new Rect(0, 0, 572, height));
                bitmap.Render(background);
                bitmap.Render(content);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(Path.Combine(directory, $"ETH-{theme}-{(existing ? "static" : "first")}.png"));
                encoder.Save(output);
            }
            dialog.NewProfileBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Null(dialog.ProfilesBox.SelectedItem);
            Assert.NotEqual(profile.Id, dialog.Draft().Id);
            Assert.Equal(existing ? 2 : 0, cfg.LoaderEthernetProfiles().Count);
            dialog.Close();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EthernetProfileDialog_FirstEthLoadValidatesAndCreatesSelectedProfile(bool dhcp)
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.SetLoaderConnectionMode("ethernet");
            bool? invalidStayedOpen = null;
            var started = EthernetProfileSelection.BeforeStart(cfg, LoaderOperation.Deploy, last =>
            {
                var dialog = new EthernetProfileDialog(cfg, last, []);
                dialog.Loaded += (_, _) =>
                {
                    dialog.ProfileNameBox.Text = "Сеть объекта";
                    dialog.StaticRadio.IsChecked = true;
                    dialog.IpBox.Text = "999.1.1.1";
                    dialog.ContinueBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    invalidStayedOpen = dialog.IsVisible && dialog.ErrorText.Visibility == Visibility.Visible;
                    if (dhcp) dialog.DhcpRadio.IsChecked = true;
                    else
                    {
                        dialog.IpBox.Text = "192.168.10.10";
                        dialog.MaskBox.Text = "255.255.255.0";
                    }
                    dialog.ContinueBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                };
                return dialog.ShowDialog() == true ? dialog.SelectedProfile : null;
            }, out var selected);
            Assert.True(invalidStayedOpen);
            Assert.True(started);
            Assert.NotNull(selected);
            Assert.Equal(dhcp ? EthernetAddressMode.Dhcp : EthernetAddressMode.Static, selected.AddressMode);
            Assert.Equal(selected, Assert.Single(cfg.LoaderEthernetProfiles()));
        });
    }
}
