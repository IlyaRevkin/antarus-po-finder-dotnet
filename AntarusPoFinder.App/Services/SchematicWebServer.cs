using System.Collections.Concurrent;
using System.IO;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Services;

/// <summary>Отдельный HTTPS-сервер схем. Вход — проверка AD, на каждом запросе проверяется сессия и явный список пользователей.</summary>
public sealed class SchematicWebServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly string _root;
    private readonly string _finalRoot;
    private readonly HashSet<string> _allowed;
    private readonly ConcurrentDictionary<string, string> _files = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _searchGate = new(1, 1);
    private readonly SemaphoreSlim _requestGate = new(16, 16);
    private readonly bool _localTestOnly;
    private readonly Func<string, string, string, bool> _validateAd;
    private readonly ConcurrentDictionary<string, (string User, DateTime Expires)> _sessions = new();
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _attempts = new();
    public int Port { get; }
    public SchematicWebServer(string host, int port, string root, IEnumerable<string> allowed)
        : this(host, port, root, allowed, false, (domain, user, password) =>
            WindowsGroupAuth.ValidateAdCredentials(domain, user, password, out _)) { }

    // Test seam: plaintext is permitted only on loopback behind the TLS test proxy, never for a LAN address.
    internal SchematicWebServer(string host, int port, string root, IEnumerable<string> allowed,
        bool localTestOnly, Func<string, string, string, bool> validateAd)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (!IPAddress.TryParse(host, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || address.Equals(IPAddress.Any))
            throw new ArgumentException("Укажите конкретный IPv4-адрес этого компьютера.", nameof(host));
        if (localTestOnly && !IPAddress.IsLoopback(address)) throw new ArgumentException("Тестовый сервер доступен только на loopback.", nameof(host));
        _localTestOnly = localTestOnly;
        _validateAd = validateAd ?? throw new ArgumentNullException(nameof(validateAd));
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Directory.Exists(_root)) throw new DirectoryNotFoundException("Папка схем недоступна.");
        if ((File.GetAttributes(_root) & FileAttributes.ReparsePoint) != 0) throw new IOException("Корень схем не должен быть ссылкой.");
        using (var rootHandle = CreateFileW(_root, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
            _finalRoot = rootHandle.IsInvalid ? throw new IOException("Корень схем недоступен.") : FinalPath(rootHandle) ?? throw new IOException("Не удалось определить конечный путь папки схем.");
        _allowed = new HashSet<string>(allowed.Select(x => x.Trim()).Where(x => x.Contains('\\') && x.Length > 2), StringComparer.OrdinalIgnoreCase);
        if (_allowed.Count == 0) throw new ArgumentException("Укажите хотя бы одну доменную учётную запись в виде ДОМЕН\\логин.");
        Port = port;
        // HTTP не слушаем вообще: пароль AD и сами схемы допустимо передавать только через TLS.
        // Сертификат и URLACL предварительно настраивает администратор в HTTP.sys.
        _listener.AuthenticationSchemes = AuthenticationSchemes.Anonymous;
        _listener.Prefixes.Add($"{(localTestOnly ? "http" : "https")}://{address}:{port}/schematics/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }
    public void Dispose() { _stop.Cancel(); _listener.Close(); }
    public static bool IsEligibleForAdLogin(string user, string password, IReadOnlySet<string> allowed)
    {
        var slash = user.IndexOf('\\');
        return user.Length <= 200 && password.Length is > 0 and <= 512 && slash > 0 && slash < user.Length - 1 &&
               user.IndexOf('\\', slash + 1) < 0 && allowed.Contains(user);
    }
    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            if (!_requestGate.Wait(0))
            {
                try { Send(context, 503, "Сервер занят. Повторите позже."); } catch { }
                finally { try { context.Response.Close(); } catch { } }
                continue;
            }
            _ = Task.Run(() => { try { Handle(context); } finally { _requestGate.Release(); } });
        }
    }
    private void Handle(HttpListenerContext ctx)
    {
        try
        {
            ctx.Response.Headers["Cache-Control"] = "no-store";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Content-Security-Policy"] = "default-src 'self'; frame-ancestors 'none'";
            if (!ctx.Request.IsSecureConnection && !_localTestOnly) { Send(ctx, 403, "Требуется HTTPS."); return; }
            var path = ctx.Request.Url?.AbsolutePath ?? "";
            if (path == "/schematics/login" && ctx.Request.HttpMethod == "POST") { Login(ctx); return; }
            var token = ctx.Request.Cookies["schematic_session"]?.Value ?? "";
            if (!_sessions.TryGetValue(token, out var session) || !IsSessionAllowed(session.User, session.Expires, DateTime.UtcNow, _allowed))
            {
                if (token.Length > 0) _sessions.TryRemove(token, out _);
                Send(ctx, 401, "<!doctype html><meta charset=\"utf-8\"><title>Вход в поиск схем</title><h1>Вход в поиск схем</h1><form action=\"/schematics/login\" method=\"post\"><label>Домен\\логин <input name=\"user\" maxlength=\"200\" required></label><br><label>Пароль <input type=\"password\" name=\"password\" maxlength=\"512\" required></label><br><button>Войти</button></form>", true);
                return;
            }
            if (path == "/schematics/logout" && ctx.Request.HttpMethod == "POST")
            {
                _sessions.TryRemove(token, out _);
                ctx.Response.Headers.Add("Set-Cookie", "schematic_session=; Path=/schematics/; Secure; HttpOnly; SameSite=Strict; Max-Age=0");
                ctx.Response.Redirect("/schematics/");
                return;
            }
            if (ctx.Request.HttpMethod != "GET") { Send(ctx, 405, "Только чтение."); return; }
            if (path.StartsWith("/schematics/file/", StringComparison.Ordinal))
            {
                var id = path["/schematics/file/".Length..];
                if (!_files.TryGetValue(id, out var file) || !IsSafePath(_root, file)) { Send(ctx, 404, "Файл недоступен."); return; }
                using var input = OpenVerifiedFile(_root, file, _finalRoot);
                if (input is null) { Send(ctx, 404, "Файл недоступен."); return; }
                var (contentType, disposition) = FileHeaders(file);
                ctx.Response.ContentType = contentType;
                ctx.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
                ctx.Response.Headers["Content-Disposition"] = disposition;
                ctx.Response.ContentLength64 = input.Length;
                input.CopyTo(ctx.Response.OutputStream);
                return;
            }
            if (path != "/schematics/" && path != "/schematics") { Send(ctx, 404, "Не найдено."); return; }
            var query = (ctx.Request.QueryString["q"] ?? "").Trim();
            if (query.Length > 120) { Send(ctx, 400, "Слишком длинный запрос."); return; }
            var html = new StringBuilder("<!doctype html><meta charset=\"utf-8\"><title>Поиск схем</title><h1>Поиск схем</h1><form><input name=\"q\" maxlength=\"120\" value=\"")
                .Append(WebUtility.HtmlEncode(query)).Append("\"><button>Найти</button></form><form method=\"post\" action=\"/schematics/logout\"><button>Выйти</button></form>");
            if (query.Length > 0)
            {
                if (!_searchGate.Wait(0)) { Send(ctx, 429, "Поиск уже выполняется. Повторите позже."); return; }
                SearchResult search;
                try { search = Search(query); }
                finally { _searchGate.Release(); }
                html.Append("<p>Найдено: ").Append(search.Hits.Count).Append(" (не более 200)</p>");
                if (search.Incomplete) html.Append("<p>Поиск неполный: часть папок недоступна или достигнут предел. Уточните запрос и проверьте доступ к папкам.</p>");
                html.Append("<p>PDF, PNG, JPG и BMP открываются в браузере; TIFF, DWG и DXF скачиваются и требуют совместимой программы.</p><ul>");
                foreach (var hit in search.Hits)
                {
                    var id = Guid.NewGuid().ToString("N");
                    if (_files.Count >= 10000) _files.Clear();
                    _files[id] = hit.Path;
                    html.Append("<li><a href=\"/schematics/file/").Append(id).Append("\">")
                        .Append(WebUtility.HtmlEncode(hit.CabinetName)).Append(" — ")
                        .Append(WebUtility.HtmlEncode(Path.GetFileName(hit.Path))).Append("</a></li>");
                }
                html.Append("</ul>");
            }
            Send(ctx, 200, html.ToString(), true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpListenerException or InvalidOperationException or ArgumentException or FormatException) { try { Send(ctx, 500, "Не удалось обработать запрос."); } catch { } }
        finally { try { ctx.Response.Close(); } catch { } }
    }
    private void Login(HttpListenerContext ctx)
    {
        var ip = ctx.Request.RemoteEndPoint?.Address.ToString() ?? "unknown";
        if (_attempts.Count > 10000) _attempts.Clear();
        var attempts = _attempts.GetOrAdd(ip, _ => new Queue<DateTime>());
        lock (attempts)
        {
            var now = DateTime.UtcNow;
            while (attempts.Count > 0 && now - attempts.Peek() > TimeSpan.FromMinutes(1)) attempts.Dequeue();
            if (attempts.Count >= 8) { Send(ctx, 429, "Слишком много попыток. Повторите позже."); return; }
            attempts.Enqueue(now);
        }
        if (ctx.Request.ContentLength64 is <= 0 or > 4096) { Send(ctx, 400, "Неверная форма входа."); return; }
        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8, false, 4096, true);
        var body = reader.ReadToEnd();
        var fields = body.Split('&').Select(x => x.Split('=', 2)).Where(x => x.Length == 2)
            .GroupBy(x => Uri.UnescapeDataString(x[0].Replace('+', ' ')), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1].Replace('+', ' ')), StringComparer.Ordinal);
        var user = fields.GetValueOrDefault("user", "").Trim();
        var password = fields.GetValueOrDefault("password", "");
        var slash = user.IndexOf('\\');
        if (!IsEligibleForAdLogin(user, password, _allowed) ||
            !_validateAd(user[..slash], user[(slash + 1)..], password))
        { Send(ctx, 403, "Неверные учётные данные или нет доступа."); return; }
        if (_sessions.Count > 10000) _sessions.Clear();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _sessions[token] = (user, DateTime.UtcNow.AddHours(8));
        ctx.Response.Headers.Add("Set-Cookie", $"schematic_session={token}; Path=/schematics/; Secure; HttpOnly; SameSite=Strict");
        ctx.Response.Redirect("/schematics/");
    }
    private sealed record SearchResult(List<SchematicHit> Hits, bool Incomplete);
    private SearchResult Search(string query)
    {
        var tokens = SchematicService.QueryTokens(query);
        var results = new List<SchematicHit>();
        if (tokens.Length == 0) return new(results, false);
        var incomplete = false;
        var pending = new Stack<string>();
        pending.Push(_root);
        var visited = 0;
        var filesVisited = 0;
        var timer = Stopwatch.StartNew();
        bool Exhausted() => timer.Elapsed >= TimeSpan.FromSeconds(15) || filesVisited >= 20000 || _stop.IsCancellationRequested;
        while (pending.Count > 0 && results.Count < 200 && visited++ < 50000 && !Exhausted())
        {
            var dir = pending.Pop();
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    if (Exhausted() || pending.Count >= 10000) { incomplete = true; break; }
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) pending.Push(sub);
                    else incomplete = true;
                }
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (Exhausted()) { incomplete = true; break; }
                    filesVisited++;
                    if (!SchematicService.SchematicExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
                    if (!IsSafePath(_root, file)) { incomplete = true; continue; }
                    using var verified = OpenVerifiedFile(_root, file, _finalRoot);
                    if (verified is null) { incomplete = true; continue; }
                    var name = string.Equals(dir, _root, StringComparison.OrdinalIgnoreCase)
                        ? Path.GetFileNameWithoutExtension(file) : Path.GetFileName(dir);
                    var hit = new SchematicHit(name, file);
                    if (SchematicService.HitMatches(hit, tokens, false)) results.Add(hit);
                    if (results.Count >= 200) break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { incomplete = true; }
        }
        return new(results.OrderBy(h => h.CabinetName, StringComparer.OrdinalIgnoreCase).ToList(), SearchIsIncomplete(incomplete || Exhausted(), pending.Count, results.Count));
    }
    public static bool IsSafePath(string root, string file, bool checkDefaultExtension = true)
    {
        try
        {
            var basePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var full = Path.GetFullPath(file);
            if (!full.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
            var current = basePath;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            foreach (var segment in Path.GetRelativePath(basePath, full).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, segment);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 &&
                    (!string.Equals(current, full, StringComparison.OrdinalIgnoreCase) || !IsDeduplicatedFile(current))) return false;
            }
            return File.Exists(full) && (!checkDefaultExtension || SchematicService.SchematicExtensions.Contains(Path.GetExtension(full), StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }
    internal static bool SearchIsIncomplete(bool errors, int pending, int count) => errors || pending > 0 || count >= 200;

    internal static bool IsSessionAllowed(string user, DateTime expires, DateTime now, IReadOnlySet<string> allowed)
        => expires > now && allowed.Contains(user);

    internal static (string ContentType, string Disposition) FileHeaders(string file)
    {
        var type = BrowserContentType(file);
        return (type ?? "application/octet-stream", (type is null ? "attachment" : "inline") +
            "; filename*=UTF-8''" + Uri.EscapeDataString(Path.GetFileName(file)));
    }

    internal static string? BrowserContentType(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf", ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif", ".bmp" => "image/bmp", _ => null
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindData
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint SizeHigh, SizeLow, ReparseTag, Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternateName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileW(string path, out FindData data);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindClose(IntPtr handle);

    private static bool IsDeduplicatedFile(string path)
    {
        var handle = FindFirstFileW(path, out var data);
        if (handle == new IntPtr(-1)) return false;
        try { return (data.Attributes & (uint)FileAttributes.Directory) == 0 && data.ReparseTag == 0x80000013; }
        finally { FindClose(handle); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    private static string? FinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(32768);
        var count = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        return count == 0 || count >= buffer.Capacity ? null : buffer.ToString();
    }

    // Validate the opened handle, not merely the pathname checked before opening.
    internal static FileStream? OpenVerifiedFile(string root, string file, string? expectedRoot = null)
    {
        try
        {
            using var rootHandle = CreateFileW(root, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
            if (rootHandle.IsInvalid) return null;
            var finalRoot = FinalPath(rootHandle);
            if (finalRoot is null || (expectedRoot is not null && !string.Equals(finalRoot, expectedRoot, StringComparison.OrdinalIgnoreCase))) return null;
            var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            var finalFile = FinalPath(stream.SafeFileHandle);
            if (finalFile is not null && finalFile.StartsWith(Path.TrimEndingDirectorySeparator(finalRoot) + "\\", StringComparison.OrdinalIgnoreCase))
                return stream;
            stream.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
    private static void Send(HttpListenerContext context, int status, string message, bool html = false)
    {
        var bytes = Encoding.UTF8.GetBytes(html ? message : WebUtility.HtmlEncode(message));
        context.Response.StatusCode = status;
        context.Response.ContentType = html ? "text/html; charset=utf-8" : "text/plain; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        context.Response.OutputStream.Write(bytes);
    }
}
