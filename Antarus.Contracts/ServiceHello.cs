using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Antarus.Contracts;

/// <summary>
/// Ответ на <c>service.hello</c> — единственный метод, который обязана понимать КАЖДАЯ служба
/// платформы: каталог прошивок, зона программиста, Лоадер, работа с S3 и то, что появится позже.
///
/// Нужен для того, чтобы рама могла построить список служб, не зная заранее, что каждая умеет:
/// служба сама называет себя, версию договора и свои методы. Без общего приветствия раме пришлось
/// бы держать по отдельному знанию о каждой службе, и добавление новой означало бы правку рамы.
///
/// Чего здесь НЕТ намеренно: путей, имён машин, учётных данных и состояния работы. Приветствие
/// отвечает на вопрос «кто ты и на каком языке говоришь», а не «что у тебя внутри».
/// </summary>
public sealed class ServiceHello
{
    public ServiceHello(string serviceId, string title, IReadOnlyList<string> methods, int schemaVersion = Request.CurrentSchemaVersion)
    {
        ServiceId = ContractValue.Identifier(serviceId);
        Title = title ?? "";
        Methods = methods ?? Array.Empty<string>();
        SchemaVersion = schemaVersion;
    }

    /// <summary>Короткое имя для машины: <c>finder.catalog</c>, <c>lab.programmer</c>.</summary>
    [JsonPropertyName("serviceId")] public string ServiceId { get; }

    /// <summary>Имя для человека — то, что рама покажет в списке служб.</summary>
    [JsonPropertyName("title")] public string Title { get; }

    /// <summary>Версия договора, на которой служба готова разговаривать.</summary>
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; }

    /// <summary>Что служба умеет. Рама не обязана понимать эти методы — она их передаёт дальше.</summary>
    [JsonPropertyName("methods")] public IReadOnlyList<string> Methods { get; }
}
