using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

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
        var ticket = new Ticket { RustDeskId = id! };

        Assert.Equal(expected, TicketBoard.CanConnectRemote(ticket));
    }

    [Fact]
    public void ConnectActionIsHiddenWithoutTicket()
    {
        Assert.False(TicketBoard.CanConnectRemote(null));
    }
}
