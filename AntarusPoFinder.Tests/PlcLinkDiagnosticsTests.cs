using System.Net;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class PlcLinkDiagnosticsTests
{
    private static readonly PlcLinkCheckRequest Request = new("192.168.10.50", 2345, "nic-id");

    [Theory]
    [InlineData("usb")]
    [InlineData("ethernet")]
    [InlineData("")]
    public void Request_ReadsCurrentConfig_InEveryLoaderMode(string mode)
    {
        using var root = new TempDb();
        using var db = new Database(root.Path);
        var config = new ConfigService(db);
        config.SetLoaderConnectionMode(mode);
        config.SetLoaderPlcIp(" 192.168.10.50 ");
        config.SetLoaderLinkTimeoutMs(2345);
        config.SetLoaderNetworkAdapter("nic-id");
        Assert.Equal(Request, PlcLinkCheckRequest.FromConfig(config));

        config.SetLoaderPlcIp("192.168.20.50");
        config.SetLoaderLinkTimeoutMs(6543);
        Assert.Equal(Request with { Address = "192.168.20.50", TimeoutMs = 6543 },
            PlcLinkCheckRequest.FromConfig(config));
        config.SetLoaderLinkTimeoutMs(0);
        Assert.Equal(1500, PlcLinkCheckRequest.FromConfig(config).TimeoutMs);
    }

    [Theory]
    [InlineData(true, false, "Связь есть")]
    [InlineData(false, true, "отвечает на ping")]
    [InlineData(false, false, "не отвечает")]
    public async Task Probe_DistinguishesSsh_PingOnly_AndUnreachable(bool tcp, bool ping, string expected)
    {
        var pingCalls = 0;
        var result = await PlcLinkCheck.CheckAsync(" 192.168.10.50 ", 2345, default,
            (host, port, timeout, _) =>
            {
                Assert.Equal(Request.Address, host);
                Assert.Equal(22, port);
                Assert.Equal(Request.TimeoutMs, timeout);
                return Task.FromResult((tcp, tcp ? "192.168.10.1" : ""));
            },
            (host, timeout, _) =>
            {
                pingCalls++;
                Assert.Equal(Request.Address, host);
                Assert.Equal(Request.TimeoutMs, timeout);
                return Task.FromResult(ping);
            });
        Assert.Equal(tcp, result.Reachable);
        Assert.Contains(expected, result.Message);
        Assert.Equal(tcp ? 0 : 1, pingCalls);
        Assert.Equal(tcp ? "192.168.10.1" : "", result.LocalAddress);
        Assert.True(result.ElapsedMs >= 0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Probe_EmptyAddress_DoesNotOpenNetwork(string? address)
    {
        var result = await PlcLinkCheck.CheckAsync(address, 1, default,
            (_, _, _, _) => throw new InvalidOperationException("TCP не должен вызываться"),
            (_, _, _) => throw new InvalidOperationException("Ping не должен вызываться"));
        Assert.False(result.Reachable);
        Assert.Contains("не задан", result.Message);
        Assert.Equal(0, result.ElapsedMs);
    }

    [Theory]
    [InlineData(true, "Удалось.")]
    [InlineData(false, "Не удалось.")]
    public async Task Result_ShowsOutcome_Address_Adapter_Duration_AndFailureAdvice(bool reachable, string expected)
    {
        var registry = new LongOperationRegistry();
        var message = await PlcLinkDiagnostics.CheckAsync(Request, registry,
            (address, timeout) =>
            {
                Assert.Equal(Request.Address, address);
                Assert.Equal(Request.TimeoutMs, timeout);
                return Task.FromResult(new PlcLinkResult(reachable, "Ответ проверки", 123)
                    { LocalAddress = "192.168.10.1" });
            },
            (address, local) =>
            {
                Assert.Equal(Request.Address, address);
                Assert.Equal("192.168.10.1", local);
                return "USB-LAN (192.168.10.1)";
            });
        Assert.StartsWith(expected, message);
        Assert.Contains(Request.Address, message);
        Assert.Contains("USB-LAN (192.168.10.1)", message);
        Assert.Contains("123 мс", message);
        Assert.Contains("Ответ проверки", message);
        Assert.Contains("USB не проверяется", message);
        Assert.Equal(!reachable, message.Contains("Проверьте питание"));
        Assert.False(registry.AnyRunning);
        Assert.True(registry.TryBegin(LongOperationKind.PlcDeploy, "folder:other", "Заливка", out var lease, out _));
        lease!.Dispose();
    }

    [Fact]
    public async Task MissingAdapter_DoesNotChangeSuccessfulProbe()
    {
        var message = await PlcLinkDiagnostics.CheckAsync(Request, new LongOperationRegistry(),
            (_, _) => Task.FromResult(new PlcLinkResult(true, "SSH доступен", 1)),
            (_, _) => throw new InvalidOperationException("Адаптер отключён"));
        Assert.StartsWith("Удалось.", message);
        Assert.Contains("Адаптер (маршрут ОС): не определён", message);
    }

    [Fact]
    public async Task EmptyAddress_ResultExplainsWhereToConfigureIt()
    {
        var registry = new LongOperationRegistry();
        var message = await PlcLinkDiagnostics.CheckAsync(Request with { Address = "", Adapter = "" }, registry,
            (address, timeout) => PlcLinkCheck.CheckAsync(address, timeout), PlcLinkDiagnostics.DescribeAdapter);
        Assert.StartsWith("Не удалось. Адрес: не задан", message);
        Assert.Contains("0 мс", message);
        Assert.Contains("Адаптер (маршрут ОС): не определён", message);
        Assert.Contains("Выбор Loader: как в Loader", message);
        Assert.Contains("Задайте адрес ПЛК: Настройки → Лоадер", message);
        Assert.False(registry.AnyRunning);
    }

    [Theory]
    [InlineData("nic-id", "LAN (192.168.10.1)")]
    [InlineData("nic-id|192.168.0.1", "LAN (192.168.10.1)")]
    [InlineData("LAN", "LAN (192.168.10.1)")]
    [InlineData("", "как в Loader")]
    [InlineData("missing", "сохранённый адаптер недоступен (missing)")]
    public void SavedAdapter_IsDescribedByNameAndCurrentAddress(string selection, string expected)
    {
        Assert.Equal(expected, PlcLinkDiagnostics.DescribeSelection(selection,
            [new PlcNetworkAdapterInfo("nic-id", "LAN", "192.168.10.1", true)]));
    }

    [Fact]
    public async Task Exception_ShowsFailureAndReleasesLease()
    {
        var registry = new LongOperationRegistry();
        var message = await PlcLinkDiagnostics.CheckAsync(Request with { Address = "" }, registry,
            (_, _) => throw new InvalidOperationException("Ошибка сети"), (_, _) => "LAN");
        Assert.Contains("Не удалось. Адрес: не задан", message);
        Assert.Contains("Ошибка сети", message);
        Assert.Contains("Адаптер: не определён", message);
        Assert.Contains("мс", message);
        Assert.Contains("Проверьте", message);
        Assert.False(registry.AnyRunning);
    }

    [Fact]
    public async Task PendingProbe_ReturnsControl_BlocksDuplicateAndDeploy_ThenReleases()
    {
        var registry = new LongOperationRegistry();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<PlcLinkResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = PlcLinkDiagnostics.CheckAsync(Request, registry, (_, _) =>
        {
            started.SetResult();
            return finish.Task;
        }, (_, _) => "LAN");
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(pending.IsCompleted);
            var duplicate = await PlcLinkDiagnostics.CheckAsync(Request, registry,
                (_, _) => throw new InvalidOperationException("Повторный запуск"), (_, _) => "LAN");
            Assert.Contains("Дождитесь окончания", duplicate);
            Assert.False(registry.TryBegin(LongOperationKind.PlcDeploy, "folder:other", "Заливка", out _, out _));
            Assert.Null(registry.RestartBlockReason());
        }
        finally
        {
            finish.TrySetResult(new PlcLinkResult(false, "Нет ответа", 2));
            await pending;
        }
        Assert.False(registry.AnyRunning);
    }

    [Fact]
    public async Task RunningDeploy_RefusesProbeWithoutNetworkAccess()
    {
        var registry = new LongOperationRegistry();
        Assert.True(registry.TryBegin(LongOperationKind.PlcDeploy, "folder:other", "Заливка", out var lease, out _));
        using (lease)
        {
            var message = await PlcLinkDiagnostics.CheckAsync(Request, registry,
                (_, _) => throw new InvalidOperationException("Сеть нельзя трогать"), (_, _) => "LAN");
            Assert.Contains("Заливка", message);
            Assert.Contains("Дождитесь окончания", message);
            Assert.Single(registry.Active);
        }
    }

    [Fact]
    public void LfsBuild_DoesNotConflictWithProbe()
    {
        var registry = new LongOperationRegistry();
        Assert.True(registry.TryBegin(LongOperationKind.LfsBuild, "folder:other", "Сборка", out var build, out _));
        using (build)
        {
            Assert.True(registry.TryBegin(LongOperationKind.PlcLinkCheck, "", "Проверка", out var check, out _));
            check!.Dispose();
        }
    }

    [Fact]
    public void Adapter_UsesActualLocalAddress_AndDoesNotGuessDnsRoute()
    {
        Assert.Contains(IPAddress.Loopback.ToString(), PlcLinkDiagnostics.DescribeAdapter("127.0.0.1", "127.0.0.1"));
        Assert.Contains(IPAddress.Loopback.ToString(), PlcLinkDiagnostics.DescribeAdapter("127.0.0.1", ""));
        Assert.Equal(PlcLinkDiagnostics.DescribeAdapter("127.0.0.1", "127.0.0.1"),
            PlcLinkDiagnostics.DescribeAdapter("127.0.0.1", "::ffff:127.0.0.1"));
        Assert.Equal("не определён", PlcLinkDiagnostics.DescribeAdapter("plc.example.invalid", ""));
        Assert.Equal("не определён", PlcLinkDiagnostics.DescribeAdapter("", ""));
    }
}
