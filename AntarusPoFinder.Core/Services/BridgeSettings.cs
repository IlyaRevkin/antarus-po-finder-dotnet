using AntarusPoFinder.Core.Infrastructure;

namespace AntarusPoFinder.Core.Services;

/// <summary>Обычный класс: автоматический ToString у record раскрыл бы учётные данные в журнале.</summary>
public sealed class BridgeSettings
{
    public string Address { get; init; } = "";
    public int Port { get; init; } = 443;
    public bool UseTls { get; init; } = true;
    public string UserName { get; init; } = "";
    public string Password { get; init; } = "";

    public BridgeEndpoint Endpoint()
    {
        if (Port is < 1 or > 65535)
            throw new ArgumentException("Порт должен быть числом от 1 до 65535.");

        var host = Address.Trim();
        if (host.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(host, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 ||
                uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new ArgumentException("Укажите имя сервера или IP без пути, учётных данных и параметров URL.");
            if ((uri.Scheme == "https") != UseTls)
                throw new ArgumentException("Схема адреса и признак защищённого соединения должны совпадать.");
            // Порт вводится отдельно; два разных порта в одной форме дают непредсказуемую настройку.
            var authority = host[(host.IndexOf("://", StringComparison.Ordinal) + 3)..].TrimEnd('/');
            var explicitPort = authority.StartsWith('[') ? authority.Contains("]:", StringComparison.Ordinal) : authority.Contains(':');
            if (explicitPort && uri.Port != Port)
                throw new ArgumentException("Порт в адресе отличается от поля «Порт».");
            host = uri.IdnHost;
        }
        host = host.Trim('[', ']');
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || host.Length == 0)
            throw new ArgumentException("Укажите корректное DNS-имя сервера или IP-адрес. Порт задаётся отдельно.");
        return new BridgeEndpoint(host, Port, UseTls);
    }
}

public sealed record BridgeEndpoint(string Host, int Port, bool UseTls);

public partial class ConfigService
{
    internal BridgeSettings ReadBridgeSettings() => new()
    {
        Address = Get("bridge_address"),
        Port = int.TryParse(Get("bridge_port"), out var port) ? port : 443,
        UseTls = Get("bridge_tls") != "false",
        UserName = ReadBridgeSecret("bridge_user"),
        Password = ReadBridgeSecret("bridge_password"),
    };

    private string ReadBridgeSecret(string key)
    {
        var stored = Get(key);
        // Открытый текст не принимаем даже из вручную изменённой или старой базы.
        if (!stored.StartsWith(EncryptedPrefix, StringComparison.Ordinal)) return "";
        try { return ConfigFileCrypto.TryDecrypt(Convert.FromBase64String(stored[EncryptedPrefix.Length..])) ?? ""; }
        catch (FormatException) { return ""; }
    }

    internal void WriteBridgeSettings(BridgeSettings settings)
    {
        settings.Endpoint();
        // Шифруем до первой записи: ошибка шифрования не должна оставлять половину реквизитов.
        string Encrypt(string value) => value.Length == 0 ? ""
            : EncryptedPrefix + Convert.ToBase64String(ConfigFileCrypto.Encrypt(value));
        var user = Encrypt(settings.UserName);
        var password = Encrypt(settings.Password);
        Set("bridge_address", settings.Address.Trim());
        Set("bridge_port", settings.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Set("bridge_tls", settings.UseTls ? "true" : "false");
        Set("bridge_user", user);
        Set("bridge_password", password);
    }
}
