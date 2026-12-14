using System;
using System.IO;
using System.Linq;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

public class InstructionHistoryExchangeTests
{
    [Fact]
    public void ConcurrentPublishersCannotOverwriteEachOthersHistory()
    {
        var root = Path.Combine(Path.GetTempPath(), "finder-history-race-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var a = new Database.InstructionSnapshot("fw", "https://example.test/a.pdf", "a", "2026-12-14T10:00:00+00:00");
            var b = new Database.InstructionSnapshot("fw", "https://example.test/b.pdf", "b", "2026-12-14T10:01:00+00:00");
            System.Threading.Tasks.Parallel.Invoke(() => InstructionHistoryExchange.Sync(root, new[] { a }),
                () => InstructionHistoryExchange.Sync(root, new[] { b }));
            var result = InstructionHistoryExchange.Sync(root, Array.Empty<Database.InstructionSnapshot>());
            Assert.Contains(result.Events, x => x.Url == a.Url);
            Assert.Contains(result.Events, x => x.Url == b.Url);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void AdditiveExchangePreservesBothMachinesAndCabinetBindingsWithoutPrivatePaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "finder-history-exchange-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var one = new Database.InstructionSnapshot("fw-one", "https://example.test/one.pdf", @"C:\private\one.docx", "2026-12-14T10:00:00+00:00");
            var two = new Database.InstructionSnapshot("fw-one", "https://example.test/two.pdf", @"D:\other\two.docx", "2026-12-15T10:00:00+00:00");
            var binding = new Database.InstructionBinding("fw-one", one.Url, "Шкаф 123", "2026-12-14T11:00:00+00:00");
            var a = InstructionHistoryExchange.Sync(root, new[] { one }, new[] { binding });
            Assert.Equal(2, a.Written);
            var folder = Path.Combine(root, "Конфиг", "История-инструкций");
            File.WriteAllText(Path.Combine(folder, "broken.json"), "{\"x\":");
            var b = InstructionHistoryExchange.Sync(root, new[] { two });
            Assert.Equal(2, b.Events.Count); Assert.Equal(1, b.Written); Assert.Equal(1, b.Invalid);
            Assert.Contains(b.Events, e => e.Evidence == "binding" && e.CabinetId == "Шкаф 123");
            var aAgain = InstructionHistoryExchange.Sync(root, new[] { one }, new[] { binding });
            Assert.Equal(0, aAgain.Written); Assert.Contains(aAgain.Events, e => e.Url == two.Url);
            foreach (var file in Directory.GetFiles(folder, "*.json"))
            {
                var text = File.ReadAllText(file);
                Assert.DoesNotContain("private", text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("other\\\\two", text, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
