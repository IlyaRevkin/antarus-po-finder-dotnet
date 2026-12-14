using System;
using System.IO;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App;

/// <summary>Separate instruction namespace while the local test profile is active.</summary>
public static class FirmwareTestHosting
{
    public static bool IsInstructionTestProfile(this AppServices services) =>
        services.FirmwareTestProfilePath is not null ||
        string.Equals(Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX"), "1", StringComparison.Ordinal);

    public static S3Settings InstructionS3(this AppServices services)
    {
        var settings = ForProfile(services.Cfg.S3(), services.IsInstructionTestProfile());
        // The sandbox disables normal S3 sync in its copy of the config; instruction publishing
        // is separately enabled here and remains confined to the test prefix.
        return string.Equals(Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX"), "1", StringComparison.Ordinal)
            ? settings with { Enabled = true } : settings;
    }

    public static S3Settings ForProfile(S3Settings settings, bool testProfile) => testProfile
        ? settings with { Prefix = string.IsNullOrWhiteSpace(settings.Prefix) ? "new" : settings.Prefix.TrimEnd('/', '\\') + "/new" }
        : settings;

    public static string InstructionRoot(this AppServices services) =>
        services.FirmwareTestProfilePath is { Length: > 0 } path
            ? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) ?? throw new InvalidOperationException("Нет родительской папки тестового ПО.")
            : services.Cfg.RootPath();

    public static string InstructionBaseUrl(this AppServices services)
    {
        var s = services.InstructionS3();
        if (!services.IsInstructionTestProfile() || string.IsNullOrWhiteSpace(s.WebUrl)) return s.WebUrl;
        var prefix = s.KeyFor("").TrimEnd('/');
        return prefix.Length == 0 ? s.WebUrl : s.WebUrl.TrimEnd('/') + "/" + prefix;
    }
}
