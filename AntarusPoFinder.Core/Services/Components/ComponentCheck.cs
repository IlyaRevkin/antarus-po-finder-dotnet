using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Core.Services.RemoteAssist;

namespace AntarusPoFinder.Core.Services.Components;

public sealed record ComponentStatus(string Id, bool Present, string? Detail = null, bool? Configured = null)
{
    // Null means that this component has no separate configuration requirement.
    public bool Ready => Present && Configured != false;
}

public sealed class ComponentCheck
{
    public const string LoaderId = "loader";
    public const string SmLogixId = "smlogix";
    public const string RustDeskId = "rustdesk";

    private readonly Func<bool> _hasRustDeskSettings;
    private readonly Func<string?, string?> _loaderResolver;
    private readonly Func<string?, string?> _rustDeskResolver;
    private readonly Func<string, bool> _smLogixExists;

    /// <param name="hasRustDeskSettings">Pass ConfigService.HasRustDeskSettings in production.</param>
    public ComponentCheck(
        Func<bool> hasRustDeskSettings,
        Func<string?, string?>? loaderResolver = null,
        Func<string?, string?>? rustDeskResolver = null,
        Func<string, bool>? smLogixExists = null)
    {
        ArgumentNullException.ThrowIfNull(hasRustDeskSettings);
        _hasRustDeskSettings = hasRustDeskSettings;
        _loaderResolver = loaderResolver ?? SegneticsLoaderResolver.Resolve;
        _rustDeskResolver = rustDeskResolver ?? RustDeskService.ResolveExe;
        _smLogixExists = smLogixExists ?? (path => Directory.Exists(path) || File.Exists(path));
    }

    public IReadOnlyList<ComponentStatus> Check(string? configuredLoaderPath = null, string? configuredSmLogixPath = null)
    {
        var loader = _loaderResolver(configuredLoaderPath);
        var smLogix = ResolveSmLogix(configuredSmLogixPath);
        var rustDesk = _rustDeskResolver(null);
        var rustDeskConfigured = _hasRustDeskSettings();

        return new[]
        {
            new ComponentStatus(LoaderId, loader is not null, loader),
            new ComponentStatus(SmLogixId, smLogix is not null, smLogix),
            new ComponentStatus(RustDeskId, rustDesk is not null, rustDesk, rustDeskConfigured)
        };
    }

    private string? ResolveSmLogix(string? configuredPath)
    {
        foreach (var candidate in SmLogixCandidates(configuredPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (_smLogixExists(candidate)) return candidate;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    private static IEnumerable<string> SmLogixCandidates(string? configuredPath)
    {
        var configured = configuredPath?.Trim().Trim('"');
        if (!string.IsNullOrWhiteSpace(configured)) yield return configured;
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            var path = Environment.GetFolderPath(folder);
            if (!string.IsNullOrEmpty(path)) yield return Path.Combine(path, "SMLogix");
        }
    }
}
