using System;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services.RemoteAssist;
using Xunit;

namespace AntarusPoFinder.Tests;

public sealed class TicketRemoteAvailabilityTests
{
    private static Ticket Ticket() => new() { Id = "test", Type = TicketType.FwBug, Status = TicketStatus.Open, RustDeskId = "123456789" };

    [Fact]
    public void SandboxClearlyExplainsIsolation()
    {
        Assert.Contains("Тестовая копия", TicketRemoteAccess.DescribeAvailability(Ticket(), TicketVisibility.Programmer, true, false));
    }

    [Fact]
    public void NotOpenedExpiredAndConsumedHaveDifferentExplanations()
    {
        var ticket = Ticket();
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        Assert.Contains("не открыт", TicketRemoteAccess.DescribeAvailability(ticket, TicketVisibility.Programmer, false, false, now));
        ticket.RemoteAccessExpiresAt = now.AddMinutes(-1).ToString("O");
        Assert.Contains("истёк", TicketRemoteAccess.DescribeAvailability(ticket, TicketVisibility.Programmer, false, false, now));
        ticket.RemoteAccessExpiresAt = now.AddMinutes(10).ToString("O");
        Assert.Contains("использован", TicketRemoteAccess.DescribeAvailability(ticket, TicketVisibility.Programmer, false, false, now));
        ticket.RemoteAccessPassword = TicketRemoteAccess.Encrypt("ExamplePassword1");
        Assert.Contains("можно подключиться", TicketRemoteAccess.DescribeAvailability(ticket, TicketVisibility.Programmer, false, false, now), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("программист", TicketRemoteAccess.DescribeAvailability(ticket, TicketVisibility.Naladchik, false, false, now));
    }

    [Fact]
    public void ManualRequestRequiresFreshExplicitNaladchikRequestAndRealId()
    {
        var now = DateTimeOffset.UtcNow;
        var ticket = Ticket();
        ticket.CreatedByRole = TicketVisibility.Naladchik;
        ticket.CreatedAt = now.AddMinutes(-3).ToString("O");
        ticket.Text = TicketRemoteAccess.ManualRequestMarker + " проверка";
        Assert.True(TicketRemoteAccess.CanRequestManualApproval(ticket, now));
        ticket.CreatedAt = now.AddMinutes(-31).ToString("O");
        Assert.False(TicketRemoteAccess.CanRequestManualApproval(ticket, now));
        ticket.CreatedAt = now.AddMinutes(1).ToString("O");
        Assert.False(TicketRemoteAccess.CanRequestManualApproval(ticket, now));
        ticket.CreatedAt = now.AddMinutes(-3).ToString("O");
        ticket.CreatedByRole = TicketVisibility.Programmer;
        Assert.False(TicketRemoteAccess.CanRequestManualApproval(ticket, now));
        ticket.CreatedByRole = TicketVisibility.Naladchik;
        ticket.Text = "обычный баг";
        Assert.False(TicketRemoteAccess.CanRequestManualApproval(ticket, now));
        ticket.Text = TicketRemoteAccess.ManualRequestMarker;
        ticket.RemoteAccessUpdatedAt = now.ToString("O");
        Assert.False(TicketRemoteAccess.CanRequestManualApproval(ticket, now));
        ticket.RemoteAccessUpdatedAt = "";
        ticket.RustDeskId = "123 --malicious";
        Assert.False(TicketRemoteAccess.CanRequestManualApproval(ticket, now));
        ticket.RustDeskId = "123456789";
        ticket.Status = TicketStatus.Closed;
        Assert.False(TicketRemoteAccess.CanRequestManualApproval(ticket, now));
    }
}
