using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace AntarusPoFinder.Contracts;

public sealed class ManifestFile
{
    [JsonPropertyName("role")] public ArtifactRole Role { get; }
    [JsonPropertyName("relative_name")] public string RelativeName { get; }
    [JsonPropertyName("length")] public long Length { get; }
    [JsonPropertyName("sha256")] public string Sha256 { get; }

    [JsonConstructor]
    public ManifestFile(ArtifactRole role, string relativeName, long length, string sha256)
    {
        ArtifactRoleConverter.Name(role);
        if (string.IsNullOrWhiteSpace(relativeName))
            throw new ArgumentException("Не задано имя файла.", nameof(relativeName));

        // Проверяем каждый сегмент до передачи имени получателю. Иначе через ".."
        // можно выйти из каталога, даже если само имя не начинается с корня.
        foreach (var part in relativeName.Replace('\\', '/').Split('/'))
        {
            ContractValue.Identifier(part);
            if (part.EndsWith(" ", StringComparison.Ordinal) || part.EndsWith(".", StringComparison.Ordinal))
                throw new ArgumentException("Неоднозначное имя файла.", nameof(relativeName));
        }

        if (length < 0)
            throw new ArgumentOutOfRangeException(nameof(length));
        if (sha256 == null || sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
            throw new ArgumentException("SHA-256 должен содержать 64 шестнадцатеричные цифры.", nameof(sha256));

        Role = role;
        RelativeName = relativeName;
        Length = length;
        Sha256 = sha256;
    }
}

public sealed class SnapshotOrigin
{
    [JsonPropertyName("actor")] public string Actor { get; }
    [JsonPropertyName("tool")] public string Tool { get; }

    [JsonConstructor]
    public SnapshotOrigin(string actor, string tool)
    {
        // Происхождение — это «кто и чем зафиксировал», и оба поля человекочитаемые. Доменный
        // логин приезжает как «ДОМЕН\\пользователь», а название инструмента содержит версию и
        // пробелы, поэтому мерка идентификатора тут не годится: она отвергала бы нормальные
        // значения. Проверяем лишь то, ради чего ограничение и заведено, — чтобы наружу не уехал
        // локальный путь и управляющие символы.
        Actor = ContractValue.FreeText(actor, nameof(actor));
        Tool = ContractValue.FreeText(tool, nameof(tool));
    }
}

public sealed class Snapshot
{
    [JsonPropertyName("subject")] public SubjectId Subject { get; }
    [JsonPropertyName("manifest_id")] public string ManifestId { get; }
    [JsonPropertyName("files")] public IReadOnlyList<ManifestFile> Files { get; }
    [JsonPropertyName("origin")] public SnapshotOrigin Origin { get; }
    [JsonPropertyName("observed_at_utc")] public DateTimeOffset ObservedAtUtc { get; }
    [JsonPropertyName("technical_revision")] public long TechnicalRevision { get; }

    [JsonConstructor]
    public Snapshot(SubjectId subject, string manifestId, IReadOnlyList<ManifestFile> files,
        SnapshotOrigin origin, DateTimeOffset observedAtUtc, long technicalRevision)
    {
        Subject = subject ?? throw new ArgumentNullException(nameof(subject));
        ManifestId = ContractValue.Identifier(manifestId);
        if (files == null || files.Any(file => file == null))
            throw new ArgumentException("Нужен список файлов без пустых элементов.", nameof(files));

        // Изменение исходного списка не должно менять уже зафиксированный снимок.
        Files = Array.AsReadOnly(files.ToArray());
        Origin = origin ?? throw new ArgumentNullException(nameof(origin));
        ObservedAtUtc = observedAtUtc.ToUniversalTime();
        TechnicalRevision = technicalRevision;
    }
}
