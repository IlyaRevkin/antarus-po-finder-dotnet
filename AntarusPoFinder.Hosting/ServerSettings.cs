using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AntarusPoFinder.Hosting;

public sealed class ServerSettings
{
    public const int DefaultPort = 9877;
    public bool FinderEnabled { get; set; }
    public string ListenAddress { get; set; } = "";
    public string DisplayAddress { get; set; } = "";
    public int Port { get; set; } = DefaultPort;
    public string SharedConfig { get; set; } = "";
    public string FirmwareRoot { get; set; } = "";
    public string SchematicsRoot { get; set; } = "";

    // Токен — единственный секрет. Храним открыто с унаследованными правами папки:
    // ссылка в закладках должна пережить перезапуск, в том числе под другой учётной записью.
    public string Token { get; set; } = "";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        // Если вместо настроек выбрали общий снимок, не перезаписываем его при выпуске токена.
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = true
    };

    public static string ResolvePath(string? path) => string.IsNullOrWhiteSpace(path)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Antarus", "MobileServer", "connections.json")
        : Path.GetFullPath(path.Trim());

    public static ServerSettings Read(string path)
    {
        path = ResolvePath(path);
        var settings = File.Exists(path)
            ? JsonSerializer.Deserialize<ServerSettings>(File.ReadAllText(path), Json)
                ?? throw new InvalidDataException("Пустой файл настроек.")
            : new ServerSettings();
        if (!string.IsNullOrWhiteSpace(settings.Token) && settings.Token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new InvalidDataException("В токене допустимы только латинские буквы, цифры, дефис и подчёркивание.");
        return settings;
    }

    public static ServerSettings Load(string path)
    {
        var settings = Read(path);
        if (string.IsNullOrWhiteSpace(settings.Token))
            settings.Save(path);
        return settings;
    }

    public void Save(string path)
    {
        path = ResolvePath(path);
        if (string.IsNullOrWhiteSpace(Token))
            Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public static string[] AddressChoices(string? display, IEnumerable<IPAddress> addresses)
    {
        if (!string.IsNullOrWhiteSpace(display))
        {
            if (Uri.CheckHostName(display.Trim()) is not (UriHostNameType.IPv4 or UriHostNameType.Dns))
                throw new ArgumentException("Для телефона укажите IPv4 или имя узла без http:// и порта.");
            return [display.Trim()];
        }
        return addresses.Where(ip => ip.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && !ip.ToString().StartsWith("169.254."))
            .Select(ip => ip.ToString()).Distinct().ToArray();
    }

    public static IEnumerable<IPAddress> ActiveAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address);
}
