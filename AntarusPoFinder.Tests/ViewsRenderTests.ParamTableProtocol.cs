using System.IO;
using System.Windows;
using System.Windows.Controls;
using AntarusPoFinder.App;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParameterProtocolButton_WritesTextFromLatestOrSelectedRevision(bool fromCard)
    {
        Ui.Run(() =>
        {
            using var temporaryDb = new TempDb();
            using var db = new Database(temporaryDb.Path);
            var cfg = new ConfigService(db);
            var services = new AppServices(db, cfg, new HierarchyService(db));
            var folder = Path.Combine(Path.GetTempPath(), "param-protocol-ui-" + Guid.NewGuid());
            cfg.SetInspectionFolder(folder);
            var tableId = db.AddParamTable(new ParamTable { Name = "Проверка протокола", SubtypeIds = "7" });
            foreach (var number in new[] { 1, 2 })
                db.AddParamTableRevision(new ParamTableRevision
                {
                    TableId = tableId, Number = number, CreatedAt = $"2026-12-0{number}T10:00:00",
                    Rows = new() { new() { Code = "P1", Title = "Частота", Value = number == 1 ? "старая" : "новая" } },
                });

            Window? window = null;
            try
            {
                window = fromCard
                    ? new CardParamsDialog(services, new SilentHost(), 7)
                    : new ParamTableWindow(services, new SilentHost(), "", "", "", tableId);
                if (!fromCard)
                {
                    // Выбираем прежнюю ревизию: обработчик не должен подменять её последней.
                    var revisions = (ListBox)window.FindName("RevisionsList");
                    Assert.Equal(2, revisions.Items.Count);
                    revisions.SelectedIndex = 1;
                    var csv = (Button)window.FindName("ExportCsvBtn");
                    var txt = (Button)window.FindName("ExportTxtBtn");
                    Assert.True(csv.IsEnabled);
                    Assert.True(txt.IsEnabled);
                    Assert.Equal("CSV…", csv.Content);
                    Assert.Equal("TXT…", txt.Content);
                }

                var button = (Button)window.FindName("ProtocolBtn");
                Assert.True(button.IsEnabled);
                if (!fromCard) Assert.Equal("В протокол (TXT)", button.Content);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                var path = Assert.Single(Directory.GetFiles(folder));
                Assert.Equal("Проверка протокола.txt", Path.GetFileName(path));
                var content = File.ReadAllText(path);
                Assert.Contains("# Проверка протокола\n", content);
                Assert.Contains("Частота", content);
                Assert.Contains(fromCard ? "новая" : "старая", content);
                Assert.DoesNotContain(fromCard ? "старая" : "новая", content);
                Assert.DoesNotContain(";", content);
            }
            finally
            {
                window?.Close();
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            }
        });
    }
}
