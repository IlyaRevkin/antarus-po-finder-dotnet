using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Windows.Controls;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.App;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    [Fact]
    public void UnverifiedRowsKeepNamesAndOpcWithoutBorrowingDatabaseIdentityOrPath()
    {
        var source = new[] {
            new FirmwareSandboxUnverified("НГР", "КНС", "SMH4", "2.1.0004.0001", @"Z:\ПО\fw", "fw.psl", "", "", false, "неизвестно"),
            new FirmwareSandboxUnverified("ПЖ", "ХП", "SMH5", "1.3.0005.0004", @"Z:\ПО\opc", "opc.psl", "", "", true, "неизвестно")
        };
        var rows = InstructionUnverifiedSource.Parse(JsonSerializer.Serialize(source));
        Assert.Equal(2, rows.Count);
        Assert.False(rows[0].IsOpc);
        Assert.True(rows[1].IsOpc);
        Assert.Equal("SMH5", rows[1].CtrlName);
        Assert.All(rows, row => { Assert.Null(row.Id); Assert.Equal("", row.SyncId); Assert.Equal("", row.DiskPath); });
    }

    [Fact]
    public void EmptyDatabaseShowsFourUnverifiedVersionsInInstructionQueue()
    {
        Ui.Run(() => {
            using var temp = new TempDb();
            using var db = new Database(temp.Path);
            var cfg = new ConfigService(db);
            var view = new InstructionQueueView(new AppServices(db, cfg, new HierarchyService(db)), new SilentHost());
            var source = Enumerable.Range(1, 4).Select(n =>
                new FirmwareSandboxUnverified("НГР", "КНС", "SMH4", "version-" + n, "", "", "", "", n == 4, "нет соответствия")).ToArray();
            view.AddUnverifiedRows(JsonSerializer.Serialize(source));
            var grid = (DataGrid)typeof(InstructionQueueView).GetField("_grid", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
            var rows = grid.ItemsSource.Cast<object>().ToArray();
            Assert.Equal(4, rows.Length);
            Assert.All(rows, row => Assert.Equal(InstructionUnverifiedSource.State,
                row.GetType().GetProperty("State")!.GetValue(row)));
        });
    }

    [Fact]
    public void LocalDraftWritesOnlyInsideItsOwnDirectory()
    {
        using var root = new TempRoot();
        var drafts = Path.Combine(root.Path, "instruction-drafts");
        Directory.CreateDirectory(drafts);
        Assert.True(InstructionDraftWindow.IsLocalDraftTarget(Path.Combine(drafts, "draft.docx"), drafts));
        Assert.False(InstructionDraftWindow.IsLocalDraftTarget(Path.Combine(drafts, "..", "source.docx"), drafts));
        Assert.False(InstructionDraftWindow.IsLocalDraftTarget(Path.Combine(root.Path, "source.json"), drafts));
    }

    [Fact]
    public void UnverifiedAndFreeDraftHaveNoAttachOrPublishActions()
    {
        Ui.Run(() => {
            var source = new FirmwareSandboxUnverified("НГР", "КНС", "SMH4", "2.1.0004.0001", "", "", "", "", false, "неизвестно");
            var record = InstructionUnverifiedSource.Parse(JsonSerializer.Serialize(new[] { source })).Single();
            foreach (var window in new[] { InstructionQueueView.CreateLocalDraft(record), InstructionQueueView.CreateLocalDraft(null) })
            {
                var root = Assert.IsType<DockPanel>(window.Content);
                var tools = root.Children.OfType<WrapPanel>().Single();
                var labels = tools.Children.OfType<Button>().Select(b => b.Content?.ToString()).ToArray();
                Assert.DoesNotContain("Прикрепить в тесте", labels);
                Assert.DoesNotContain("Опубликовать PDF в тесте", labels);
                Assert.Contains(root.Children.OfType<TextBlock>(), note => note.Text.Contains("Локальный черновик"));
                window.Close();
            }
            Assert.Throws<ArgumentException>(() => new InstructionDraftWindow("x", "y", _ => "x", localOnly: true));
        });
    }
}
