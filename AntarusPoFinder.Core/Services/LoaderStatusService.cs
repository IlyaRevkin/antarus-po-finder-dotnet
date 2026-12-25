using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Antarus.Contracts;
using AntarusPoFinder.Core.Loader;

namespace AntarusPoFinder.Core.Services;

/// <summary>
/// Лоадер как служба платформы — но только наблюдение, без единой команды в контроллер.
///
/// Почему так. Segnetics Loader Automation — чужая программа, научить её общему приветствию нельзя,
/// поэтому рама говорит не с ней, а с этой нашей службой. А что служба УМЕЕТ — вопрос отдельный, и
/// здесь он решён в пользу наблюдения: заливка в ПЛК защищена замком, который сегодня действует
/// внутри одного процесса (<c>LongOperations</c>), и Loader физически один на машину. Дать раме
/// командовать заливкой, пока замок внутрипроцессный, значит молча потерять эту гарантию: второй
/// процесс перехватит тот же COM/USB, и упадут обе загрузки, не показав отказа.
///
/// Поэтому: рама может узнать, есть ли Лоадер и какой он. Залить прошивку через раму — нельзя, и
/// появится это только вместе с общемашинным замком.
/// </summary>
public sealed class LoaderStatusService
{
    private readonly Func<string?> _configuredPath;

    public LoaderStatusService(Func<string?>? configuredPath = null)
        => _configuredPath = configuredPath ?? (() => null);

    public Action<Exception>? OnInternalError { get; init; }

    public string Handle(string line)
    {
        if (!ServiceProtocol.TryParse(line, out var request, out var errorLine)) return errorLine;
        try
        {
            return request.Method switch
            {
                "service.hello" => ServiceProtocol.Result(request.RequestId, Hello(request.Params)),
                "loader.status" => ServiceProtocol.Result(request.RequestId, Status(request.Params)),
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
                $"Внутренняя ошибка службы Лоадера ({ex.GetType().Name}).");
        }
    }

    private static object Hello(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters);
        return new ServiceHello("finder.loader", "Загрузчик прошивок",
            new[] { "service.hello", "loader.status" });
    }

    /// <summary>Что рама может узнать о Лоадере. Путей здесь НЕТ: наружу уходит только ВИД места,
    /// где он нашёлся. «Лежит рядом с программой» — сведение о том, как устроена поставка;
    /// «C:\Users\Фамилия\...» — сведение о чужой машине и о том, кто за ней сидит.</summary>
    private object Status(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters);

        var candidates = SegneticsLoaderResolver.Candidates(_configuredPath());
        var found = candidates.FirstOrDefault(File.Exists);
        if (found is null)
            return new { installed = false, source = "none", version = "", placesTried = candidates.Count };

        return new
        {
            installed = true,
            source = Describe(found, candidates),
            version = Version(found),
            placesTried = candidates.Count,
        };
    }

    private string Describe(string found, System.Collections.Generic.IReadOnlyList<string> candidates)
    {
        var configured = _configuredPath();
        if (!string.IsNullOrWhiteSpace(configured) && candidates.Count > 0
            && string.Equals(found, candidates[0], StringComparison.OrdinalIgnoreCase)) return "configured";
        if (string.Equals(found, SegneticsLoaderResolver.DefaultBundledPath, StringComparison.OrdinalIgnoreCase))
            return "bundled";
        return "installed";
    }

    private static string Version(string path)
    {
        try { return FileVersionInfo.GetVersionInfo(path).FileVersion ?? ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }
}
