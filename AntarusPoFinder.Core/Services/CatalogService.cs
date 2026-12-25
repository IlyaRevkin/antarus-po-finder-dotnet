using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Antarus.Contracts;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

/// <summary>Каталог прошивок, каким его видит внешняя программа («Амперус Лаб»). Вся логика
/// консольного агента живёт здесь, а не в tools/CatalogHost: в Program.cs остаётся чтение stdin,
/// вызов <see cref="Handle"/> и запись stdout — иначе проверить протокол было бы нечем (тестовый
/// проект ссылается на Core и не ссылается на tools).
///
/// База читается СНИМКОМ (Database.OpenMemorySnapshot на стороне Program.cs) и только на чтение:
/// процесс-агент не пишет в базу ни байта. Снимок снимается один раз на запуск — он и так
/// неизменен, а перечитывать его на каждый запрос значило бы ходить к файлу базы в цикле.</summary>
public sealed class CatalogService
{
    /// <summary>Потолок на выдачу одного файла. Прошивки и документы в него укладываются с
    /// запасом; проект ПЛК — нет, и это осознанно: он берётся с общего диска, а не строкой JSON.</summary>
    public const long MaxFetchBytes = 32L * 1024 * 1024;

    private readonly Func<IReadOnlyList<FwVersionRecord>> _load;
    private readonly ICatalogFiles _files;
    private IReadOnlyList<FwVersionRecord>? _records;

    public CatalogService(Func<IReadOnlyList<FwVersionRecord>> load, ICatalogFiles files)
    {
        _load = load;
        _files = files;
    }

    /// <summary>Куда положить НЕОЖИДАННУЮ ошибку целиком. Наружу уходит только тип исключения (его
    /// текст почти всегда содержит путь), а разбираться с «внутренней ошибкой каталога» по одному
    /// названию класса невозможно — поэтому полный текст пишется в свой журнал, в случае
    /// tools/CatalogHost это stderr, который внешняя сторона не читает.</summary>
    public Action<Exception>? OnInternalError { get; init; }

    /// <summary>Одна входная строка → одна выходная. Исключения наружу не выпускаются вовсе: упавший
    /// на одном запросе процесс оставил бы внешнюю сторону без ответа и на все следующие.</summary>
    public string Handle(string line)
    {
        if (!ServiceProtocol.TryParse(line, out var request, out var errorLine)) return errorLine;
        try
        {
            return request.Method switch
            {
                // Общее приветствие платформы: его обязана понимать каждая служба, иначе раме
                // пришлось бы держать отдельное знание о каждой и править себя при добавлении новой.
                "service.hello" => ServiceProtocol.Result(request.RequestId, Hello(request.Params)),
                "catalog.list" => ServiceProtocol.Result(request.RequestId, List(request.Params)),
                "catalog.get" => ServiceProtocol.Result(request.RequestId, Get(request.Params)),
                "catalog.verify" => ServiceProtocol.Result(request.RequestId, VerifyFiles(request.Params)),
                "catalog.fetch" => ServiceProtocol.Result(request.RequestId, Fetch(request.Params)),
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
            // Текст чужого исключения может содержать путь (сообщения IO его содержат почти всегда),
            // а наружу пути не уходят. Поэтому только тип — его достаточно, чтобы понять, куда
            // смотреть в своих журналах, и недостаточно, чтобы узнать раскладку чужого диска.
            OnInternalError?.Invoke(ex);
            return ServiceProtocol.Error(request.RequestId, ServiceErrorCode.Internal,
                $"Внутренняя ошибка каталога ({ex.GetType().Name}).");
        }
    }

    // ── Методы ──────────────────────────────────────────────────────────────────────────────────

    private static object Hello(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters);
        return new ServiceHello("finder.catalog", "Каталог прошивок Финдера",
            new[] { "service.hello", "catalog.list", "catalog.get", "catalog.verify", "catalog.fetch" });
    }

