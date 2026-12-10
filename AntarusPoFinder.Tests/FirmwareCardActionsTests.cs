using System.IO;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public class FirmwareCardActionsTests
{
    private static void Touch(string folder, string name)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name), "x");
    }

    private static FirmwareCardFiles Scan(string version, string? hint = null,
        string? hmiPath = null, string? hmiHint = null, string? secondCopy = null)
    {
        var versions = secondCopy is null ? new[] { version } : new[] { version, secondCopy };
        var folders = VersionLayout.FirmwareFolders(versions);
        return FirmwareCardFiles.Scan(new PlcOpenSources
        {
            VersionFolders = folders,
            CandidateFolders = folders,
            FilteredFolders = folders,
            ExecutableHint = hint,
            NetworkFolder = versions[^1],
        }, new HmiOpenSources
        {
            HmiPath = hmiPath,
            ExecutableHint = hmiHint,
            CandidateFolders = folders,
            FilteredFolders = versions,
        });
    }

    // Одинаковая матрица для новой и старой раскладок: наличие папки «Прошивка» не должно
    // превращать исходник в сборку или скрывать файл в ещё не перестроенной версии.
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void ButtonsFollowActualFiles_InBothLayouts(bool newLayout, bool lfs, bool psl)
    {
        using var root = new TempRoot();
        Directory.CreateDirectory(root.Path);
        if (newLayout) VersionLayout.EnsureFolders(root.Path);
        var folder = VersionLayout.FirmwareFolders(root.Path)[0];
        if (lfs) Touch(folder, "project.lfs");
        if (psl) Touch(folder, "project.psl");

        var files = Scan(root.Path, hint: "несуществующая-сборка.lfs");
        var actions = FirmwareCardActions.Decide(files.HasLfs, files.HasPsl, files.HasPlcFile,
            supportsLoader: true);

        Assert.Equal(lfs, files.HasLfs);
        Assert.Equal(psl, files.HasPsl);
        Assert.Equal(lfs, actions.ShowLoad);
        Assert.Equal(!lfs && psl, actions.ShowOpen);
        Assert.Equal(psl ? ".psl" : lfs ? ".lfs" : null, files.PlcOpenExtension);
        Assert.False(files.HasHmi);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void Pixel_NeverOffersLoader(bool lfs, bool psl)
    {
        var actions = FirmwareCardActions.Decide(lfs, psl, lfs || psl,
            ControllerLoadMethod.SupportsLoader("Pixel"));
        Assert.False(actions.ShowLoad);
        Assert.True(actions.ShowOpen);
    }

    [Fact]
    public void PendingScan_DoesNotOfferUnverifiedActions()
    {
        Assert.Equal(default, FirmwareCardActions.Decide(true, true, true, true, scanPending: true));
    }

    [Fact]
    public void OtherPlcProject_OffersOpening()
    {
        using var root = new TempRoot();
        VersionLayout.EnsureFolders(root.Path);
        Touch(VersionLayout.FirmwareFolders(root.Path)[0], "plc.kpr");
        var files = Scan(root.Path);
        Assert.Equal(new FirmwareCardActions(false, true),
            FirmwareCardActions.Decide(files.HasLfs, files.HasPsl, files.HasPlcFile, false));
        Assert.Equal(".kpr", files.PlcOpenExtension);
    }

    [Fact]
    public void NeighbourVersion_DoesNotSupplyLfsOrHmi()
    {
        using var root = new TempRoot();
        var own = Path.Combine(root.Path, "1.0.001");
        var other = Path.Combine(root.Path, "1.0.002");
        Touch(own, "project.psl");
        Touch(other, "project.lfs");
        Touch(other, "panel.dpj");

        var files = Scan(own, hint: "project.lfs", hmiHint: "panel.dpj");
        Assert.False(files.HasLfs);
        Assert.True(files.HasPsl);
        Assert.False(files.HasHmi);
        Assert.Equal(".psl", files.PlcOpenExtension);
        Assert.Equal(new FirmwareCardActions(false, true),
            FirmwareCardActions.Decide(files.HasLfs, files.HasPsl, files.HasPlcFile, true));
    }

    [Fact]
    public void PartialMigration_ReadsBothLocationsOfSameVersion()
    {
        using var root = new TempRoot();
        VersionLayout.EnsureFolders(root.Path);
        Touch(root.Path, "project.psl");
        Touch(VersionLayout.FirmwareFolders(root.Path)[0], "project.lfs");
        var files = Scan(root.Path);
        Assert.True(files.HasLfs);
        Assert.True(files.HasPsl);
    }

    [Fact]
    public void LocalPsl_DoesNotHideLfsInNetworkCopyOfSameVersion()
    {
        using var root = new TempRoot();
        var local = Path.Combine(root.Path, "local");
        var network = Path.Combine(root.Path, "network");
        Touch(local, "project.psl");
        Touch(network, "project.lfs");
        var files = Scan(local, secondCopy: network);
        Assert.True(files.HasLfs);
        Assert.True(files.HasPsl);
    }

    [Fact]
    public void HmiMetadataAndEmptyFolder_DoNotMeanProjectExists()
    {
        using var root = new TempRoot();
        var empty = Path.Combine(root.Path, "empty_hmi");
        Directory.CreateDirectory(empty);
        Touch(empty, "Thumbs.db");
        var missing = Path.Combine(root.Path, "missing_hmi");
        Assert.False(Scan(root.Path, hmiPath: missing, hmiHint: "panel.dpj").HasHmi);
        Assert.False(Scan(root.Path, hmiPath: empty).HasHmi);
        Assert.False(Scan(root.Path, hmiHint: "panel.dpj").HasHmi);
    }

    [Fact]
    public void ActualHmiFile_ShowsHmiWithoutPlcAction()
    {
        using var root = new TempRoot();
        Touch(root.Path, "panel.fsprj");
        var files = Scan(root.Path);
        Assert.True(files.HasHmi);
        Assert.Equal(".fsprj", files.HmiOpenExtension);
        Assert.False(files.HasPlcFile);
        Assert.Equal(default, FirmwareCardActions.Decide(files.HasLfs, files.HasPsl, files.HasPlcFile, true));
    }

    [Fact]
    public void ExplicitlyAttachedInheritedHmi_IsStillAvailable()
    {
        using var root = new TempRoot();
        var own = Path.Combine(root.Path, "current");
        Directory.CreateDirectory(own);
        var attached = Path.Combine(root.Path, "previous_hmi");
        Touch(attached, "panel.dpj");
        var files = Scan(own, hmiPath: attached);
        Assert.True(files.HasHmi);
        Assert.Equal(".dpj", files.HmiOpenExtension);
    }
}
