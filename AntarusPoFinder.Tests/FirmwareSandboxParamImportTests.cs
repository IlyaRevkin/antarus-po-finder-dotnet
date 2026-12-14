using System;
using System.IO;
using System.Linq;
using System.Text;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

public class FirmwareSandboxParamImportTests
{
    [Fact]
    public void ActualVedaFileAndItsChangeHistoryAreSearchableInParameterTables()
    {
        // Запускается явно с ANTARUS_PARAM_REAL_SAMPLES: исходные данные остаются вне репозитория.
        var samples = Environment.GetEnvironmentVariable("ANTARUS_PARAM_REAL_SAMPLES");
        if (string.IsNullOrEmpty(samples)) return;
        using var temp = new TempDb();
        var root = Path.Combine(Path.GetTempPath(), "finder-real-params-" + Guid.NewGuid().ToString("N"));
        try
        {
            var folder = Path.Combine(root, "Параметры", "ВЗУ", "VEDA");
            var historyDir = Path.Combine(folder, "Сопутствующие", "Veda ВЗУ AnalogInput");
            Directory.CreateDirectory(historyDir);
            File.Copy(Path.Combine(samples, "sample-2.txt"), Path.Combine(folder, "Veda ВЗУ AnalogInput.txt"));
            File.Copy(Path.Combine(samples, "sample-3.txt"), Path.Combine(historyDir, "история изменений.txt"));
            var result = FirmwareSandboxParamImport.Import(temp.Path, root);
            Assert.True(result.Documents >= 1);
            using var db = new Database(temp.Path);
            var hit = Assert.Single(db.SearchParamTablesByTokens(new[] { "ANALOGINPUT" })
                .Where(h => h.Table.Filename == "Veda ВЗУ AnalogInput.txt"));
            Assert.Contains(db.LatestParamTableRows(hit.Table.Id!.Value), row => row.Code == "F01.01");
            var file = Assert.Single(db.GetParamFiles().Where(f => f.Filename == hit.Table.Filename));
            Assert.Contains("Изменена структура", file.Description);
            var revision = Assert.Single(db.GetParamTableRevisions(hit.Table.Id.Value));
            Assert.Contains("Изменена структура", revision.Reason);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void ImportsLocalTextAndHistoryWithoutMixingOldFilesOrChangingSources()
    {
        using var temp = new TempDb();
        var root = Path.Combine(Path.GetTempPath(), "finder-params-" + Guid.NewGuid().ToString("N"));
        try
        {
            var oldDir = Path.Combine(root, "old");
            var folder = Path.Combine(root, "new", "Параметры", "ВЗУ", "VEDA");
            Directory.CreateDirectory(oldDir); Directory.CreateDirectory(folder);
            const string text = "VEDA ВЗУ\nF01.01 (1) Источник подачи сигнала\n";
            var oldFile = Path.Combine(oldDir, "VEDA.txt"); var local = Path.Combine(folder, "VEDA.txt");
            File.WriteAllText(oldFile, text, Encoding.UTF8); File.WriteAllText(local, text, Encoding.UTF8);
            var historyDir = Path.Combine(folder, "Сопутствующие", "VEDA"); Directory.CreateDirectory(historyDir);
            File.WriteAllText(Path.Combine(historyDir, "история изменений.txt"), "2026: изменена настройка", Encoding.UTF8);
            using (var db = new Database(temp.Path))
                db.AddParamFile(new ParamFile { DiskPath = oldDir, Filename = "VEDA.txt", Description = "Старая заметка" });

            var outcome = FirmwareSandboxParamImport.Import(temp.Path, Path.Combine(root, "new"));
            Assert.True(outcome.Documents >= 1);
            using var result = new Database(temp.Path);
            var file = Assert.Single(result.GetParamFiles().Where(f => f.Filename == "VEDA.txt"));
            Assert.Equal(folder, file.DiskPath);
            Assert.Contains("Старая заметка", file.Description);
            Assert.Contains("2026: изменена настройка", file.Description);
            var table = Assert.Single(result.GetParamTablesForFile(folder, "VEDA.txt"));
            Assert.Contains(result.LatestParamTableRows(table.Id!.Value), r => r.Code == "F01.01");
            Assert.Equal(text, File.ReadAllText(oldFile)); Assert.Equal(text, File.ReadAllText(local));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void MissingTestTreeHidesWorkingSnapshotRecordsAndWarns()
    {
        using var temp = new TempDb();
        using (var db = new Database(temp.Path)) db.AddParamFile(new ParamFile { Filename = "keep.txt", DiskPath = "C:\\work" });
        var outcome = FirmwareSandboxParamImport.Import(temp.Path, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        Assert.Contains(outcome.Warnings, warning => warning.Contains("отсутствует"));
        using var result = new Database(temp.Path);
        Assert.Empty(result.GetParamFiles());
    }
}
