using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Authentication;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Infrastructure;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public sealed class ItSettingsTests
{
    private static BridgeSettings Settings(string password = "  тестовый пароль !  ") => new()
    {
        Address = "bridge.example.test", Port = 8443, UseTls = true,
        UserName = "тестовый-логин", Password = password,
    };

    private sealed class Connection(Func<BridgeEndpoint, CancellationToken, Task> connect) : IBridgeConnection
    {
        public int Calls { get; private set; }
        public Task ConnectAsync(BridgeEndpoint endpoint, CancellationToken token)
        {
            Calls++;
            return connect(endpoint, token);
        }
    }

    [Theory]
    [InlineData("administrator", false)]
    [InlineData("naladchik", false)]
    [InlineData("programmer", false)]
    [InlineData("superadmin", true)]
    [InlineData("SUPERADMIN", false)]
    [InlineData(null, false)]
    public void Visibility_UsesTheSameSuperAdminRuleAsActions(string? role, bool allowed)
    {
        Assert.Equal(allowed, RolesConfig.CanAccessIt(role));
        Assert.Equal(allowed, ItSettingsService.CanAccess(role));
        if (role is not null && RolesConfig.RoleAccess.TryGetValue(role, out var pages))
            Assert.Equal(allowed, pages.Contains("it"));
    }

    [Theory]
    [InlineData("administrator")]
    [InlineData("naladchik")]
    [InlineData("programmer")]
    public async Task ForbiddenActions_DoNotReadSecretsWriteSettingsOrTouchNetwork(string role)
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        cfg.SetRole("superadmin");
        var connection = new Connection((_, _) => Task.CompletedTask);
        var directoryCalls = 0;
        var service = new ItSettingsService(cfg, new BridgeConnectionProbe(connection), _ => { directoryCalls++; return true; });
        service.SaveSettings(Settings());
        var encryptedPassword = cfg.Get("bridge_password");
        // Роль меняется у уже созданного сервиса: права нельзя кешировать при открытии раздела.
        cfg.SetRole(role);

        Assert.Throws<UnauthorizedAccessException>(() => service.LoadSettings());
        Assert.Throws<UnauthorizedAccessException>(() => service.SaveSettings(Settings("другой пароль")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.CheckConnectionAsync(Settings()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ReadDiagnosticsAsync());
        Assert.Equal(encryptedPassword, cfg.Get("bridge_password"));
        Assert.Equal(0, connection.Calls);
        Assert.Equal(0, directoryCalls);
    }

    [Fact]
    public void Credentials_AreEncryptedAndRoundTripAfterReopeningDatabase()
    {
        using var file = new TempDb();
        var input = Settings();
        using (var db = new Database(file.Path))
        {
            var cfg = new ConfigService(db);
            cfg.SetRole("superadmin");
            new ItSettingsService(cfg).SaveSettings(input);
            foreach (var (key, plain) in new[] { ("bridge_user", input.UserName), ("bridge_password", input.Password) })
            {
                var stored = db.GetSetting(key);
                Assert.StartsWith("enc:", stored);
                Assert.DoesNotContain(plain, stored);
                Assert.Equal(plain, ConfigFileCrypto.TryDecrypt(Convert.FromBase64String(stored[4..])));
            }
            Assert.DoesNotContain(input.Password, input.ToString()!);
        }
        using var reopened = new Database(file.Path);
        var loaded = new ItSettingsService(new ConfigService(reopened)).LoadSettings();
        Assert.Equal(input.UserName, loaded.UserName);
        Assert.Equal(input.Password, loaded.Password);
        Assert.Equal(input.Address, loaded.Address);
        Assert.Equal(input.Port, loaded.Port);
        Assert.True(loaded.UseTls);
    }

    [Theory]
    [InlineData("открытый-текст")]
    [InlineData("enc:не-base64")]
    [InlineData("enc:AAAA")]
    public void PlaintextOrCorruptCredentials_AreNotAccepted(string stored)
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        cfg.SetRole("superadmin");
        cfg.Set("bridge_user", stored);
        cfg.Set("bridge_password", stored);
        var loaded = new ItSettingsService(cfg).LoadSettings();
        Assert.Equal("", loaded.UserName);
        Assert.Equal("", loaded.Password);
    }

    [Fact]
    public async Task Probe_DeadlineAppliesEvenIfConnectionIgnoresCancellation()
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken passedToken = default;
        var connection = new Connection((_, token) => { passedToken = token; return pending.Task; });
        var watch = Stopwatch.StartNew();
        var result = await new BridgeConnectionProbe(connection, TimeSpan.FromMilliseconds(60))
            .CheckAsync(Settings()).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(result.Ok);
        Assert.Contains("не ответил", result.Message);
        Assert.Contains("порт", result.Message);
        Assert.InRange(result.ElapsedMilliseconds, 1, 1500);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
        Assert.True(passedToken.IsCancellationRequested);
        pending.SetResult();
    }

    [Theory]
    [InlineData(SocketError.HostNotFound, "DNS")]
    [InlineData(SocketError.ConnectionRefused, "отклонил")]
    [InlineData(SocketError.NetworkUnreachable, "сети")]
    public async Task Probe_ExplainsNetworkErrors(SocketError error, string expected)
    {
        var connection = new Connection((_, _) => Task.FromException(new SocketException((int)error)));
        var result = await new BridgeConnectionProbe(connection).CheckAsync(Settings());
        Assert.False(result.Ok);
        Assert.Contains(expected, result.Message);
    }

    [Fact]
    public async Task Probe_TlsFailureAndUnexpectedError_DoNotExposeExceptionText()
    {
        foreach (var exception in new Exception[] { new AuthenticationException("секрет"), new IOException("секрет") })
        {
            var result = await new BridgeConnectionProbe(new Connection((_, _) => Task.FromException(exception))).CheckAsync(Settings());
            Assert.False(result.Ok);
            Assert.DoesNotContain("секрет", result.Message);
            Assert.Contains(exception is AuthenticationException ? "TLS" : "настройки", result.Message);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Probe_PassesOnlyEndpointAndDoesNotClaimAuthentication(bool tls)
    {
        var connection = new Connection((endpoint, _) =>
        {
            Assert.Equal(new BridgeEndpoint("bridge.example.test", 8443, tls), endpoint);
            return Task.CompletedTask;
        });
        var settings = new BridgeSettings { Address = "bridge.example.test", Port = 8443, UseTls = tls };
        var result = await new BridgeConnectionProbe(connection).CheckAsync(settings);
        Assert.True(result.Ok);
        Assert.Contains(tls ? "TLS" : "TCP", result.Message);
        Assert.Contains("пока не реализована", result.Message);
    }

    [Theory]
    [InlineData("https://user:secret@example.test", 443, true)]
    [InlineData("https://example.test/secret", 443, true)]
    [InlineData("https://example.test", 443, false)]
    [InlineData("https://example.test:443", 8443, true)]
    [InlineData("example.test", 0, true)]
    [InlineData("example.test", 65536, true)]
    [InlineData("", 443, true)]
    public async Task Probe_InvalidSettingsAreRejectedBeforeConnecting(string address, int port, bool tls)
    {
        var connection = new Connection((_, _) => Task.CompletedTask);
        var result = await new BridgeConnectionProbe(connection).CheckAsync(new BridgeSettings { Address = address, Port = port, UseTls = tls });
        Assert.False(result.Ok);
        Assert.NotEmpty(result.Message);
        Assert.Equal(0, connection.Calls);
        Assert.DoesNotContain("secret", result.Message);
    }

    [Fact]
    public async Task Diagnostics_TracksRealConfigIoPersistsAndDoesNotMixRoots()
    {
        using var machines = new TwoMachines();
        machines.SetSharedRoot();
        machines.CfgA.SetRole("superadmin");
        var service = new ItSettingsService(machines.CfgA, directoryExists: _ => true);
        var before = await service.ReadDiagnosticsAsync();
        Assert.Null(before.LastReadAt);
        Assert.Null(before.LastWriteAt);

        await ConfigSyncService.ExportAsync(machines.SvcA, machines.Root.Path, "тест");
        await ConfigSyncService.CheckForUpdateAsync(machines.SvcA);
        var after = await service.ReadDiagnosticsAsync();
        Assert.True(after.Available);
        Assert.NotNull(after.LastWriteAt);
        Assert.NotNull(after.LastReadAt);
        Assert.Equal(machines.Root.Path, machines.CfgA.RootPath());
        Assert.Equal(SharedDataSourceKind.FileShare, machines.CfgA.SharedDataSource().Kind);

        // Новое подключение к той же локальной БД подтверждает, что отметки переживают перезапуск.
        using (var reopened = new Database(machines.PathA))
        {
            var stamps = new ConfigService(reopened).SharedDataLastAccess(machines.CfgA.SharedDataSource());
            Assert.Equal(after.LastReadAt, stamps.ReadAt);
            Assert.Equal(after.LastWriteAt, stamps.WriteAt);
        }
        machines.CfgA.SetRootPath("другая-папка");
        var another = await service.ReadDiagnosticsAsync();
        Assert.Null(another.LastReadAt);
        Assert.Null(another.LastWriteAt);
    }

    [Fact]
    public async Task Diagnostics_TimeoutReusesPendingIoAndDoesNotInventSuccess()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        cfg.SetRole("superadmin");
        using var gate = new ManualResetEventSlim();
        var calls = 0;
        var service = new ItSettingsService(cfg, directoryExists: _ =>
        {
            Interlocked.Increment(ref calls);
            gate.Wait();
            return false;
        }, diagnosticsTimeout: TimeSpan.FromMilliseconds(50));
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var result = await service.ReadDiagnosticsAsync().WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Null(result.Available);
                Assert.Null(result.LastReadAt);
                Assert.Null(result.LastWriteAt);
                Assert.Contains("не отвечает", result.Message);
            }
            Assert.Equal(1, calls);
        }
        finally { gate.Set(); }
    }

    [Fact]
    public async Task BridgeSettingsAndLocalDiagnostics_DoNotEnterSharedConfigOrSwitchTransport()
    {
        using var machines = new TwoMachines();
        machines.SetSharedRoot();
        machines.CfgA.SetRole("superadmin");
        new ItSettingsService(machines.CfgA).SaveSettings(Settings());
        var exported = ConfigSyncService.Export(machines.SvcA, machines.Root.Path, "тест");
        var json = ConfigFileCrypto.TryDecrypt(File.ReadAllBytes(ConfigSyncService.ConfigPathFor(machines.Root.Path)));
        Assert.NotNull(json);
        Assert.DoesNotContain("bridge_", json!);
        Assert.DoesNotContain(ConfigService.SharedDataActivityKey, json!);
        Assert.DoesNotContain(Settings().Password, json!);
        Assert.IsType<FileShareDataSource>(machines.CfgA.SharedDataSource());
        Assert.Throws<NotSupportedException>(() => new BridgeDataSource(Settings().Endpoint()).CreateConfigTransport());
        Assert.Equal(machines.Root.Path, machines.CfgA.RootPath());
        await ConfigSyncService.CheckForUpdateAsync(machines.SvcB);
        Assert.NotNull(machines.CfgB.SharedDataLastAccess(machines.CfgB.SharedDataSource()).ReadAt);
    }
}
