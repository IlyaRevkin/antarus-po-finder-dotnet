using System;
using System.Linq;
using System.Text.Json.Serialization;

namespace AntarusPoFinder.Contracts;

public sealed record SubjectId
{
    [JsonPropertyName("catalog_id")] public string CatalogId { get; }
    [JsonPropertyName("firmware_id")] public string FirmwareId { get; }
    [JsonPropertyName("execution_id")] public string ExecutionId { get; }
    [JsonPropertyName("family_id")] public string FamilyId { get; }
    [JsonPropertyName("artifact_role")] public ArtifactRole ArtifactRole { get; }

    [JsonConstructor]
    public SubjectId(string catalogId, string firmwareId, string executionId, string familyId, ArtifactRole artifactRole)
    {
        CatalogId = ContractValue.Identifier(catalogId);
        FirmwareId = ContractValue.Identifier(firmwareId);
        // ИСПОЛНЕНИЕ И СЕМЕЙСТВО БЫВАЮТ ПУСТЫМИ, И ЭТО ВАЛИДНОЕ ЗНАЧЕНИЕ, А НЕ «НЕТ ДАННЫХ».
        // Пустое исполнение означает базовую сборку — так устроена колонка fw_versions.execution
        // (см. FwExecution.Normalize и комментарий к миграции в Database.cs), и подавляющее
        // большинство прошивок именно такие. Пустое семейство означает «не копия»: copy_of
        // заполнен только у прошивок, скопированных под другой подтип.
        //
        // Требовать здесь непустую строку значило бы, что субъект обычной прошивки построить
        // нельзя вовсе — то есть пакет непригоден для своей единственной задачи.
        ExecutionId = ContractValue.OptionalIdentifier(executionId);
        FamilyId = ContractValue.OptionalIdentifier(familyId);
        ArtifactRoleConverter.Name(artifactRole);
        ArtifactRole = artifactRole;
    }

    // Двоеточие запрещено внутри идентификаторов, поэтому границы частей однозначны.
    public override string ToString()
        => $"{CatalogId}:{FirmwareId}:{ExecutionId}:{FamilyId}:{ArtifactRoleConverter.Name(ArtifactRole)}";
}

internal static class ContractValue
{
    // Участники могут работать на разных ОС. Проверка по правилам локальной ОС
    // пропустила бы, например, имя с буквой диска на Linux.
    public static string Identifier(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Ожидался идентификатор без пути.", nameof(value));
        return Checked(value);
    }

    /// <summary>Часть субъекта, которой у прошивки может не быть вовсе. Пусто — это значение
    /// («базовая сборка», «не копия»), а не пробел в данных, поэтому отвергать его нельзя.
    /// Всё остальное проверяется так же строго, как у обязательной части.</summary>
    public static string OptionalIdentifier(string? value)
        => string.IsNullOrEmpty(value) ? "" : Checked(value!);

    /// <summary>Человекочитаемое поле: пробелы и обратные слэши доменного логина допустимы, но
    /// абсолютного пути и управляющих символов в договоре быть не должно.</summary>
    public static string FreeText(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Значение не задано.", name);
        if (value.Any(char.IsControl) || value.Contains(":\\") || value.StartsWith("\\\\", StringComparison.Ordinal))
            throw new ArgumentException("В договоре не передаются пути.", name);
        return value;
    }

    private static string Checked(string value)
    {
        if (value is "." or ".." || value.Any(c => c is '/' or '\\' or ':' || char.IsControl(c)))
            throw new ArgumentException("Ожидался идентификатор без пути.", nameof(value));

        return value;
    }
}
