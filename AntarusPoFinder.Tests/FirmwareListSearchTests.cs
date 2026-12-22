using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Domain;
using System.Linq;

namespace AntarusPoFinder.Tests;

/// <summary>Поиск в Настройках → Прошивки. Жалоба Ильи 21.12.2026: в списке набран номер заявки
/// ОПЦ (70102) — таблица пуста, хотя запись есть. Искали только по группе, подтипу, контроллеру,
/// версии, тегам и статусу, а у ОПЦ человек помнит заявку и серийник шкафа.</summary>
public class FirmwareListSearchTests
{
    private static FwVersionRecord Opc() => new()
    {
        GroupName = "КНС",
        SubtypeName = "КНС",
        CtrlName = "SMH4",
        VersionRaw = "2.1.0004.0004.20261214_0750",
        IsOpc = true,
        RequestNum = "70102",
        CabinetSn = "SNШ261235936",
        Filename = "knc_smh4_70102.psl",
        Tags = "",
        Status = "active",
    };

    [Theory]
    [InlineData("70102")]
    [InlineData("SNШ261235936")]
    [InlineData("snш261235936")]
    [InlineData("KNC_SMH4")]
    [InlineData("SMH4")]
    public void TheListFindsAnOpcVersionByWhatThePersonRemembers(string query)
        => Assert.True(SettingsView.FwRowMatches(Opc(), query.Trim().ToUpperInvariant()));

    [Fact]
    public void ANumberFromAnotherRequestStillDoesNotMatch()
        => Assert.False(SettingsView.FwRowMatches(Opc(), "70103"));
}

/// <summary>Фильтр ОПЦ в списке прошивок (просьба Ильи 21.12.2026: «добавь возможность отображать
/// или не отображать ОПЦ прошивки»). Разовых сборок в базе больше, чем обычных версий, и при
/// разборе обычных они забивают таблицу целиком.</summary>
public class FirmwareListOpcFilterTests
{
    private static FwVersionRecord Row(bool opc) => new()
    {
        GroupName = "КНС", SubtypeName = "КНС", CtrlName = "SMH4",
        VersionRaw = "2.1.0004.0004.20261214_0750", IsOpc = opc,
    };

    private static readonly FwVersionRecord[] Rows = { Row(true), Row(false), Row(true) };

    [Fact]
    public void ByDefault_EverythingIsShown()
    {
        Assert.Equal(3, SettingsView.FilterByOpc(Rows, SettingsView.OpcFilterAll).Count());
        Assert.Equal(3, SettingsView.FilterByOpc(Rows, null).Count());
    }

    [Fact]
    public void OnlyOpc_KeepsTheOneOffBuilds()
    {
        var kept = SettingsView.FilterByOpc(Rows, SettingsView.OpcFilterOnly).ToList();
        Assert.Equal(2, kept.Count);
        Assert.All(kept, r => Assert.True(r.IsOpc));
    }

    [Fact]
    public void WithoutOpc_KeepsTheOrdinaryVersions()
    {
        var kept = SettingsView.FilterByOpc(Rows, SettingsView.OpcFilterWithout).ToList();
        Assert.Single(kept);
        Assert.False(kept[0].IsOpc);
    }
}
