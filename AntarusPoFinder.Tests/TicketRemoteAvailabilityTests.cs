using System;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services.RemoteAssist;
using AntarusPoFinder.App.Services;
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
        Assert.True(TicketRemoteAccess.ProgrammerCanRequest(ticket, TicketVisibility.Programmer, now));
        Assert.False(TicketRemoteAccess.ProgrammerCanRequest(ticket, TicketVisibility.Naladchik, now));
        ticket.CreatedByRole = "superadmin";
        Assert.True(TicketRemoteAccess.CanRequestManualApproval(ticket, now));
        ticket.CreatedByRole = TicketVisibility.Naladchik;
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
        Assert.False(TicketRemoteAccess.ProgrammerCanRequest(ticket, TicketVisibility.Programmer, now));
    }

    [Fact]
    public void FailedGrantBeforePublicationKeepsFallbackButPossiblePublicationIsRevoked()
    {
        var now = DateTimeOffset.UtcNow;
        var ticket = Ticket();
        ticket.CreatedByRole = TicketVisibility.Naladchik;
        ticket.CreatedAt = now.AddMinutes(-1).ToString("O");
        ticket.Text = TicketRemoteAccess.ManualRequestMarker + " проверка";
        void Revoke() => ticket.RemoteAccessUpdatedAt = now.ToString("O");
        TicketRemoteAccessController.HandleFailedPublication(false, Revoke);
        Assert.True(TicketRemoteAccess.CanRequestManualApproval(ticket, now));
        TicketRemoteAccessController.HandleFailedPublication(true, Revoke);
        Assert.False(TicketRemoteAccess.CanRequestManualApproval(ticket, now));
    }

    [Fact]
    public void OnlyRequestAuthorOnOriginalMachineCanRevokeWithoutClosingTicket()
    {
        var now = DateTimeOffset.UtcNow;
        var ticket = Ticket(); ticket.CreatedByRole = TicketVisibility.Naladchik;
        ticket.CreatedBy = "operator"; ticket.MachineName = "WORKSTATION";
        ticket.CreatedAt = now.AddMinutes(-1).ToString("O");
        ticket.Text = TicketRemoteAccess.ManualRequestMarker + " проверка";
        Assert.True(TicketRemoteAccess.CanRevokeManualRequest(ticket, TicketVisibility.Naladchik, "operator", "WORKSTATION", now));
        Assert.False(TicketRemoteAccess.CanRevokeManualRequest(ticket, TicketVisibility.Programmer, "operator", "WORKSTATION", now));
        Assert.False(TicketRemoteAccess.CanRevokeManualRequest(ticket, TicketVisibility.Naladchik, "other", "WORKSTATION", now));
        Assert.False(TicketRemoteAccess.CanRevokeManualRequest(ticket, TicketVisibility.Naladchik, "operator", "OTHER", now));
        ticket.RemoteAccessUpdatedAt = now.ToString("O"); // событие отзыва, тикет остаётся открытым
        Assert.Equal(TicketStatus.Open, ticket.Status);
        Assert.False(TicketRemoteAccess.ProgrammerCanRequest(ticket, TicketVisibility.Programmer, now));
    }

    [Fact]
    public void RevocationSynchronizesToAnotherMachineWithoutClosingTicket()
    {
        using var machines = new AntarusPoFinder.Tests.TestHelpers.TwoMachines();
        machines.SetSharedRoot();
        machines.CfgA.Set("current_role", TicketVisibility.Naladchik);
        var ticket = Ticket(); ticket.CreatedBy = "profileA"; ticket.CreatedByRole = TicketVisibility.Naladchik;
        ticket.MachineName = Environment.MachineName; ticket.CreatedAt = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff");
        ticket.Text = TicketRemoteAccess.ManualRequestMarker + " проверка";
        machines.DbA.InsertTicketIfMissing(ticket);
        var created = TicketSyncService.BuildCreateEvent(ticket);
        machines.DbA.EnqueueTicketOutbox(created.Filename, created.Payload);
        TicketSyncService.FlushOutbox(machines.SvcA, machines.Root.Path);
        TicketSyncService.PullNewEvents(machines.SvcB, machines.Root.Path);
        var received = Assert.Single(machines.DbB.GetTickets());
        Assert.True(TicketRemoteAccess.ProgrammerCanRequest(received, TicketVisibility.Programmer));
        machines.SvcA.RemoteAccess.RevokeManualRequest(ticket);
        TicketSyncService.PullNewEvents(machines.SvcB, machines.Root.Path);
        received = Assert.Single(machines.DbB.GetTickets());
        Assert.Equal(TicketStatus.Open, received.Status);
        Assert.False(TicketRemoteAccess.ProgrammerCanRequest(received, TicketVisibility.Programmer));
    }
}
