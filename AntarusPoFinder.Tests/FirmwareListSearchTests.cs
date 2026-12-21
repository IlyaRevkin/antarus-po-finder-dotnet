using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Domain;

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
