using System;
using System.IO;
using Microsoft.Data.Sqlite;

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
    /// Прочитать факты прямо из базы настроек, НЕ открывая её обычным путём.
    ///
    /// Обычное открытие (<c>new Database(path)</c>) переносит схему вперёд. Для самой программы это
    /// правильно, а для службы — нет: хост новой версии мигрировал бы базу установленного рядом
    /// Финдера постарше, и тот перестал бы её понимать. Поэтому здесь только чтение, своим
    /// соединением в режиме ReadOnly, и секретный ключ не расшифровывается — достаточно знать, что
    /// строка непуста.
    /// </summary>
    public static StorageFacts? Read(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath)) return null;

        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();

        string Value(string key)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM settings WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            return command.ExecuteScalar() as string ?? "";
        }

        var megabytes = int.TryParse(Value("hosting_max_file_mb"), out var mb) && mb > 0
            ? mb
            : (int)(S3Settings.DefaultMaxFileBytes / 1024 / 1024);

        return new StorageFacts(
            Enabled: Value("s3_publish").Equals("true", StringComparison.OrdinalIgnoreCase),
            HasAddress: Value("s3_endpoint").Length > 0 && Value("s3_bucket").Length > 0,
            HasCredentials: Value("s3_access_key").Length > 0 && Value("s3_secret_key").Length > 0,
            MaxFileBytes: (long)megabytes * 1024 * 1024,
            HardSizeLimit: !Value("hosting_size_limit_hard").Equals("false", StringComparison.OrdinalIgnoreCase));
    }
}