    private object List(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters, "executionId", "familyId", "includeArchived", "limit");
        var executionId = OptionalString(parameters, "executionId");
        var familyId = OptionalString(parameters, "familyId");
        var includeArchived = OptionalBool(parameters, "includeArchived");
        var limit = OptionalInt(parameters, "limit");

        var items = Addressable()
            .Where(r => includeArchived || !r.Archived)
            .Select(Brief)
            .Where(s => executionId is null || s.Subject.ExecutionId == FwExecution.Normalize(executionId))
            .Where(s => familyId is null || s.Subject.FamilyId == familyId)
            .ToList();

        var page = limit is { } take ? items.Take(take).ToList() : items;
        return new { total = items.Count, count = page.Count, items = page };
    }

    private object Get(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters, "firmwareId", "executionId", "includeFiles");
        var record = Find(parameters);
        var includeFiles = parameters.ValueKind != JsonValueKind.Object ||
                           !parameters.TryGetProperty("includeFiles", out _) || OptionalBool(parameters, "includeFiles");
        return Brief(record) with
        {
            Description = record.Description,
            Changelog = record.Changelog,
            Files = includeFiles ? _files.Manifest(record) : null,
        };
    }

    /// <summary>
    /// Выдать ОДИН файл версии. Это первое, что каталог не просто рассказывает, а делает, — и
    /// границы у этого действия жёсткие.
    ///
    /// Файл выбирается ролью и именем ИЗ МАНИФЕСТА той же версии: это ключ поиска, а не часть
    /// пути. Файла нет в манифесте — ответа не будет, даже если он лежит на диске рядом.
    ///
    /// Размер ограничен <see cref="MaxFetchBytes"/>. Предел нужен не из экономии: ответ — одна
    /// строка JSON, и строка на сотни мегабайт кладёт и отправителя, и получателя. Проект ПЛК
    /// целиком через эту дверь не проходит и не должен — для него есть общий диск.
    ///
    /// Содержимое едет в base64. Расточительно на треть, но это единственный способ провести
    /// двоичные данные по строчному договору, не заводя второго канала.
    /// </summary>
    private object Fetch(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters, "firmwareId", "executionId", "role", "name");
        var record = Find(parameters);

        var role = OptionalString(parameters, "role")
            ?? throw new CatalogException(ServiceErrorCode.BadRequest, "Нужен параметр role.");
        var name = OptionalString(parameters, "name")
            ?? throw new CatalogException(ServiceErrorCode.BadRequest, "Нужен параметр name.");

        var file = _files.Fetch(record, role, name, MaxFetchBytes);
        return new
        {
            role = file.Role,
            name = file.Name,
            bytes = file.Bytes,
            sha256 = file.Sha256,
            content = Convert.ToBase64String(file.Content),
        };
    }

    private object VerifyFiles(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters, "firmwareId", "executionId", "files");
        var record = Find(parameters);
        return _files.Verify(record, ExpectedFiles(parameters));
    }

    // ── Общее ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>Записи, на которые вообще можно сослаться снаружи.
    ///
    /// Отсеиваются две вещи. Без <c>sync_id</c> — строка, которой на другой машине не существует
    /// (см. <see cref="CatalogSubject.IsAddressable"/>). Строки-КОНФИГУРАЦИИ (<c>config_name</c>) —
    /// это не отдельные прошивки, а варианты одной и той же: те же файлы, тот же номер, отличается
    /// только набор тегов (см. FirmwareConfigService). Отдай их наружу — и каталог показывал бы одну
    /// прошивку десятью субъектами с одинаковым содержимым.</summary>
    private IEnumerable<FwVersionRecord> Addressable() =>
        (_records ??= _load()).Where(r => CatalogSubject.From(r).IsAddressable)
                              .Where(r => string.IsNullOrEmpty(r.ConfigName));

    private FwVersionRecord Find(JsonElement parameters)
    {
        var firmwareId = OptionalString(parameters, "firmwareId")
            ?? throw new CatalogException(ServiceErrorCode.BadRequest, "Нужен параметр firmwareId.");
        var found = Addressable().Where(r => string.Equals(r.SyncId, firmwareId, StringComparison.Ordinal)).ToList();
        if (found.Count == 0)
            throw new CatalogException(ServiceErrorCode.NotFound, "Прошивки с таким firmwareId в каталоге нет.");
        if (found.Count > 1)
            throw new CatalogException(ServiceErrorCode.Internal,
                "В базе несколько записей с этим firmwareId — каталог отдать однозначный ответ не может.");

        var record = found[0];
        // Исполнение в запросе необязательно (его однозначно определяет сама запись), но если оно
        // пришло — обязано совпасть. Иначе внешняя сторона, спросившая «3 насоса» и получившая
        // базовую сборку, узнала бы о подмене у шкафа.
        var executionId = OptionalString(parameters, "executionId");
        if (executionId is not null &&
            FwExecution.Normalize(executionId) != CatalogSubject.From(record).ExecutionId)
            throw new CatalogException(ServiceErrorCode.NotFound,
                "У прошивки с этим firmwareId другое исполнение.");
        return record;
    }

    /// <summary>Снимок без файлов и без длинных текстов. Собирается ПОЛЯМИ, а не сериализацией
    /// записи базы: см. предупреждение в <see cref="CatalogSnapshot"/> — пути наружу не уходят, и
    /// случайно уехать они не должны даже вместе с новой колонкой.</summary>
    private static CatalogSnapshot Brief(FwVersionRecord r) => new(
        Subject: CatalogSubject.From(r),
        VersionSignature: r.VersionRaw,
        HwVersion: r.HwVersion,
        SwVersion: r.SwVersion,
        UploadDate: r.UploadDate,
        GroupName: r.GroupName,
        SubtypeName: r.SubtypeName,
        ControllerName: r.CtrlName,
        LaunchTypes: r.LaunchTypes.ToList(),
        Tags: r.Tags,
        Status: r.Status,
        Archived: r.Archived,
        Released: r.Released,
        IsOpc: r.IsOpc);

    private static IReadOnlyList<CatalogFileEntry> ExpectedFiles(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("files", out var files))
            return Array.Empty<CatalogFileEntry>();
        if (files.ValueKind != JsonValueKind.Array)
            throw new CatalogException(ServiceErrorCode.BadRequest, "Параметр files должен быть массивом.");

        var result = new List<CatalogFileEntry>();
        foreach (var item in files.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !ServiceProtocol.TryString(item, "role", out var role) ||
                !ServiceProtocol.TryString(item, "name", out var name) ||
                !ServiceProtocol.TryString(item, "sha256", out var sha))
                throw new CatalogException(ServiceErrorCode.BadRequest,
                    "Каждый элемент files — объект с полями role, name, sha256.");
            var bytes = item.TryGetProperty("bytes", out var size) && size.ValueKind == JsonValueKind.Number
                ? size.GetInt64()
                : -1;
            result.Add(new CatalogFileEntry(role, name, bytes, sha));
        }
        return result;
    }

    private static string? OptionalString(JsonElement parameters, string name) =>
        ServiceProtocol.TryString(parameters, name, out var value) ? value : null;

    private static bool OptionalBool(JsonElement parameters, string name)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty(name, out var property))
            return false;
        return property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new CatalogException(ServiceErrorCode.BadRequest, $"Параметр {name} должен быть true или false."),
        };
    }

    private static int? OptionalInt(JsonElement parameters, string name)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty(name, out var property))
            return null;
        if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out var value) || value <= 0)
            throw new CatalogException(ServiceErrorCode.BadRequest, $"Параметр {name} должен быть целым больше нуля.");
        return value;
    }
}
