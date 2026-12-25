using System;
using System.Text.Json;
using Antarus.Contracts;

namespace AntarusPoFinder.Core.Services;

/// <summary>
/// Хранилище на хостинге глазами платформы.
///
/// Отвечает ровно на один вопрос: можно ли сейчас выкладывать и, если нет, чего не хватает. Это
/// именно то, что раме нужно, чтобы не предлагать человеку действие, которое всё равно будет
/// молча пропущено.
///
/// Наружу НЕ уходят ни endpoint, ни bucket, ни регион, ни адрес сайта, ни тем более ключи. Причина
/// та же, по которой <see cref="S3Settings.ToString"/> прячет секрет: ответ службы целиком попадает
/// в журнал обмена, а ключ на запись во весь бакет предприятия в журнале — это ключ, который
/// прочитает кто угодно. «Задано / не задано» для решения достаточно.
///
/// Поэтому служба и принимает <see cref="StorageFacts"/>, а не сами настройки: секрета у неё нет
/// на руках, и напечатать его нечем — не по уговору, а физически.
/// </summary>
public sealed class StorageStatusService
{
    private readonly Func<StorageFacts?> _facts;

    public StorageStatusService(Func<StorageFacts?> facts)
        => _facts = facts ?? throw new ArgumentNullException(nameof(facts));

    public Action<Exception>? OnInternalError { get; init; }

    public string Handle(string line)
    {
        if (!ServiceProtocol.TryParse(line, out var request, out var errorLine)) return errorLine;
        try
        {
            return request.Method switch
            {
                "service.hello" => ServiceProtocol.Result(request.RequestId, Hello(request.Params)),
                "storage.status" => ServiceProtocol.Result(request.RequestId, Status(request.Params)),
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
                $"Внутренняя ошибка службы хранилища ({ex.GetType().Name}).");
        }
    }

    private static object Hello(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters);
        return new ServiceHello("finder.storage", "Хранилище на хостинге",
            new[] { "service.hello", "storage.status" });
    }

    private object Status(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters);

        var facts = _facts();
        if (facts is null)
            return new
            {
                enabled = false,
                hasAddress = false,
                hasCredentials = false,
                canPublish = false,
                reason = "no_settings",
            };

        return new
        {
            enabled = facts.Enabled,
            hasAddress = facts.HasAddress,
            hasCredentials = facts.HasCredentials,
            canPublish = facts.CanPublish,
            reason = Reason(facts),
            maxFileBytes = facts.MaxFileBytes,
            hardSizeLimit = facts.HardSizeLimit,
        };
    }

    /// <summary>Чего именно не хватает. Порядок проверок повторяет порядок настройки: адрес уже
    /// заполнен по умолчанию, ключи приходят файлом позже, выключатель трогают последним.</summary>
    private static string Reason(StorageFacts facts)
    {
        if (!facts.HasAddress) return "no_address";
        if (!facts.HasCredentials) return "no_credentials";
        if (!facts.Enabled) return "disabled";
        return "ready";
    }
}
