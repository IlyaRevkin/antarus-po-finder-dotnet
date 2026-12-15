using System.IO;
using System.Text.Json;

namespace AntarusPoFinder.App.Services;

/// <summary>Локальные параметры страницы поиска схем. Пароли и состояние запуска не хранятся.</summary>
public sealed record SchematicWebLocalSettings(string Address, int Port, string[] Allowed, string Root = "")
{
    public static SchematicWebLocalSettings Defaults => new("10.0.67.61", 8766, Array.Empty<string>());

    public static SchematicWebLocalSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return Defaults;
            var value = JsonSerializer.Deserialize<SchematicWebLocalSettings>(File.ReadAllText(path));
            if (value is null || string.IsNullOrWhiteSpace(value.Address) || value.Port is < 1 or > 65535 || value.Allowed is null)
                return Defaults;
            return new(value.Address.Trim(), value.Port, value.Allowed.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToArray(), value.Root ?? "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return Defaults;
        }
    }

    public void Save(string path)
    {
        if (string.IsNullOrWhiteSpace(Address) || Port is < 1 or > 65535 || Allowed is null)
            throw new ArgumentException("Некорректные локальные параметры поиска схем.");
        var directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new ArgumentException("Не указана папка настроек.");
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, ".schematic-web-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
