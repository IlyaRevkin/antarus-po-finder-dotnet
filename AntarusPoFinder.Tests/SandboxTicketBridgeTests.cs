using AntarusPoFinder.App.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

public sealed class SandboxTicketBridgeTests
{
    [Fact]
    public void ManualTicketUsesItsOwnRevocationChannel()
    {
        var ticket = new AntarusPoFinder.Core.Domain.Ticket { Text = AntarusPoFinder.Core.Services.RemoteAssist.TicketRemoteAccess.ManualRequestMarker + " проверка" };
        Assert.True(SandboxTicketBridge.IsManualRequest(ticket));
        ticket.Text = "Обычный тикет";
        Assert.False(SandboxTicketBridge.IsManualRequest(ticket));
        Assert.False(SandboxTicketBridge.IsManualRequest(null));
        ticket.ManualRequestId = Guid.NewGuid().ToString("N");
        Assert.True(SandboxTicketBridge.IsManualRequest(ticket));
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, true, true)]
    [InlineData(true, true, false, false)]
    public void ReportsDeliveryOnlyFromTheAuthoritativeChannel(bool lan, bool cloudConfigured, bool cloud, bool expected) =>
        Assert.Equal(expected, TicketRemoteSync.DeliveryConfirmed(lan, cloudConfigured, cloud));
    [Fact]
    public void SeamlessGrantRequiresProvenPrivateStorage()
    {
        Assert.False(TicketRemoteAccessController.CanUseSeamless);
        Assert.Throws<InvalidOperationException>(() => TicketRemoteAccessController.EnsureSeamlessStorageSafe(false));
        TicketRemoteAccessController.EnsureSeamlessStorageSafe(true);
    }
    [Fact]
    public void ChildStartsInOrdinaryProfileWithoutTestOverrides()
    {
        var names = new[] { "ANTARUS_TEST_APPDATA", "ANTARUS_TEST_INSTANCE_ID", "ANTARUS_FIRMWARE_TEST_SANDBOX", "ANTARUS_FIRMWARE_TEST_SOURCE" };
        var start = SandboxTicketBridge.StartInfo("AntarusPoFinder.App.exe");
        foreach (var name in names) Assert.False(start.Environment.ContainsKey(name));
        Assert.True(start.RedirectStandardInput);
        Assert.Contains(SandboxTicketBridge.Switch, start.ArgumentList);
    }

    [Fact]
    public void IdentityMustMatchOneActualVersionAndNeverTrustsSandboxLabel()
    {
        var request = new SandboxTicketBridge.Request("TEST 9900", "test-id", "");
        var empty = SandboxTicketBridge.ResolveTarget(request, Array.Empty<AntarusPoFinder.Core.Domain.FwVersionRecord>());
        Assert.Equal("", empty.Id);
        Assert.Contains("версия не подтверждена", empty.Label);
        var real = new AntarusPoFinder.Core.Domain.FwVersionRecord { SyncId = "test-id", SubtypeName = "КНС", CtrlName = "SMH4", VersionRaw = "2.0.0004.0009" };
        var matched = SandboxTicketBridge.ResolveTarget(request, new[] { real });
        Assert.Equal("test-id", matched.Id);
        Assert.Contains("2.0.0004.0009", matched.Label);
        Assert.DoesNotContain("9900", matched.Label);
        Assert.Equal("", SandboxTicketBridge.ResolveTarget(request, new[] { real, real }).Id);
    }

    [Theory]
    [InlineData("123e4567-e89b-12d3-a456-426614174000", true)]
    [InlineData("legacy_1", true)]
    [InlineData("../other", false)]
    [InlineData("", false)]
    public void RemoteSyncAcceptsOnlySafeTicketIds(string id, bool expected) =>
        Assert.Equal(expected, TicketRemoteSync.IsSafeId(id));

    [Theory]
    [InlineData(true, true, true, false, false)]
    [InlineData(true, false, true, true, true)]
    [InlineData(true, true, true, true, true)]
    [InlineData(true, true, false, false, true)]
    [InlineData(false, false, true, true, true)]
    [InlineData(false, false, false, false, false)]
    public void CloudIsAuthoritativeWhenEnabled(bool lanConfigured, bool lanOk, bool cloudConfigured, bool cloudOk, bool expected) =>
        Assert.Equal(expected, TicketRemoteSync.ChannelsConfirmed(lanConfigured, lanOk, cloudConfigured, cloudOk));

    [Fact]
    public void EnabledCloudWithPartialCredentialsRequiresConfirmationButDisabledCloudDoesNot()
    {
        var partial = new AntarusPoFinder.Core.Services.S3Settings("endpoint", "bucket", "region", "", "access", "", "", true);
        Assert.True(TicketRemoteSync.CloudMayBeInUse(partial));
        Assert.False(TicketRemoteSync.ChannelsConfirmed(true, true, TicketRemoteSync.CloudMayBeInUse(partial), false));
        var disabled = partial with { Enabled = false };
        Assert.False(TicketRemoteSync.CloudMayBeInUse(disabled));
        Assert.True(TicketRemoteSync.ChannelsConfirmed(true, true, TicketRemoteSync.CloudMayBeInUse(disabled), false));
    }
}
