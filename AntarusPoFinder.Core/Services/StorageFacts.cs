using System;

namespace AntarusPoFinder.Core.Services;

/// <summary>
/// Всё, что раме позволено знать о хранилище: заполнено ли и можно ли выкладывать. Ни адреса, ни
/// ключа здесь нет и быть не может — запись просто не умеет их хранить.
///
/// Отдельный тип, а не <see cref="S3Settings"/>, выбран намеренно: служба, у которой секрет лежит
/// в поле, рано или поздно его напечатает. Здесь печатать нечего.
/// </summary>
public sealed record StorageFacts(
    bool Enabled,
    bool HasAddress,
    bool HasCredentials,
    long MaxFileBytes,
    bool HardSizeLimit)
{
    public bool CanPublish => Enabled && HasAddress && HasCredentials;

    public static StorageFacts From(S3Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new StorageFacts(settings.Enabled, settings.HasAddress, settings.HasCredentials,
            settings.MaxFileBytes, settings.HardSizeLimit);
    }

    /// <summary>
    /// Прочитать факты прямо из базы настроек, НЕ открывая её обычным путём — см.
    /// <see cref="SettingsPeek"/>. Секретный ключ не расшифровывается: достаточно знать, что
    /// строка непуста.
    /// </summary>
    public static StorageFacts? Read(string databasePath)
    {
        var values = SettingsPeek.Read(databasePath,
            "s3_endpoint", "s3_bucket", "s3_access_key", "s3_secret_key",
            "s3_publish", "hosting_max_file_mb", "hosting_size_limit_hard");
        if (values is null) return null;

        var megabytes = int.TryParse(values["hosting_max_file_mb"], out var mb) && mb > 0
            ? mb
            : (int)(S3Settings.DefaultMaxFileBytes / 1024 / 1024);

        return new StorageFacts(
            Enabled: values["s3_publish"].Equals("true", StringComparison.OrdinalIgnoreCase),
            HasAddress: values["s3_endpoint"].Length > 0 && values["s3_bucket"].Length > 0,
            HasCredentials: values["s3_access_key"].Length > 0 && values["s3_secret_key"].Length > 0,
            MaxFileBytes: (long)megabytes * 1024 * 1024,
            HardSizeLimit: !values["hosting_size_limit_hard"].Equals("false", StringComparison.OrdinalIgnoreCase));
    }
}
