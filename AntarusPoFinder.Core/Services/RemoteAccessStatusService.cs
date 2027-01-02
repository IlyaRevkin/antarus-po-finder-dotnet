using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Antarus.Contracts;
using AntarusPoFinder.Core.Services.RemoteAssist;

namespace AntarusPoFinder.Core.Services;

/// <summary>Общий опрос служб не должен запускать клиент даже для чтения ID.
/// Локальные действия доступны только хосту, который умеет спросить человека за экраном.</summary>
public sealed class RemoteAccessStatusService
{
    private readonly Func<string?> _configuredExe;
    private readonly Func<RemoteAccessSettings?> _settings;

    public RemoteAccessStatusService(
        Func<string?>? configuredExe = null,
        Func<RemoteAccessSettings?>? settings = null)
    {
        _configuredExe = configuredExe ?? (() => null);
        _settings = settings ?? (() => null);
    }

    public Func<bool>? ConfirmHelp { get; init; }
    public Action<string>? LaunchClient { get; init; }

    private bool LocalHelp => ConfirmHelp != null && LaunchClient != null;

    public Action<Exception>? OnInternalError { get; init; }

    public string Handle(string line)
    {
        if (!ServiceProtocol.TryParse(line, out var request, out var errorLine)) return errorLine;
        try
        {
            return request.Method switch
            {
                "service.hello" => ServiceProtocol.Result(request.RequestId, Hello(request.Params)),
                "remote.status" => ServiceProtocol.Result(request.RequestId, Status(request.Params)),
                "remote.localId" when LocalHelp => ServiceProtocol.Result(request.RequestId, LocalId(request.Params)),
                "remote.requestHelp" when LocalHelp => ServiceProtocol.Result(request.RequestId, RequestHelp(request.Params)),
                _ => ServiceProtocol.Error(request.RequestId, ServiceErrorCode.UnknownMethod,
                    $"Метод «{request.Method}» не поддерживается."),
            };
        }
        catch (CatalogException ex)
        {
            return ServiceProtocol.Error(request.RequestId, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            OnInternalError?.Invoke(ex);
            return ServiceProtocol.Error(request.RequestId, ServiceErrorCode.Internal,
                $"Внутренняя ошибка службы удалённой помощи ({ex.GetType().Name}).");
        }
    }

    private object Hello(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters);
        return new ServiceHello("finder.remote", "Удалённая помощь",
            LocalHelp
                ? new[] { "service.hello", "remote.status", "remote.localId", "remote.requestHelp" }
                : new[] { "service.hello", "remote.status" });
    }

    private object LocalId(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters);
        var exe = RustDeskService.ResolveExe(_configuredExe());
        return new { localId = exe == null ? null : RustDeskService.ReadLocalId(exe) };
    }

    private object RequestHelp(JsonElement parameters)
    {
        // Даже повтор того же запроса требует нового решения у этой машины.
        ServiceProtocol.RejectUnknownParams(parameters);
        var exe = RustDeskService.ResolveExe(_configuredExe());
        if (exe == null) return new { started = false, reason = "missing" };
        if (!ConfirmHelp!()) return new { started = false, reason = "declined" };
        LaunchClient!(exe);
        return new { started = true };
    }

    private object Status(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters);

        var exe = RustDeskService.ResolveExe(_configuredExe());
        var settings = _settings();

        return new
        {
            installed = exe is not null,
            version = exe is null ? "" : Version(exe),
            settings = Describe(settings),
        };
    }

    /// <summary>
    /// Заполнены ли настройки — и только это.
    ///
    /// Сверку с установленным клиентом (<see cref="RustDeskService.CheckClientSettings"/>) служба
    /// намеренно не делает: сверка требует РАСШИФРОВАННЫЙ ключ, то есть служба держала бы секрет
    /// на руках. Сверяет Финдер, у которого ключ и так расшифрован и который единственный умеет
    /// что-то с результатом сделать. Раме достаточно знать, есть ли чем подключаться.
    /// </summary>
    private static string Describe(RemoteAccessSettings? settings)
    {
        if (settings is null) return "unknown";
        var filled = settings.Filled;
        if (filled == 0) return "use_existing";
        return filled == 3 ? "configured" : "incomplete";
    }

    private static string Version(string path)
    {
        try { return FileVersionInfo.GetVersionInfo(path).FileVersion ?? ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }
}

/// <summary>Заполненность реквизитов удалённой помощи. Значений здесь нет: ключ лежит в базе
/// зашифрованным, и расшифровывать его службе незачем — для ответа «задан или нет» хватает длины
/// строки.</summary>
public sealed record RemoteAccessSettings(string RendezvousServer, string RelayServer, string Key)
{
    /// <summary>Сколько из трёх реквизитов заполнено.</summary>
    public int Filled =>
        (string.IsNullOrWhiteSpace(RendezvousServer) ? 0 : 1)
        + (string.IsNullOrWhiteSpace(RelayServer) ? 0 : 1)
        + (string.IsNullOrWhiteSpace(Key) ? 0 : 1);

    public static RemoteAccessSettings? Read(string databasePath)
    {
        var values = SettingsPeek.Read(databasePath,
            "rustdesk_rendezvous_server", "rustdesk_relay_server", "rustdesk_key");
        return values is null
            ? null
            : new RemoteAccessSettings(
                values["rustdesk_rendezvous_server"],
                values["rustdesk_relay_server"],
                values["rustdesk_key"]);
    }
}
