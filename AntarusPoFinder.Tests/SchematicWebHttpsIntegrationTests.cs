using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AntarusPoFinder.App.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

public class SchematicWebHttpsIntegrationTests
{
    private static int Port() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    [Fact(Skip = "HTTP.sys недоступен в текущей песочнице Windows; выполнить на машине с рабочим HTTP.sys.")]
    public async Task HttpsLoginSearchDownloadAndLogoutRequireSession()
    {
        var root = Path.Combine(Path.GetTempPath(), "schematic-https-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var document = Path.Combine(root, "Щит 42.pdf"); File.WriteAllText(document, "TEST-SCHEMATIC");
        File.WriteAllText(Path.Combine(root, "Щит 77.dwg"), "TEST-DWG");
        var backendPort = Port(); var proxyPort = Port();
        try
        {
            using var server = new SchematicWebServer("127.0.0.1", backendPort, root,
                new[] { @"ELITA\designer" }, true,
                (domain, user, pass) => domain == "ELITA" && user == "designer" && pass == "test-password");
            using var proxy = new TlsTestProxy(proxyPort, backendPort);
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer(),
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
            using var client = new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{proxyPort}") };
            var anonymous = await client.GetAsync("/schematics/?q=42");
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.DoesNotContain("TEST-SCHEMATIC", await anonymous.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/schematics/file/123" )).StatusCode);
            var wrong = await client.PostAsync("/schematics/login", new FormUrlEncodedContent(new Dictionary<string,string> {
                ["user"] = @"ELITA\designer", ["password"] = "wrong" }));
            Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
            var login = await client.PostAsync("/schematics/login", new FormUrlEncodedContent(new Dictionary<string,string> {
                ["user"] = @"ELITA\designer", ["password"] = "test-password" }));
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            var search = await client.GetAsync("/schematics/?q=42");
            Assert.Equal(HttpStatusCode.OK, search.StatusCode);
            var html = await search.Content.ReadAsStringAsync();
            var match = System.Text.RegularExpressions.Regex.Match(html, "/schematics/file/[a-f0-9]{32}");
            Assert.True(match.Success);
            var pdf = await client.GetAsync(match.Value);
            Assert.Equal("TEST-SCHEMATIC", await pdf.Content.ReadAsStringAsync());
            Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
            Assert.Equal("inline", pdf.Content.Headers.ContentDisposition?.DispositionType);
            var cad = await client.GetStringAsync("/schematics/?q=77");
            var cadMatch = System.Text.RegularExpressions.Regex.Match(cad, "/schematics/file/[a-f0-9]{32}");
            Assert.True(cadMatch.Success);
            var dwg = await client.GetAsync(cadMatch.Value);
            Assert.Equal("TEST-DWG", await dwg.Content.ReadAsStringAsync());
            Assert.Equal("application/octet-stream", dwg.Content.Headers.ContentType?.MediaType);
            Assert.Equal("attachment", dwg.Content.Headers.ContentDisposition?.DispositionType);
            var logout = await client.PostAsync("/schematics/logout", new ByteArrayContent(Array.Empty<byte>()));
            Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(match.Value)).StatusCode);
        }
        finally { Directory.Delete(root, true); }
    }

    // Loopback TLS proxy provides a real TLS connection without a machine-wide HTTP.sys certificate binding.
    private sealed class TlsTestProxy : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2 _cert;
        private readonly CancellationTokenSource _stop = new();
        private readonly HttpClient _backend;
        public TlsTestProxy(int port, int backendPort)
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            _cert = new X509Certificate2(generated.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.UserKeySet);
            _backend = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
                { BaseAddress = new Uri($"http://127.0.0.1:{backendPort}") };
            _listener = new TcpListener(IPAddress.Loopback, port); _listener.Start();
            _ = Task.Run(Run);
        }
        private async Task Run()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { return; }
                _ = Task.Run(() => Forward(client));
            }
        }
        private async Task Forward(TcpClient client)
        {
            using (client)
            using (var ssl = new SslStream(client.GetStream()))
            {
                await ssl.AuthenticateAsServerAsync(_cert, false, SslProtocols.Tls12 | SslProtocols.Tls13, false);
                var header = new List<byte>(); var one = new byte[1];
                while (header.Count < 16384)
                {
                    if (await ssl.ReadAsync(one) == 0) return;
                    header.Add(one[0]);
                    if (header.Count >= 4 && header[^4] == 13 && header[^3] == 10 && header[^2] == 13 && header[^1] == 10) break;
                }
                var lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                var parts = lines[0].Split(' ');
                using var msg = new HttpRequestMessage(new HttpMethod(parts[0]), parts[1]);
                int length = 0;
                foreach (var line in lines.Skip(1))
                {
                    int colon = line.IndexOf(':'); if (colon < 0) continue;
                    var key = line[..colon]; var value = line[(colon + 1)..].Trim();
                    if (key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) int.TryParse(value, out length);
                    if (key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)) msg.Headers.TryAddWithoutValidation(key, value);
                }
                if (length > 0) { var bytes = new byte[length]; await ssl.ReadExactlyAsync(bytes); msg.Content = new ByteArrayContent(bytes); }
                else if (parts[0] == "POST") msg.Content = new ByteArrayContent(Array.Empty<byte>());
                using var response = await _backend.SendAsync(msg);
                var payload = await response.Content.ReadAsByteArrayAsync();
                var result = new StringBuilder($"HTTP/1.1 {(int)response.StatusCode} {response.ReasonPhrase}\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n");
                foreach (var h in response.Headers)
                    if (h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) || h.Key.Equals("Location", StringComparison.OrdinalIgnoreCase))
                        foreach (var value in h.Value) result.Append(h.Key).Append(": ").Append(value).Append("\r\n");
                foreach (var h in response.Content.Headers)
                    if (h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) || h.Key.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase))
                        foreach (var value in h.Value) result.Append(h.Key).Append(": ").Append(value).Append("\r\n");
                result.Append("\r\n"); await ssl.WriteAsync(Encoding.ASCII.GetBytes(result.ToString())); await ssl.WriteAsync(payload); await ssl.FlushAsync();
            }
        }
        public void Dispose() { _stop.Cancel(); _listener.Stop(); _backend.Dispose(); _cert.Dispose(); }
    }
}
