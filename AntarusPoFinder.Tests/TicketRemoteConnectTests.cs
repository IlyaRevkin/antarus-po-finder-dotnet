using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Core.Services.RemoteAssist;

namespace AntarusPoFinder.Tests;

public class TicketRemoteConnectTests
{
    [Fact]
    public void ReissueOnlyByOwnerOnOriginMachineAndExpiresAfterThirtyMinutes()
    {
        var now = DateTimeOffset.UtcNow;
        var t = new Ticket { Type = TicketType.FwBug, Status = TicketStatus.Open,
            CreatedBy = "maintainer", CreatedByRole = TicketVisibility.Naladchik,
            MachineName = "WORKSTATION", RustDeskId = "123456789", Text = "обычный тикет",
            ManualRequestId = Guid.NewGuid().ToString("N"), RemoteAccessExpiresAt = now.AddMinutes(30).ToString("O"),
            RemoteAccessUpdatedAt = "2026-12-14T12:00:00.000" };
        Assert.True(TicketRemoteAccess.CanIssueManualRequest(t, TicketVisibility.Naladchik, "maintainer", "WORKSTATION"));
        Assert.False(TicketRemoteAccess.CanIssueManualRequest(t, TicketVisibility.Programmer, "maintainer", "WORKSTATION"));
        Assert.False(TicketRemoteAccess.CanIssueManualRequest(t, TicketVisibility.Naladchik, "other", "WORKSTATION"));
        Assert.False(TicketRemoteAccess.CanIssueManualRequest(t, TicketVisibility.Naladchik, "maintainer", "OTHER"));
        Assert.True(TicketRemoteAccess.ProgrammerCanRequest(t, TicketVisibility.Programmer, now));
        Assert.False(TicketRemoteAccess.ProgrammerCanRequest(t, TicketVisibility.Programmer, now.AddMinutes(31)));
        t.Status = TicketStatus.Closed;
        Assert.False(TicketRemoteAccess.CanIssueManualRequest(t, TicketVisibility.Naladchik, "maintainer", "WORKSTATION"));
        Assert.False(TicketRemoteAccess.ProgrammerCanRequest(t, TicketVisibility.Programmer, now));
    }
    [Theory]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    [InlineData("123456789", true)]
    public void ConnectActionRequiresTargetId(string? id, bool expected)
    {
        var ticket = new Ticket { Type = TicketType.FwBug, RustDeskId = id!,
            RemoteAccessPassword = TicketRemoteAccess.Encrypt("Synthetic123"),
            RemoteAccessExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10).ToString("O") };

        Assert.Equal(expected, TicketBoard.CanConnectRemote(ticket));
    }

    [Fact]
    public void ConnectActionIsHiddenWithoutTicket()
    {
        Assert.False(TicketBoard.CanConnectRemote(null));
    }
}
