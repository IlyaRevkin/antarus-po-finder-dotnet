using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Core.Services.RemoteAssist;

namespace AntarusPoFinder.Tests;

public class TicketRemoteConnectTests
{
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
