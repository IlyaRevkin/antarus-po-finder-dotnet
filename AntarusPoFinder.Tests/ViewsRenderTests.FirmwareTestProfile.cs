using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Controls;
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
    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public void FirmwareQrWindowUsesThemeAndBlocksProvisionalPublication(string theme)
    {
        Ui.Run(() =>
        {
            using var temp = new TempDb();
            using var db = new Database(temp.Path);
            var cfg = new ConfigService(db);
            cfg.SetInstructionBaseUrl("https://files.example");
            var services = new AppServices(db, cfg, new HierarchyService(db));
            var previous = ThemeManager.Current;
            try
            {
                ThemeManager.Apply(theme);
                var ctor = typeof(FirmwareBinaryQrWindow).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
                var window = (FirmwareBinaryQrWindow)ctor.Invoke(new object[] { services, Guid.NewGuid().ToString(), "КНС", "1.0", true });
                Assert.Same(window.FindResource("BgBrush"), window.Background);
                Assert.Same(window.FindResource("TextBrush"), window.Foreground);
                Render((System.Windows.FrameworkElement)window.Content);
                var panel = (StackPanel)((ScrollViewer)window.Content).Content;
                Assert.Contains(panel.Children.OfType<TextBlock>(), t => t.Text.Contains("НЕ ПЕЧАТАТЬ"));
                Assert.False(panel.Children.OfType<Button>().Single().IsEnabled);
            }
            finally { ThemeManager.Apply(previous); }
        });
    }

    [Fact]
    public void SandboxUnverifiedCardShowsReasonAndDisablesFirmwareActions()
    {
        Ui.Run(() =>
        {
            using var temp = new TempDb();
            using var db = new Database(temp.Path);
            var cfg = new ConfigService(db);
            var view = new SearchView(new AppServices(db, cfg, new HierarchyService(db)), new SilentHost());
            var rows = new[] { new FirmwareSandboxUnverified("НГР", "КНС", "SMH4", "2.1.004.0001",
                @"C:\test\ПО\folder", "fw.psl", "", "", false, "Не подтверждён") };
            typeof(SearchView).GetMethod("AddSandboxUnverifiedCards", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(view, new object[] { rows });
            var results = (Panel)view.FindName("ResultsPanel");
            var panel = Assert.Single(results.Children.OfType<StackPanel>());
            var card = Assert.Single(panel.Children.OfType<FirmwareCard>());
            Assert.False(card.IsEnabled);
            Assert.Contains(panel.Children.OfType<TextBlock>(), label => label.Text.Contains("Статус не подтверждён"));
            Assert.Contains(panel.Children.OfType<Button>(), button => button.Content.ToString()!.Contains("локальной копии"));
        });
    }

    [Fact]
    public void TestFirmwareProfile_SwitchReplacesWorkingCardsAndShowsUnknownPaths()
    {
        Ui.Run(() =>
        {
            using var temp = new TempDb();
            using var root = new TempRoot();
            using var db = new Database(temp.Path);
            var cfg = new ConfigService(db);
            var services = new AppServices(db, cfg, new HierarchyService(db));
            var group = db.GetAllEquipmentGroups().First(g => g.Name == "НГР");
            var sub = db.GetSubtypesForGroup(group.Id!.Value).First(s => s.Name == "КНС");
            var mod = db.GetAllModifications().First(m => m.ControllerName == "SMH4");
            const string version = "2.1.001.0001.20260101_0000";
            db.AddFwVersion(new FwVersionRecord { SubtypeId = sub.Id!.Value, ControllerId = mod.ControllerId,
                EqPrefix = group.Prefix, SubPrefix = sub.Prefix, HwVersion = mod.HwVersion, SwVersion = 1,
                DtStr = "20260101_0000", VersionRaw = version, Filename = "working.psl", Tags = "separatetestword" });
            var po = Path.Combine(root.Path, "new", "ПО");
            var folder = Path.Combine(po, "НГР", "КНС", "SMH4", version);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "new.psl"), "test");
            Directory.CreateDirectory(Path.Combine(po, "unknown"));
            var index = Task.Run(() => FirmwareTestIndex.CreateAsync(services.Hierarchy, po,
                Path.Combine(root.Path, "local"))).GetAwaiter().GetResult();
            var view = new SearchView(services, new SilentHost());
            ((RadioButton)view.FindName("FwModeRadio")).IsChecked = true;
            var search = typeof(SearchView).GetMethod("PerformFirmwareSearch", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var results = (Panel)view.FindName("ResultsPanel");
            search.Invoke(view, new object[] { "separatetestword" });
            Assert.NotEmpty(results.Children.OfType<FirmwareCard>());
            typeof(AppServices).GetField("_firmwareTestIndex", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(services, index);
            var changed = (EventHandler)typeof(AppServices).GetField("FirmwareTestProfileChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(services)!;
            changed(services, EventArgs.Empty);
            Assert.Empty(results.Children.OfType<FirmwareCard>());
            Assert.Contains(results.Children.OfType<Button>(), b => b.Content.ToString()!.Contains("замечания"));
            Assert.Contains(results.Children.OfType<Border>(), b => ((StackPanel)b.Child).Children.OfType<TextBlock>().Any(t => t.Text.Contains("new.psl")));
            services.DisableFirmwareTestProfile();
            Assert.Empty(results.Children.OfType<Border>());
            search.Invoke(view, new object[] { "separatetestword" });
            Assert.NotEmpty(results.Children.OfType<FirmwareCard>());
        });
    }
}
