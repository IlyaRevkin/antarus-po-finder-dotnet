using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Hosting;

namespace AntarusPoFinder.App.Services;

internal sealed record MobileSecuritySettings(string Address, string Thumbprint)
{
    internal static string SettingsPath => Path.Combine(ConfigService.AppData, "mobile-security-settings.json");
    internal bool IsEmpty => string.IsNullOrWhiteSpace(Address) && string.IsNullOrWhiteSpace(Thumbprint);

    internal static MobileSecuritySettings Read()
    {
        try
        {
            return JsonSerializer.Deserialize<MobileSecuritySettings>(File.ReadAllText(SettingsPath))
                ?? throw new JsonException("Пустые настройки HTTPS.");
        }
        catch (FileNotFoundException) { return new("", ""); }
        catch (DirectoryNotFoundException) { return new("", ""); }
    }
}

// Оба экрана используют один слушатель. Уход со страницы не меняет срок его жизни.
internal sealed class FinderMobileServer
{
    internal const string PathKey = "mobile_connections_path";
    internal static bool Sandbox => Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX") == "1";
    internal FinderMobileSession? Session { get; private set; }
    internal bool Managed { get; private set; }
    internal string? Error { get; private set; }

    internal void Restore(AppServices services)
    {
        if (Sandbox) return;
        try
        {
            // Отдельное окно и другая сборка могут пользоваться тем же файлом.
            // Без явного выбора в этом профиле Finder не должен открывать порт.
            var path = services.Cfg.Get(PathKey);
            if (path.Length == 0) return;
            if (!File.Exists(path))
                throw new FileNotFoundException("Файл настроек мобильного сервера недоступен.", path);
            var settings = ServerSettings.Read(path);
            if (!settings.FinderEnabled) return;
            if (string.IsNullOrWhiteSpace(settings.Token)) settings.Save(path);
            Apply(services, settings);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    internal static IPAddress Validate(ServerSettings settings)
    {
        if (settings.Port is < 1 or > 65535)
            throw new ArgumentException("Укажите порт от 1 до 65535.");
        ServerSettings.AddressChoices(settings.DisplayAddress, []);
        if (string.IsNullOrWhiteSpace(settings.ListenAddress)) return IPAddress.Any;
        if (!IPAddress.TryParse(settings.ListenAddress, out var bind) ||
            bind.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("Для прослушивания укажите IPv4 этого компьютера или оставьте поле пустым.");
        return bind;
    }

    internal void Apply(AppServices services, ServerSettings settings)
    {
        if (Managed || settings.FinderEnabled) Stop();
        Managed = settings.FinderEnabled;
        Error = null;
        if (!Managed) return;
        try
        {
            if (Sandbox) throw new InvalidOperationException("В тестовом профиле сервер отключён.");
            var bind = Validate(settings);
            var choices = ServerSettings.AddressChoices(settings.DisplayAddress,
                bind.Equals(IPAddress.Any) ? ServerSettings.ActiveAddresses() : [bind]);
            Session = new FinderMobileSession(services, settings, MobileSecuritySettings.Read(),
                bind, choices.FirstOrDefault());
        }
        catch (Exception ex)
        {
            Error = ex is SocketException ? $"Не удалось открыть TCP {settings.Port}. {ex.Message}" : ex.Message;
        }
    }

    internal void StartTemporary(AppServices services, MobileSecuritySettings security)
    {
        if (Managed || Sandbox || Session != null) return;
        Session = new FinderMobileSession(services, new ServerSettings
        {
            Port = services.Cfg.MobileServerPort(),
            Token = services.Cfg.MobileAccessToken()
        }, security);
    }

    internal void Stop()
    {
        Session?.Dispose();
        Session = null;
    }
}
