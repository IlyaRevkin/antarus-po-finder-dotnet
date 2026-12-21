using System.Diagnostics;
using System.Text.Json;

namespace AntarusPoFinder.Core.Loader;

public sealed record LoaderCapabilities(
    int ProtocolVersion,
    IReadOnlyList<string> Actions,
    IReadOnlyList<string> ArtifactTypes,
    IReadOnlyList<string> BuildArtifactTypes,
    IReadOnlyList<string> Preparations,
    IReadOnlyList<string> Events,
    int ConnectionSettingsApi,
    int ConnectionCheckResult)
{
    public static LoaderCapabilities None { get; } = new(0, [], [], [], [], [], 0, 0);

    public bool SupportsConnectionCheck => ProtocolVersion == 1 && ConnectionSettingsApi == 1 &&
        ConnectionCheckResult == 1 && Actions.Contains("checkConnection");
}

public sealed record LoaderConnectionCheckResult(
    string? Host, string? Adapter, string? Revision, bool Ok, string Message)
{
    internal static LoaderConnectionCheckResult Fail(string message) => new(null, null, null, false, message);
}

public sealed partial class SegneticsLoaderBackend
{
    private const string CheckUnavailable = "Этот Loader не поддерживает проверку связи с ПЛК.";
    private const string SettingsReadError = "Не удалось прочитать настройки подключения Loader. Проверьте связь заново.";
    private readonly Lazy<Task<LoaderCapabilities>> _capabilities;

    // Отмена одного ожидания не должна испортить общий ответ для следующей операции.
    public Task<LoaderCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _capabilities.Value.WaitAsync(cancellationToken);
    }

    private async Task<LoaderCapabilities> ProbeCapabilitiesAsync() =>
        await QueryAsync("--capabilities", null, ParseCapabilities, CancellationToken.None)
            .ConfigureAwait(false) ?? LoaderCapabilities.None;

    private static LoaderCapabilities? ParseCapabilities(JsonElement root)
    {
        if (root.GetProperty("protocolVersion").GetInt32() != ProtocolVersion) return null;

        IReadOnlyList<string> Names(string key) => root.TryGetProperty(key, out var array)
            ? Array.AsReadOnly(array.EnumerateArray().Select(item => item.GetString() ?? throw new JsonException()).ToArray())
            : Array.Empty<string>();
        int Api(string key) => root.TryGetProperty(key, out var value) ? value.GetInt32() : 0;

        return new(ProtocolVersion, Names("actions"), Names("artifactTypes"), Names("buildArtifactTypes"),
            Names("preparations"), Names("events"), Api("connectionSettingsApi"), Api("connectionCheckResult"));
    }

    public async Task<string?> ReadSettingsRevisionAsync(CancellationToken cancellationToken = default)
    {
        var capabilities = await GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        if (capabilities.ConnectionSettingsApi != 1) return null;

        return await QueryAsync("--connection-settings", """{"schemaVersion":1,"operation":"read"}""",
            static root =>
            {
                if (root.GetProperty("schemaVersion").GetInt32() != 1 || !root.GetProperty("ok").GetBoolean())
                    return null;
                var revision = root.GetProperty("connection").GetProperty("revision").GetString();
                return string.IsNullOrWhiteSpace(revision) ? null : revision;
            }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<LoaderConnectionCheckResult> CheckConnectionAsync(CancellationToken cancellationToken = default)
    {
        var capabilities = await GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        if (!capabilities.SupportsConnectionCheck) return LoaderConnectionCheckResult.Fail(CheckUnavailable);
        var revision = await ReadSettingsRevisionAsync(cancellationToken).ConfigureAwait(false);
        if (revision is null) return LoaderConnectionCheckResult.Fail(SettingsReadError);

        var operationId = $"finder-check-{Guid.NewGuid():N}";
        var request = JsonSerializer.Serialize(new
        {
            protocolVersion = ProtocolVersion, operationId, action = "checkConnection",
            expectedSettingsRevision = revision,
        });
        return await RunReadOnlyAsync("--stdio", async (process, token) =>
        {
            await process.StandardInput.WriteLineAsync(request.AsMemory(), token).ConfigureAwait(false);
            using var registration = cancellationToken.Register(() => _ = SendCancelAsync(process, operationId));
            return await ReadCheckAsync(process, operationId, revision, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false)
            ?? LoaderConnectionCheckResult.Fail("Не удалось проверить связь с ПЛК через Loader.");
    }

    private static async Task<LoaderConnectionCheckResult?> ReadCheckAsync(
        Process process, string operationId, string revision, CancellationToken token)
    {
        LoaderConnectionCheckResult? result = null;
        while (await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (result is not null || root.GetProperty("protocolVersion").GetInt32() != ProtocolVersion ||
                root.GetProperty("operationId").GetString() != operationId) return null;

            switch (root.GetProperty("event").GetString())
            {
                case "started" or "plan" or "progress" or "log":
                    continue;
                case "completed":
                    CloseRequestStream(process);
                    var check = root.GetProperty("connectionCheck");
                    if (!TryReadString(check, "host", out var host) || string.IsNullOrWhiteSpace(host)) return null;
                    var adapter = check.TryGetProperty("adapter", out var info) && info.ValueKind == JsonValueKind.Object &&
                        TryReadString(info, "displayName", out var name) ? name : null;
                    result = new(host, adapter, revision, true, "Связь с ПЛК проверена.");
                    break;
                default:
                    CloseRequestStream(process);
                    return null;
            }
        }
        return result;
    }

    private Task<T?> QueryAsync<T>(string command, string? request, Func<JsonElement, T?> parse,
        CancellationToken cancellationToken) where T : class =>
        RunReadOnlyAsync(command, async (process, token) =>
        {
            if (request is not null)
                await process.StandardInput.WriteLineAsync(request.AsMemory(), token).ConfigureAwait(false);
            process.StandardInput.Close();
            using var document = await JsonDocument.ParseAsync(process.StandardOutput.BaseStream,
                cancellationToken: token).ConfigureAwait(false);
            return parse(document.RootElement);
        }, cancellationToken);

    // Ответ настроек может содержать пароль, а сообщения проверки — данные адаптера.
    // Ни потоки процесса, ни исключения разбора не передаём в общую диагностику загрузки.
    private async Task<T?> RunReadOnlyAsync<T>(string command,
        Func<Process, CancellationToken, Task<T?>> read, CancellationToken cancellationToken) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(command == "--stdio" ? 60 : 10));
        using var process = CreateProcess(command);
        try
        {
            if (!process.Start()) return null;
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            var result = await read(process, timeout.Token).ConfigureAwait(false);
            // При чужом operationId проверка уже отклонена, а Loader ещё может ждать EOF.
            CloseRequestStream(process);
            if (result is null) return null;
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            return process.ExitCode == 0 ? result : null;
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            // Ограничение ожидания относится только к чтению. Запись в ПЛК прерывать нельзя.
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception) { }
        }
    }
}
