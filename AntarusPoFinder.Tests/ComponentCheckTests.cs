using AntarusPoFinder.Core.Services.Components;

namespace AntarusPoFinder.Tests;

public sealed class ComponentCheckTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData(@"C:\Tools\Loader\SegneticsLoader.Automation.exe", true)]
    public void Loader_ReportsResolverResultAndPassesConfiguredPath(string? resolved, bool present)
    {
        const string configured = @"D:\CustomLoader";
        var check = CreateCheck(loaderResolver: path =>
        {
            Assert.Equal(configured, path);
            return resolved;
        });

        var status = Assert.Single(check.Check(configured), s => s.Id == ComponentCheck.LoaderId);

        Assert.Equal(present, status.Present);
        Assert.Equal(present, status.Ready);
        Assert.Equal(resolved, status.Detail);
        Assert.Null(status.Configured);
    }

    [Theory]
    [InlineData(@"D:\SMLogix")]
    [InlineData(@"D:\SMLogix\SMLogix.exe")]
    public void SmLogix_ConfiguredFolderOrExe_IsProbedFirst(string configured)
    {
        var probed = new List<string>();
        var check = CreateCheck(smLogixExists: path =>
        {
            probed.Add(path);
            return path == configured;
        });

        var status = Assert.Single(check.Check(configuredSmLogixPath: configured),
            s => s.Id == ComponentCheck.SmLogixId);

        Assert.True(status.Present);
        Assert.True(status.Ready);
        Assert.Equal(configured, status.Detail);
        Assert.Null(status.Configured);
        Assert.Equal(new[] { configured }, probed);
    }

    [Theory]
    [InlineData(Environment.SpecialFolder.ProgramFilesX86)]
    [InlineData(Environment.SpecialFolder.ProgramFiles)]
    public void SmLogix_MissingOverride_FallsBackToProgramFiles(Environment.SpecialFolder folder)
    {
        var expected = Path.Combine(Environment.GetFolderPath(folder), "SMLogix");
        var probed = new List<string>();
        var check = CreateCheck(smLogixExists: path =>
        {
            probed.Add(path);
            return path == expected;
        });

        var status = Assert.Single(check.Check(configuredSmLogixPath: @"D:\MissingSMLogix"),
            s => s.Id == ComponentCheck.SmLogixId);

        Assert.True(status.Present);
        Assert.True(status.Ready);
        Assert.Equal(expected, status.Detail);
        Assert.Equal(@"D:\MissingSMLogix", probed[0]);
        Assert.Equal(expected, probed[^1]);
    }

    [Fact]
    public void SmLogix_NoMatch_ReportsMissingAfterProbingBothProgramFilesFolders()
    {
        var probed = new List<string>();
        var check = CreateCheck(smLogixExists: path =>
        {
            probed.Add(path);
            return false;
        });

        var status = Assert.Single(check.Check(), s => s.Id == ComponentCheck.SmLogixId);

        Assert.False(status.Present);
        Assert.False(status.Ready);
        Assert.Null(status.Detail);
        var expected = new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }
            .Select(Environment.GetFolderPath)
            .Where(path => !string.IsNullOrEmpty(path))
            .Select(path => Path.Combine(path, "SMLogix"))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(expected, probed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RustDesk_ReadyRequiresExeAndSettings(bool exePresent, bool configured)
    {
        var resolved = exePresent ? @"C:\Tools\RustDesk.exe" : null;
        var settingsChecks = 0;
        var check = CreateCheck(
            hasRustDeskSettings: () => { settingsChecks++; return configured; },
            rustDeskResolver: path =>
            {
                Assert.Null(path);
                return resolved;
            });

        var status = Assert.Single(check.Check(), s => s.Id == ComponentCheck.RustDeskId);

        Assert.Equal(exePresent, status.Present);
        Assert.Equal(configured, status.Configured);
        Assert.Equal(exePresent && configured, status.Ready);
        Assert.Equal(resolved, status.Detail);
        Assert.Equal(1, settingsChecks);
    }

    [Fact]
    public void Check_ReturnsAllStableIds_AndLoaderDoesNotImplySmLogixIsInstalled()
    {
        var check = CreateCheck(loaderResolver: _ => @"C:\Loader\SegneticsLoader.Automation.exe");

        var statuses = check.Check();

        Assert.Equal(new[] { "loader", "smlogix", "rustdesk" }, statuses.Select(s => s.Id));
        Assert.True(statuses[0].Ready);
        Assert.False(statuses[1].Present);
    }

    [Fact]
    public void Check_RechecksDependenciesWithoutCaching()
    {
        var available = false;
        var check = CreateCheck(
            hasRustDeskSettings: () => available,
            loaderResolver: _ => available ? @"C:\Loader.exe" : null,
            rustDeskResolver: _ => available ? @"C:\RustDesk.exe" : null,
            smLogixExists: _ => available);

        Assert.All(check.Check(), status => Assert.False(status.Ready));
        available = true;
        Assert.All(check.Check(configuredSmLogixPath: @"D:\SMLogix"), status => Assert.True(status.Ready));
    }

    private static ComponentCheck CreateCheck(
        Func<bool>? hasRustDeskSettings = null,
        Func<string?, string?>? loaderResolver = null,
        Func<string?, string?>? rustDeskResolver = null,
        Func<string, bool>? smLogixExists = null) =>
        new(hasRustDeskSettings ?? (() => false),
            loaderResolver ?? (_ => null),
            rustDeskResolver ?? (_ => null),
            smLogixExists ?? (_ => false));
}
