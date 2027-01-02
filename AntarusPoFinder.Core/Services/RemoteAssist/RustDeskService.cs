using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace AntarusPoFinder.Core.Services.RemoteAssist;

public static class RustDeskService
{
    internal static Func<string, bool>? FileExistsOverride { get; set; }
    internal static string? ConfigFolderOverride { get; set; }
    internal static Func<string, string?>? GetIdProbeOverride { get; set; }

    private static string ConfigFolder => ConfigFolderOverride ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RustDesk", "config");

    public static string? ResolveExe(string? configuredPath)
    {
        var exists = FileExistsOverride ?? File.Exists;
        foreach (var candidate in ExeCandidates(configuredPath))
        {
            try
            {
                if (exists(candidate)) return candidate;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    private static IEnumerable<string> ExeCandidates(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath)) yield return configuredPath;
        yield return Path.Combine(AppContext.BaseDirectory, "rustdesk", "RustDesk.exe");
        yield return Path.Combine(AppContext.BaseDirectory, "RustDesk.exe");
        foreach (var folder in new[]
                 {
                     Environment.SpecialFolder.ProgramFiles,
                     Environment.SpecialFolder.ProgramFilesX86,
                     Environment.SpecialFolder.LocalApplicationData
                 })
        {
            var path = Environment.GetFolderPath(folder);
            if (!string.IsNullOrEmpty(path)) yield return Path.Combine(path, "RustDesk", "RustDesk.exe");
        }
    }

    public static string? ReadLocalId(string? configuredExePath = null)
    {
        var exe = ResolveExe(configuredExePath);
        if (exe is not null)
        {
            var stdout = (GetIdProbeOverride ?? ProbeGetId)(exe);
            if (!string.IsNullOrWhiteSpace(stdout))
            {
                // Число в диагностике клиента может оказаться паролем.
                var match = Regex.Match(stdout.Trim(), @"\A(?:(?:RustDesk )?ID:\s*)?([0-9]{6,})\z");
                if (match.Success) return match.Groups[1].Value;
            }
        }

        var folder = ConfigFolder;
        foreach (var fileName in new[] { "RustDesk.toml", "RustDesk2.toml" })
        {
            try
            {
                foreach (var line in File.ReadLines(Path.Combine(folder, fileName)))
                {
                    if (line.TrimStart().StartsWith('[')) break;
                    var match = Regex.Match(line, "^\\s*id\\s*=\\s*(['\"])([0-9]+)\\1\\s*(?:#.*)?$");
                    if (match.Success) return match.Groups[2].Value;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    private static string? ProbeGetId(string exePath)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--get-id",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (process is null) return null;

            process.StandardInput.Close();
            process.BeginErrorReadLine();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            if (!process.WaitForExit(5000))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }

            return stdout.GetAwaiter().GetResult();
        }
        catch (Win32Exception) { }
        catch (IOException) { }
        catch (InvalidOperationException) { }
        catch (OperationCanceledException) { }
        return null;
    }

    public static string BuildConfigToml(string rendezvousServer, string relayServer, string key)
    {
        ValidateLiteral(rendezvousServer, nameof(rendezvousServer));
        ValidateLiteral(relayServer, nameof(relayServer));
        ValidateLiteral(key, nameof(key));

        return string.Join("\n", new[]
        {
            "rendezvous_server = ''",
            "nat_type = 0",
            "serial = 0",
            "",
            "[options]",
            $"relay-server = '{relayServer}'",
            $"custom-rendezvous-server = '{rendezvousServer}'",
            $"key = '{key}'",
            "approve-mode = 'click'",
            "verification-method = 'use-temporary-password'",
            "enable-remote-restart = 'N'",
            "enable-remote-printer = 'N'",
            "enable-camera = 'N'",
            "enable-terminal = 'N'",
            "enable-block-input = 'N'",
            ""
        });
    }

    private static void ValidateLiteral(string value, string paramName)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        if (value.Any(c => c is '\'' or '"' or '&' || char.IsControl(c) || char.IsWhiteSpace(c)))
            throw new ArgumentException(null, paramName);
    }

    public static void ApplyConfig(string rendezvousServer, string relayServer, string key)
    {
        var content = BuildConfigToml(rendezvousServer, relayServer, key);
        var folder = ConfigFolder;
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "RustDesk2.toml"), content);
    }

    /// <summary>Проверяет уже настроенный клиент без изменения общих настроек RustDesk.</summary>
    public static bool ConfigMatches(string rendezvousServer, string relayServer, string key)
    {
        if (string.IsNullOrWhiteSpace(rendezvousServer) || string.IsNullOrWhiteSpace(relayServer) || string.IsNullOrWhiteSpace(key)) return false;
        try
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var inOptions = false;
            foreach (var line in File.ReadLines(Path.Combine(ConfigFolder, "RustDesk2.toml")))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith('['))
                {
                    inOptions = string.Equals(trimmed, "[options]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (!inOptions) continue;
                var match = Regex.Match(line, "^\\s*([A-Za-z0-9_-]+)\\s*=\\s*(['\"])(.*?)\\2\\s*(?:#.*)?$");
                if (!match.Success) continue;
                var name = match.Groups[1].Value;
                if (name is not ("custom-rendezvous-server" or "relay-server" or "key")) continue;
                if (!values.TryAdd(name, match.Groups[3].Value)) return false;
            }
            return values.TryGetValue("custom-rendezvous-server", out var actualRendezvous)
                && values.TryGetValue("relay-server", out var actualRelay)
                && values.TryGetValue("key", out var actualKey)
                && string.Equals(actualRendezvous, rendezvousServer, StringComparison.OrdinalIgnoreCase)
                && string.Equals(actualRelay, relayServer, StringComparison.OrdinalIgnoreCase)
                && string.Equals(actualKey, key, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    public enum ClientSettingsState { UseExisting, Match, Incomplete, Mismatch }

    /// <summary>Пустые настройки Finder не запрещают использовать уже настроенный RustDesk.
    /// Частично заданные или несовпадающие настройки не применяются автоматически.</summary>
    public static ClientSettingsState CheckClientSettings(string? rendezvousServer, string? relayServer, string? key)
    {
        var emptyR = string.IsNullOrWhiteSpace(rendezvousServer);
        var emptyRelay = string.IsNullOrWhiteSpace(relayServer);
        var emptyKey = string.IsNullOrWhiteSpace(key);
        if (emptyR && emptyRelay && emptyKey) return ClientSettingsState.UseExisting;
        if (emptyR || emptyRelay || emptyKey) return ClientSettingsState.Incomplete;
        return ConfigMatches(rendezvousServer!, relayServer!, key!) ? ClientSettingsState.Match : ClientSettingsState.Mismatch;
    }

    public static string BuildConnectArguments(string id) => BuildConnectArguments(id, null);

    public static string BuildConnectArguments(string id, string? password)
    {
        ValidateLiteral(id, nameof(id));
        if (string.IsNullOrEmpty(password)) return $"--connect {id}";

        ValidateLiteral(password, nameof(password));
        return $"--connect {id} --password {password}";
    }
}
