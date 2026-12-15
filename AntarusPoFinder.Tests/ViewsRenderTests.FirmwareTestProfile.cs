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
    private static StackPanel PreviewVersions(FirmwareCard card)
    {
        Assert.True(card.IsTestPreview);
        Assert.Equal("Текущая версия не подтверждена", ((TextBlock)card.FindName("MetaLabel")).Text);
        var actions = (Panel)card.FindName("ActionsPanel");
        var button = Assert.Single(actions.Children.OfType<Button>());
        Assert.StartsWith("Версии (", button.Content.ToString());
        return Assert.IsType<StackPanel>(button.Tag);
    }
    [Theory]
    [InlineData(false, "Текущая версия не определена")]
    [InlineData(true, "Другая выключенная версия — текущая")]
    public void SuppressedVerifiedVersionIsVisibleWithoutActions(bool disabledCurrent, string expected)
    {
        Ui.Run(() =>
        {
            using var temp = new TempDb();
            using var db = new Database(temp.Path);
            var cfg = new ConfigService(db);
            var view = new SearchView(new AppServices(db, cfg, new HierarchyService(db)), new SilentHost());
            var rows = new[] { new FirmwareSandboxUnverified("НГР", "КНС", "SMH4", "2.1.0004.0002",
                @"C:\test\ПО\folder", "fw.psl", "", "", false, expected) { DisplayOnly = true, DisabledCurrent = disabledCurrent } };
            typeof(SearchView).GetMethod("AddSandboxUnverifiedCards", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(view, new object[] { rows });
            var results = (Panel)view.FindName("ResultsPanel");
            Assert.Contains(results.Children.OfType<TextBlock>(), x => x.Text.Contains("Версии для обзора"));
            var group = Assert.Single(results.Children.OfType<FirmwareCard>());
            var version = Assert.Single(PreviewVersions(group).Children.OfType<Grid>());
            var summary = Assert.Single(version.Children.OfType<StackPanel>());
            Assert.Contains(summary.Children.OfType<TextBlock>(), x => x.Text.Contains(expected));
            Assert.Empty(version.Children.OfType<Button>());
            Assert.Single(version.Children.OfType<StackPanel>()); // нет второй панели с действиями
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
            var border = Assert.Single(results.Children.OfType<FirmwareCard>());
            var versions = PreviewVersions(border);
            var panel = Assert.Single(versions.Children.OfType<Grid>());
            Assert.Empty(panel.Children.OfType<FirmwareCard>());
            var stacks = panel.Children.OfType<StackPanel>().ToArray();
            Assert.Equal(2, stacks.Length);
            var summary = stacks[0];
            Assert.Contains(summary.Children.OfType<TextBlock>(), label => label.Text.Contains("Статус не подтверждён"));
            Assert.Contains(stacks[1].Children.OfType<Button>(), button => button.Content.ToString()!.Contains("Открыть папку"));
            Assert.DoesNotContain(stacks[1].Children.OfType<Button>(), button => button.Content.ToString()!.Contains("Загрузить"));
        });
    }

    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public void SandboxGroupsVersionsAndRendersInTheme(string theme)
    {
        Ui.Run(() => {
            using var temp = new TempDb();
            using var db = new Database(temp.Path);
            var cfg = new ConfigService(db);
            var previous = ThemeManager.Current;
            try
            {
                ThemeManager.Apply(theme);
                var view = new SearchView(new AppServices(db, cfg, new HierarchyService(db)), new SilentHost());
                var rows = new[] {
                    new FirmwareSandboxUnverified("НГР", "КНС", "SMH4", "2.1.0004.0001", @"C:\test\ПО\one", "one.psl", "", "", false, "Нет совпадения"),
                    new FirmwareSandboxUnverified("НГР", "КНС", "SMH4", "2.1.0004.0002", @"C:\test\ПО\two", "two.psl", "", "", false, "Нет совпадения"),
                    new FirmwareSandboxUnverified("НГР", "КНС", "SMH4", "2.1.0004.0003", @"C:\test\ПО\opc", "opc.psl", "", "", true, "Нет совпадения") };
                typeof(SearchView).GetMethod("AddSandboxUnverifiedCards", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(view, new object[] { rows });
                var results = (Panel)view.FindName("ResultsPanel");
                var groups = results.Children.OfType<FirmwareCard>().ToArray();
                Assert.Equal(2, groups.Length);
                Assert.Equal(2, PreviewVersions(groups[0]).Children.Count);
                Assert.Single(PreviewVersions(groups[1]).Children);
                view.Measure(new System.Windows.Size(1000, 800)); view.Arrange(new System.Windows.Rect(0, 0, 1000, 800)); view.UpdateLayout();
                var image = new System.Windows.Media.Imaging.RenderTargetBitmap(1000, 800, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                image.Render(view);
                var directory = Environment.GetEnvironmentVariable("ANTARUS_GROUPED_CARDS_RENDER");
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                    using var output = File.Create(Path.Combine(directory, $"groups-{theme}.png"));
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image)); encoder.Save(output);
                }
            }
            finally { ThemeManager.Apply(previous); }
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
            Assert.All(results.Children.OfType<FirmwareCard>(), card => Assert.True(card.IsTestPreview));
            Assert.Contains(results.Children.OfType<Button>(), b => b.Content.ToString()!.Contains("замечания"));
            var testCard = Assert.Single(results.Children.OfType<FirmwareCard>());
            var versions = PreviewVersions(testCard);
            Assert.Contains(versions.Children.OfType<Grid>(), p => p.Children.OfType<StackPanel>().Any(s => s.Children.OfType<TextBlock>().Any(t => t.Text.Contains("new.psl"))));
            services.DisableFirmwareTestProfile();
            Assert.DoesNotContain(results.Children.OfType<FirmwareCard>(), card => card.IsTestPreview);
            search.Invoke(view, new object[] { "separatetestword" });
            Assert.NotEmpty(results.Children.OfType<FirmwareCard>());
        });
    }
}
