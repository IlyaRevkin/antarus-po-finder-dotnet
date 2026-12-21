using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public partial class LoaderBackendTests
{
    private const string AutomationScript = """
        $command = $args[0]
        Add-Content "$PSScriptRoot/calls" $command
        if ($command -eq '--capabilities') {
            if ([Console]::In.ReadToEnd().Length) { exit 10 }
            if (Test-Path "$PSScriptRoot/old") {
                '{"protocolVersion":1,"actions":["deploy"]}'
            } else {
                '{"protocolVersion":1,"actions":["deploy","checkConnection"],"artifactTypes":["psl","lfs"],"buildArtifactTypes":["psl"],"preparations":["none"],"events":["completed"],"connectionSettingsApi":1,"connectionCheckResult":1}'
            }
            exit 0
        }
        $line = [Console]::In.ReadLine()
        if ($command -eq '--connection-settings') {
            if ($line -cne '{"schemaVersion":1,"operation":"read"}' -or [Console]::In.ReadToEnd().Length) { exit 11 }
            [Console]::Error.WriteLine('private-password')
            if (Test-Path "$PSScriptRoot/response") { Get-Content "$PSScriptRoot/response"; exit 0 }
            '{"schemaVersion":1,"ok":true,"connection":{"revision":"r1","settings":{"login":"private-user","password":"private-password"}}}'
            exit 0
        }
        if ($command -ne '--stdio') { exit 12 }
        $request = $line | ConvertFrom-Json
        $id = $request.operationId
        if (!$id -or $request.protocolVersion -ne 1) { exit 13 }
        if (Test-Path "$PSScriptRoot/old") {
            if ($request.PSObject.Properties['expectedSettingsRevision']) { exit 14 }
        } elseif ($request.expectedSettingsRevision -cne 'r1') { exit 15 }
        if ($request.action -eq 'checkConnection') {
            [Console]::Error.WriteLine('private-token')
            [Console]::WriteLine(('{"protocolVersion":1,"operationId":"ID","event":"log","message":"private-token"}').Replace('ID',$id))
            $event = '{"protocolVersion":1,"operationId":"ID","event":"completed","message":"private-password","warnings":["private-token"],"connectionCheck":{"host":"plc.test","adapter":{"displayName":"LAN","identityToken":"private-token"}}}'
            if (Test-Path "$PSScriptRoot/event") { $event = Get-Content "$PSScriptRoot/event" }
            [Console]::WriteLine($event.Replace('ID',$id))
        } elseif ($request.action -eq 'deploy') {
            if ($request.expectedSettingsRevision) {
                [Console]::Error.WriteLine('private-password')
                [Console]::WriteLine(('{"protocolVersion":1,"operationId":"ID","event":"log","message":"private-token"}').Replace('ID',$id))
                [Console]::WriteLine(('{"protocolVersion":1,"operationId":"ID","event":"completed","message":"private-password","warnings":["private-token"]}').Replace('ID',$id))
            } else {
                [Console]::WriteLine(('{"protocolVersion":1,"operationId":"ID","event":"completed"}').Replace('ID',$id))
            }
        } else { exit 16 }
        $null = [Console]::In.ReadToEnd()
        """;

    private static SegneticsLoaderBackend ConnectionBackend(TempRoot root) =>
        CreatePowerShellBackend(WriteScript(root.Path, AutomationScript));

    private static LoaderRequest Deployment(TempRoot root, string? revision = null)
    {
        var source = Path.Combine(root.Path, "test.lfs");
        File.WriteAllText(source, "payload");
        return Request(source) with { ExpectedSettingsRevision = revision };
    }

    [Fact]
    public async Task Capabilities_AreCachedAndUsedForCheckAndDeploy()
    {
        using var root = new TempRoot();
        var backend = ConnectionBackend(root);
        var api = await backend.GetCapabilitiesAsync();
        Assert.Equal(1, api.ProtocolVersion);
        Assert.True(api.SupportsConnectionCheck);
        Assert.Contains("lfs", api.ArtifactTypes);
        Assert.Equal("psl", Assert.Single(api.BuildArtifactTypes));
        Assert.Equal("none", Assert.Single(api.Preparations));
        Assert.Equal("completed", Assert.Single(api.Events));

        var check = await backend.CheckConnectionAsync();
        Assert.True(check.Ok, check.Message);
        Assert.Equal("plc.test", check.Host);
        Assert.Equal("LAN", check.Adapter);
        Assert.Equal("r1", check.Revision);
        var progress = new CollectingProgress();
        var result = await backend.RunAsync(Deployment(root, check.Revision), progress, default);
        Assert.True(result.Success, result.Message);
        // Сообщения Loader человеку ПОКАЗЫВАЮТСЯ (без них наладчик у шкафа слеп), но проходят
        // чистку значений — см. LoaderLogSanitizer и памятку 2.10.5: «показывать только
        // отфильтрованные сообщения без учётных данных».
        Assert.Equal(new[] { "--capabilities", "--connection-settings", "--stdio", "--connection-settings", "--stdio" },
            File.ReadAllLines(Path.Combine(root.Path, "calls")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyDeploy_NeverProbesImplicitly(bool probe)
    {
        using var root = new TempRoot();
        File.WriteAllText(Path.Combine(root.Path, "old"), "");
        var backend = ConnectionBackend(root);
        if (probe) Assert.False((await backend.CheckConnectionAsync()).Ok);
        var result = await backend.RunAsync(Deployment(root), new CollectingProgress(), default);
        Assert.True(result.Success, result.Message);
        // Возможности спрашиваются ОДИН раз за жизнь объекта и кешируются. Заливка на старом
        // Loader от этого не меняется: ни expectedSettingsRevision, ни лишних запусков --stdio.
        Assert.Equal(new[] { "--capabilities", "--stdio" },
            File.ReadAllLines(Path.Combine(root.Path, "calls")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deploy_DoesNotFallBackWhenCheckIsRequired(bool supported)
    {
        using var root = new TempRoot();
        if (!supported) File.WriteAllText(Path.Combine(root.Path, "old"), "");
        var backend = ConnectionBackend(root);
        await backend.GetCapabilitiesAsync();
        var result = await backend.RunAsync(Deployment(root, supported ? null : "r1"), new CollectingProgress(), default);
        if (supported)
        {
            // Новый Loader: ревизию не передали — заливка сама проверяет связь и идёт дальше.
            Assert.True(result.Success, result.Message);
            Assert.Contains("--stdio", File.ReadAllLines(Path.Combine(root.Path, "calls")));
        }
        else
        {
            // Старый Loader не умеет проверять связь — значит и обещанную проверку выполнить
            // нечем: заливка с требованием проверки останавливается, а не идёт вслепую.
            Assert.False(result.Success);
            Assert.Equal("--capabilities", Assert.Single(File.ReadAllLines(Path.Combine(root.Path, "calls"))));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad-json")]
    [InlineData("""{"protocolVersion":2,"actions":["checkConnection"]}""")]
    public async Task UnsupportedCapabilities_AreEmpty(string response)
    {
        using var root = new TempRoot();
        var backend = CreatePowerShellBackend(WriteScript(root.Path, $"'{response}'"));
        Assert.Same(LoaderCapabilities.None, await backend.GetCapabilitiesAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"protocolVersion":1,"operationId":"ID","event":"failed","error":{"message":"private-password private-token"}}""")]
    [InlineData("""{"protocolVersion":1,"operationId":"other","event":"completed","connectionCheck":{"host":"private-token"}}""")]
    [InlineData("private-password")]
    public async Task ConnectionCheck_DoesNotExposeSecrets(string? checkEvent)
    {
        using var root = new TempRoot();
        if (checkEvent != null) File.WriteAllText(Path.Combine(root.Path, "event"), checkEvent);
        var check = await ConnectionBackend(root).CheckConnectionAsync();
        Assert.Equal(checkEvent is null, check.Ok);
        Assert.DoesNotContain("private-", check + JsonSerializer.Serialize(check));
    }

    [Theory]
    [InlineData("""{"schemaVersion":1,"ok":true,"connection":{"revision":"R1"}}""", true)]
    [InlineData("""{"schemaVersion":2,"ok":true,"connection":{"revision":"r1"}}""", false)]
    [InlineData("""{"schemaVersion":1,"ok":false,"connection":{"revision":"r1"}}""", false)]
    [InlineData("private-password", false)]
    public async Task Deploy_StopsBeforeStdioIfRevisionCannotBeConfirmed(string response, bool changed)
    {
        using var root = new TempRoot();
        var backend = ConnectionBackend(root);
        File.WriteAllText(Path.Combine(root.Path, "response"), response);
        var progress = new CollectingProgress();
        var result = await backend.RunAsync(Deployment(root, "r1"), progress, CancellationToken.None);
        Assert.False(result.Success);
        if (changed) Assert.Contains("Настройки Loader изменились", result.Message);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(result));
        Assert.Empty(progress.Reports);
        _ = progress;
        Assert.Equal(new[] { "--capabilities", "--connection-settings" }, File.ReadAllLines(Path.Combine(root.Path, "calls")));
    }
}

public class LoaderLogSanitizerTests
{
    /// <summary>Памятка 2.10.5 требует не выпускать наружу учётные данные: ответ настроек может
    /// содержать пароль открытым текстом, а Loader способен повторить его в журнале.</summary>
    [Theory]
    [InlineData("connect user=plc password=Secret123 host=10.0.0.5", "Secret123")]
    [InlineData("Пароль: Секрет123", "Секрет123")]
    [InlineData("ssh://admin:Secret123@10.0.0.5", "Secret123")]
    [InlineData("identityToken: abc.def.ghi", "abc.def.ghi")]
    public void CredentialsNeverReachTheOperator(string message, string secret)
    {
        var clean = AntarusPoFinder.Core.Loader.LoaderLogSanitizer.Clean(message);
        Assert.DoesNotContain(secret, clean);
        Assert.Contains("***", clean);
    }

    /// <summary>Чистка не имеет права съесть сам разговор: ради этого текста наладчик и смотрит
    /// в журнал у шкафа.</summary>
    [Fact]
    public void TheMessageItselfSurvives()
    {
        const string message = "serial speed marker not found в проекте КПЧ_SMH5_v3.42.2";
        Assert.Equal(message, AntarusPoFinder.Core.Loader.LoaderLogSanitizer.Clean(message));
    }
}
