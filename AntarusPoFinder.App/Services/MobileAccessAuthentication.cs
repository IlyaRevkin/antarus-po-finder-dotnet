using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace AntarusPoFinder.App.Services;

/// <summary>Один HTTPS-вход для всех разделов мобильного доступа. Пароли не сохраняются.</summary>
public sealed class MobileAccessAuthentication
{
    private readonly string _domain;
    private readonly Func<string, string, string, bool> _validate;
    private readonly ConcurrentDictionary<string, (string User, DateTime Expires)> _sessions = new();
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _attempts = new();
    private readonly SemaphoreSlim _directoryRequests = new(4);
    public X509Certificate2 Certificate { get; }
    public string Address { get; }

    public MobileAccessAuthentication(X509Certificate2 certificate, string address, string domain)
        : this(certificate, address, domain, (domain, user, password) =>
            WindowsGroupAuth.ValidateAdCredentials(domain, user, password, out _)) { }

    internal MobileAccessAuthentication(X509Certificate2 certificate, string address, string domain,
        Func<string, string, string, bool> validate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        if (!certificate.HasPrivateKey || certificate.NotBefore.ToUniversalTime() > DateTime.UtcNow || certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
            throw new ArgumentException("Сертификат HTTPS недействителен или не содержит закрытый ключ.");
        if (!IPAddress.TryParse(address, out var ip) || ip.Equals(IPAddress.Any))
            throw new ArgumentException("Укажите IPv4-адрес этого компьютера.");
        if (!certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().Any(s => s.EnumerateIPAddresses().Contains(ip)))
            throw new ArgumentException("В сертификате нет указанного IPv4-адреса (SAN).");
        var eku = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        if (eku is not null && !eku.EnhancedKeyUsages.Cast<Oid>().Any(x => x.Value == "1.3.6.1.5.5.7.3.1"))
            throw new ArgumentException("Сертификат не предназначен для HTTPS-сервера.");
        if (string.IsNullOrWhiteSpace(domain)) throw new ArgumentException("В настройках Finder не указан домен AD.");
        _domain = domain.Trim();
        _validate = validate ?? throw new ArgumentNullException(nameof(validate));
        Certificate = certificate;
        Address = address;
    }

    internal bool Authorize(Stream stream, string[] headers, string method, string tail, string body, EndPoint? remote, string pathToken, int port, out string authenticatedUser)
    {
        authenticatedUser = "";
        string prefix = "/" + pathToken + "/";
        string route = tail.Trim('/');
        if (method == "POST")
        {
            var origins = headers.Skip(1).Where(x => x.StartsWith("Origin:", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (origins.Length != 1 || !Uri.TryCreate(origins[0][7..].Trim(), UriKind.Absolute, out var origin) ||
                origin.Scheme != Uri.UriSchemeHttps || !string.Equals(origin.Host, Address, StringComparison.OrdinalIgnoreCase) || origin.Port != port ||
                origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0 || origin.UserInfo.Length != 0)
            { Respond(stream, 403, "Запрос отклонён."); return false; }
        }
        string cookie = headers.Skip(1).Where(x => x.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
            .SelectMany(x => x[7..].Split(';')).Select(x => x.Trim()).FirstOrDefault(x => x.StartsWith("finder_session=", StringComparison.Ordinal))?[15..] ?? "";
        if (route == "login" && method == "POST")
        {
            var ip = (remote as IPEndPoint)?.Address.ToString() ?? "unknown";
            var now = DateTime.UtcNow;
            if (_attempts.Count >= 10000 || _sessions.Count >= 10000) TrimExpired(now);
            if (_attempts.Count >= 10000 && !_attempts.ContainsKey(ip)) { Respond(stream, 503, "Сервер занят."); return false; }
            var attempts = _attempts.GetOrAdd(ip, _ => new Queue<DateTime>());
            lock (attempts)
            {
                while (attempts.Count > 0 && now - attempts.Peek() > TimeSpan.FromMinutes(1)) attempts.Dequeue();
                if (attempts.Count >= 8) { Respond(stream, 429, "Слишком много попыток."); return false; }
                attempts.Enqueue(now);
            }
            var fields = ParseForm(body);
            var user = fields.GetValueOrDefault("user", "").Trim();
            var password = fields.GetValueOrDefault("password", "");
            var slash = user.IndexOf('\\');
            if (user.Length > 200 || password.Length is 0 or > 512 || slash <= 0 || slash == user.Length - 1 ||
                user.IndexOf('\\', slash + 1) >= 0 || !string.Equals(user[..slash], _domain, StringComparison.OrdinalIgnoreCase) || !ValidateWithLimit(user[(slash + 1)..], password))
            { Respond(stream, 403, "Неверные учётные данные или нет доступа."); return false; }
            if (_sessions.Count >= 10000) { Respond(stream, 503, "Сервер занят."); return false; }
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            _sessions[token] = (user, now.AddHours(8));
            Respond(stream, 303, "", $"Location: {prefix}\r\nSet-Cookie: finder_session={token}; Path={prefix}; Secure; HttpOnly; SameSite=Strict\r\n");
            return false;
        }
        if (cookie.Length == 64 && _sessions.TryGetValue(cookie, out var session) && session.Expires > DateTime.UtcNow)
        {
            if (route == "logout" && method == "POST")
            {
                _sessions.TryRemove(cookie, out _);
                Respond(stream, 303, "", $"Location: {prefix}\r\nSet-Cookie: finder_session=; Path={prefix}; Secure; HttpOnly; SameSite=Strict; Max-Age=0\r\n");
                return false;
            }
            authenticatedUser = session.User;
            return true;
        }
        if (cookie.Length > 0) _sessions.TryRemove(cookie, out _);
        if (method != "GET" && method != "HEAD") { Respond(stream, 403, "Требуется вход."); return false; }
        var html = $"<!doctype html><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\"><title>Вход в Finder</title><h1>Вход в Finder</h1><form action=\"{prefix}login\" method=\"post\"><label>Домен\\логин <input name=\"user\" maxlength=\"200\" required></label><br><label>Пароль <input type=\"password\" name=\"password\" maxlength=\"512\" required></label><br><button>Войти</button></form>";
        Respond(stream, 401, html);
        return false;
    }

    private bool ValidateWithLimit(string user, string password)
    {
        if (!_directoryRequests.Wait(0)) return false;
        var task = Task.Run(() => { try { return _validate(_domain, user, password); } catch { return false; } finally { _directoryRequests.Release(); } });
        return task.Wait(TimeSpan.FromSeconds(10)) && task.Result;
    }

    internal void TrimExpired(DateTime now)
    {
        foreach (var item in _sessions)
            if (item.Value.Expires <= now) _sessions.TryRemove(item.Key, out _);
        foreach (var item in _attempts)
        {
            lock (item.Value)
            {
                while (item.Value.Count > 0 && now - item.Value.Peek() > TimeSpan.FromMinutes(1)) item.Value.Dequeue();
                if (item.Value.Count == 0) _attempts.TryRemove(new KeyValuePair<string, Queue<DateTime>>(item.Key, item.Value));
            }
        }
    }

    private static Dictionary<string, string> ParseForm(string body) => body.Split('&').Select(x => x.Split('=', 2)).Where(x => x.Length == 2)
        .GroupBy(x => WebUtility.UrlDecode(x[0]), StringComparer.Ordinal).ToDictionary(x => x.Key, x => WebUtility.UrlDecode(x.First()[1]), StringComparer.Ordinal);

    private static void Respond(Stream stream, int status, string body, string headers = "")
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 303 ? "See Other" : status == 401 ? "Unauthorized" : status == 429 ? "Too Many Requests" : status == 503 ? "Service Unavailable" : "Forbidden")}\r\nContent-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nContent-Security-Policy: default-src 'self'; frame-ancestors 'none'\r\n{headers}Content-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
        stream.Write(header); stream.Write(bytes); stream.Flush();
    }
}
