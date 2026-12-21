using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

/// <summary>Сводка «сколько инструкций осталось написать». Просьба Ильи 21.12.2026: отправить
/// руководителю таблицу, где подряд идущие версии одной линейки стоят ОДНОЙ строкой — «те же НГР
/// XL 2.4.1321.0001 до 2.4.1321.0015, там будет одна инструкция».</summary>
public class InstructionRangeSummaryTests
{
    private static MissingInstructionEntry Entry(string version, string subtype = "XL", bool opc = false, bool stub = false) =>
        new(new FwVersionRecord
        {
            GroupName = "НГР",
            SubtypeName = subtype,
            CtrlName = "SMH4",
            VersionRaw = version,
            IsOpc = opc,
        }, VersionDirectory: "", FirmwareDirectory: "", FirmwareDirectoryModified: default, HasStub: stub);

    [Fact]
    public void ConsecutiveVersionsOfOneLineBecomeOneRow()
    {
        var entries = Enumerable.Range(1, 15).Select(n => Entry($"2.4.1321.{n:D4}")).ToList();
        var rows = InstructionRangeSummary.Group(entries);

        var row = Assert.Single(rows);
        Assert.Equal("2.4.1321.0001–0015", row.VersionRange);
        Assert.Equal(15, row.Count);
        Assert.Equal("НГР", row.GroupName);
    }

    /// <summary>Пропуск в середине — ДВА пробела, а не один длинный: между ними инструкция уже
    /// написана, и склейка обещала бы работу, которой нет.</summary>
    [Fact]
    public void AGapSplitsTheRange()
    {
        var rows = InstructionRangeSummary.Group(new[]
        {
            Entry("2.4.1321.0001"), Entry("2.4.1321.0002"),
            Entry("2.4.1321.0007"), Entry("2.4.1321.0008"), Entry("2.4.1321.0009"),
        });

        Assert.Equal(2, rows.Count);
        Assert.Equal("2.4.1321.0001–0002", rows[0].VersionRange);
        Assert.Equal("2.4.1321.0007–0009", rows[1].VersionRange);
    }

    [Fact]
    public void DifferentCabinetsAndOpcStayApart()
    {
        var rows = InstructionRangeSummary.Group(new[]
        {
            Entry("2.4.1321.0001"),
            Entry("2.4.1321.0002", subtype: "КПЧ"),
            Entry("2.4.1321.0002", opc: true),
        });

        Assert.Equal(3, rows.Count);
        Assert.Contains(rows, r => r.Kind == "ОПЦ");
        // Одна версия — диапазона нет, печатается просто номер.
        Assert.All(rows, r => Assert.DoesNotContain("–", r.VersionRange));
    }

    [Fact]
    public void TheTableCarriesATotalLine()
    {
        var text = InstructionRangeSummary.Build(InstructionRangeSummary.Group(new[]
        {
            Entry("2.4.1321.0001"), Entry("2.4.1321.0002"), Entry("2.4.1400.0005"),
        }));

        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("Тип", lines[0].Split(InstructionRangeSummary.Separator)[0]);
        Assert.Contains("ИТОГО", lines[^1]);
        Assert.Contains("инструкций написать: 2", lines[^1]);
        // Версий всего три, хотя строк в таблице две: объём работы и объём версий — разные числа.
        Assert.Contains("3", lines[^1]);
    }

    /// <summary>Заглушка хотя бы у одной версии диапазона означает, что документ уже начат: он
    /// один на весь диапазон, и места, где его начали, достаточно одного.</summary>
    [Fact]
    public void AStubAnywhereInTheRangeMarksItStarted()
    {
        var rows = InstructionRangeSummary.Group(new[]
        {
            Entry("2.4.1321.0001"), Entry("2.4.1321.0002", stub: true),
        });

        Assert.True(Assert.Single(rows).HasStub);
    }
}
