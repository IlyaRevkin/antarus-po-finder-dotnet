using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace AntarusPoFinder.Core.Services;

/// <summary>
/// Подглядеть в базу настроек, не открывая её обычным путём.
///
/// Обычное открытие (<c>new Database(path)</c>) переносит схему вперёд. Для самой программы это
/// правильно, а для служб платформы — нет: хост новой версии мигрировал бы базу установленного
/// рядом Финдера постарше, и тот перестал бы её понимать. Поэтому здесь только чтение, своим
/// соединением в режиме ReadOnly.
///
/// Службы берут отсюда исключительно «заполнено или нет». Расшифровки секретов здесь нет и не
/// должно появиться: значение, которое не прочитано, невозможно напечатать.
/// </summary>
public static class SettingsPeek
{
    /// <summary>Значения названных настроек. <c>null</c>, если базы нет вовсе — это штатный ответ,
    /// а не поломка: Финдер на машине может быть не установлен.</summary>
    public static IReadOnlyDictionary<string, string>? Read(string databasePath, params string[] keys)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath)) return null;
        ArgumentNullException.ThrowIfNull(keys);

        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM settings WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            values[key] = command.ExecuteScalar() as string ?? "";
        }
        return values;
    }
}
