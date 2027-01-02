using AntarusPoFinder.Core.Services.RemoteAssist;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public sealed class RustDeskServiceTests : IDisposable
{
    private readonly TempRoot _root = new();
    private readonly Func<string, bool>? _previousProbe = RustDeskService.FileExistsOverride;
    private readonly string? _previousConfigFolder = RustDeskService.ConfigFolderOverride;
    private readonly Func<string, string?>? _previousGetIdProbe = RustDeskService.GetIdProbeOverride;

    public RustDeskServiceTests()
    {
        RustDeskService.ConfigFolderOverride = Path.Combine(_root.Path, "config");
        RustDeskService.FileExistsOverride = _ => false;
        RustDeskService.GetIdProbeOverride = null;
    }

    public void Dispose()
    {
        RustDeskService.FileExistsOverride = _previousProbe;
        RustDeskService.ConfigFolderOverride = _previousConfigFolder;
        RustDeskService.GetIdProbeOverride = _previousGetIdProbe;
        _root.Dispose();
    }

    private void WriteConfig(string fileName, string content)
    {
        Directory.CreateDirectory(RustDeskService.ConfigFolderOverride!);
        File.WriteAllText(Path.Combine(RustDeskService.ConfigFolderOverride!, fileName), content);
    }

    [Theory]
    [InlineData("936234701\n", "936234701")]
    [InlineData(" \r\nRustDesk ID: 936234701 \t\r\n", "936234701")]
    [InlineData("ID: 123456", "123456")]
    public void ReadLocalId_EncryptedConfig_ReturnsIdFromProbe(string stdout, string expected)
    {
        WriteConfig("RustDesk.toml", "enc_id = '00vw3b5BwxNVEexBdL4f8TqXseQJ7zjgdv'");
        var configured = Path.Combine(_root.Path, "RustDesk.exe");
        RustDeskService.FileExistsOverride = path => path == configured;
        string? probedExe = null;
        RustDeskService.GetIdProbeOverride = path =>
        {
            probedExe = path;
            return stdout;
        };

        Assert.Equal(expected, RustDeskService.ReadLocalId(configured));
        Assert.Equal(configured, probedExe);
    }

    [Fact]
    public void ReadLocalId_ProbeTakesPrecedenceOverPlaintextConfig()
    {
        WriteConfig("RustDesk.toml", "id = '123456789'");
        RustDeskService.FileExistsOverride = _ => true;
        RustDeskService.GetIdProbeOverride = _ => "936234701\n";

        Assert.Equal("936234701", RustDeskService.ReadLocalId());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    [InlineData("no ID available")]
    [InlineData("ID: 12345")]
    [InlineData("password: 123456789")]
    public void ReadLocalId_EmptyOrInvalidProbe_FallsBackToPlaintextConfig(string? stdout)
    {
        RustDeskService.FileExistsOverride = _ => true;
        RustDeskService.GetIdProbeOverride = _ => stdout;

        Assert.Null(RustDeskService.ReadLocalId());

        WriteConfig("RustDesk.toml", "enc_id = '00vw3b5BwxNVEexBdL4f8TqXseQJ7zjgdv'");
        Assert.Null(RustDeskService.ReadLocalId());

        WriteConfig("RustDesk2.toml", "id = '123456789'");
        Assert.Equal("123456789", RustDeskService.ReadLocalId());
    }

    [Fact]
    public void ReadLocalId_EncryptedConfigWithoutExeOrProbe_ReturnsNull()
    {
        WriteConfig("RustDesk.toml", "enc_id = '00vw3b5BwxNVEexBdL4f8TqXseQJ7zjgdv'");

        Assert.Null(RustDeskService.ReadLocalId());
    }

    [Fact]
    public void ReadLocalId_MissingExe_DoesNotInvokeProbe()
    {
        WriteConfig("RustDesk.toml", "id = '123456789'");
        RustDeskService.GetIdProbeOverride = _ => throw new InvalidOperationException("No executable resolved.");

        Assert.Equal("123456789", RustDeskService.ReadLocalId());
    }

    [Fact]
    public void ReadLocalId_ProcessCannotStart_FallsBackToPlaintextConfig()
    {
        var configured = Path.Combine(_root.Path, "missing-RustDesk.exe");
        RustDeskService.FileExistsOverride = path => path == configured;
        WriteConfig("RustDesk.toml", "id = '123456789'");

        Assert.Equal("123456789", RustDeskService.ReadLocalId(configured));
    }

    [Theory]
    [InlineData("id = '123456789'")]
    [InlineData("  id = \"123456789\"  # local ID")]
    [InlineData("other = 'ignored'\r\n\tid\t=\t'123456789'\r\n[options]\r\nid = '987654321'")]
    public void ReadLocalId_ReturnsTopLevelId(string content)
    {
        WriteConfig("RustDesk.toml", content);

        Assert.Equal("123456789", RustDeskService.ReadLocalId());
    }

    [Theory]
    [InlineData("[options]\nid = '123456789'")]
    [InlineData("[other]\nid = '123456789'")]
    [InlineData("# id = '123456789'")]
    [InlineData("other_id = '123456789'")]
    [InlineData("id = '123abc'")]
    [InlineData("id = ''")]
    [InlineData("id = '123456789\"")]
    [InlineData("id = '123456789' trailing")]
    public void ReadLocalId_IgnoresNonTopLevelOrInvalidIds(string content)
    {
        WriteConfig("RustDesk.toml", content);

        Assert.Null(RustDeskService.ReadLocalId());
    }

    [Fact]
    public void ReadLocalId_MissingFolderOrFiles_ReturnsNull()
    {
        Assert.Null(RustDeskService.ReadLocalId());
        Directory.CreateDirectory(RustDeskService.ConfigFolderOverride!);
        Assert.Null(RustDeskService.ReadLocalId());
    }

    [Fact]
    public void ReadLocalId_PrefersRustDeskToml()
    {
        WriteConfig("RustDesk.toml", "id = '123456789'");
        WriteConfig("RustDesk2.toml", "id = '987654321'");

        Assert.Equal("123456789", RustDeskService.ReadLocalId());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[options]\nid = '111111111'")]
    [InlineData("id = 'invalid'")]
    public void ReadLocalId_FallsBackToRustDesk2Toml(string? firstContent)
    {
        if (firstContent is not null) WriteConfig("RustDesk.toml", firstContent);
        WriteConfig("RustDesk2.toml", "id = \"987654321\"");

        Assert.Equal("987654321", RustDeskService.ReadLocalId());
    }

    [Fact]
    public void BuildConfigToml_UsesArgumentsAndExactConsentProfile()
    {
        var expected = string.Join("\n", new[]
        {
            "rendezvous_server = ''",
            "nat_type = 0",
            "serial = 0",
            "",
            "[options]",
            "relay-server = 'relay.example.test:21117'",
            "custom-rendezvous-server = 'assist.example.test:21116'",
            "key = 'test-public-key='",
            "approve-mode = 'click'",
            "verification-method = 'use-temporary-password'",
            "enable-remote-restart = 'N'",
            "enable-remote-printer = 'N'",
            "enable-camera = 'N'",
            "enable-terminal = 'N'",
            "enable-block-input = 'N'",
            ""
        });

        Assert.Equal(expected, RustDeskService.BuildConfigToml(
            "assist.example.test:21116", "relay.example.test:21117", "test-public-key="));
    }

    [Fact]
    public void BuildConfigToml_RejectsValuesThatCouldInjectOptions()
    {
        foreach (var invalid in new[] { "bad'value", "bad\nvalue", "bad\rvalue" })
        {
            Assert.Throws<ArgumentException>(() => RustDeskService.BuildConfigToml(invalid, "relay", "key"));
            Assert.Throws<ArgumentException>(() => RustDeskService.BuildConfigToml("server", invalid, "key"));
            Assert.Throws<ArgumentException>(() => RustDeskService.BuildConfigToml("server", "relay", invalid));
        }
    }

    [Fact]
    public void ApplyConfig_CreatesFolderAndWritesThenReplacesConfig()
    {
        RustDeskService.ApplyConfig("assist.example.test", "relay.example.test", "first-test-key");
        var path = Path.Combine(RustDeskService.ConfigFolderOverride!, "RustDesk2.toml");
        Assert.Equal(RustDeskService.BuildConfigToml(
            "assist.example.test", "relay.example.test", "first-test-key"), File.ReadAllText(path));

        RustDeskService.ApplyConfig("next.example.test", "next-relay.example.test", "next-test-key");
        Assert.Equal(RustDeskService.BuildConfigToml(
            "next.example.test", "next-relay.example.test", "next-test-key"), File.ReadAllText(path));
    }

    [Fact]
    public void BuildConnectArguments_FormatsConnectCommand()
    {
        Assert.Equal("--connect 123456789", RustDeskService.BuildConnectArguments("123456789"));
    }

    [Theory]
    [InlineData(null, "--connect 123456789")]
    [InlineData("", "--connect 123456789")]
    [InlineData("synthetic-password!", "--connect 123456789 --password synthetic-password!")]
    public void BuildConnectArguments_FormatsOptionalPassword(string? password, string expected)
    {
        Assert.Equal(expected, RustDeskService.BuildConnectArguments("123456789", password));
    }

    [Theory]
    [InlineData("bad value")]
    [InlineData("bad\"value")]
    [InlineData("bad'value")]
    [InlineData("bad&value")]
    [InlineData("bad\nvalue")]
    [InlineData("bad\rvalue")]
    [InlineData("bad\tvalue")]
    [InlineData("bad\u00A0value")]
    public void BuildConnectArguments_RejectsInjectionInIdAndPassword(string invalid)
    {
        Assert.Throws<ArgumentException>(() => RustDeskService.BuildConnectArguments(invalid));
        Assert.Equal("id", Assert.Throws<ArgumentException>(() =>
            RustDeskService.BuildConnectArguments(invalid, "synthetic-password")).ParamName);
        Assert.Equal("password", Assert.Throws<ArgumentException>(() =>
            RustDeskService.BuildConnectArguments("123456789", invalid)).ParamName);
    }

    [Fact]
    public void BuildConnectArguments_RejectsNullId()
    {
        Assert.Throws<ArgumentNullException>(() => RustDeskService.BuildConnectArguments(null!));
        Assert.Throws<ArgumentNullException>(() => RustDeskService.BuildConnectArguments(null!, "synthetic-password"));
    }

    private static string[] ExeCandidates(string configuredPath) => new[]
    {
        configuredPath,
        Path.Combine(AppContext.BaseDirectory, "rustdesk", "RustDesk.exe"),
        Path.Combine(AppContext.BaseDirectory, "RustDesk.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RustDesk", "RustDesk.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "RustDesk", "RustDesk.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RustDesk", "RustDesk.exe")
    };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void ResolveExe_ProbesInOrderAndStopsAtFirstMatch(int foundIndex)
    {
        var configured = Path.Combine(_root.Path, "RustDesk.exe");
        var candidates = ExeCandidates(configured);
        var probed = new List<string>();
        RustDeskService.FileExistsOverride = path =>
        {
            probed.Add(path);
            return probed.Count > foundIndex;
        };

        Assert.Equal(candidates[foundIndex], RustDeskService.ResolveExe(configured));
        Assert.Equal(candidates.Take(foundIndex + 1), probed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void ResolveExe_EmptyConfiguration_StartsWithBundledCopy(string? configured)
    {
        RustDeskService.FileExistsOverride = _ => true;

        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "rustdesk", "RustDesk.exe"),
            RustDeskService.ResolveExe(configured));
    }

    [Fact]
    public void ResolveExe_NoMatch_ReturnsNullAfterAllProbes()
    {
        var configured = Path.Combine(_root.Path, "RustDesk.exe");
        var probed = new List<string>();
        RustDeskService.FileExistsOverride = path =>
        {
            probed.Add(path);
            return false;
        };

        Assert.Null(RustDeskService.ResolveExe(configured));
        Assert.Equal(ExeCandidates(configured), probed);
    }
}
