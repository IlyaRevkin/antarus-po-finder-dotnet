using System.Net;
using System.Net.Http;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Services;
using System.Collections.Concurrent;
using System.Reflection;
using Xunit;

namespace AntarusPoFinder.Tests;

public class MobileAccessAuthenticationTests
{
    private static X509Certificate2 Certificate(bool includeIp = true)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=finder-test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        if (includeIp) san.AddIpAddress(IPAddress.Loopback); else san.AddDnsName("finder-test");
        req.CertificateExtensions.Add(san.Build());
        using var created = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        return new X509Certificate2(created.Export(X509ContentType.Pfx), "", X509KeyStorageFlags.UserKeySet);
    }

    [Fact]
    public void OnlyAdministratorsMayChangeSecuritySettings()
    {
        Assert.True(MobileAccessView.MayManageSecurity("administrator"));
        Assert.True(MobileAccessView.MayManageSecurity("superadmin"));
        Assert.False(MobileAccessView.MayManageSecurity("programmer"));
        Assert.False(MobileAccessView.MayManageSecurity("naladchik"));
        Assert.False(MobileAccessView.MayManageSecurity(null));
    }

    [Fact]
    public void ExpiredSessionsAndInactiveIpsArePrunedWithoutRemovingActiveEntries()
    {
        using var cert = Certificate();
        var auth = new MobileAccessAuthentication(cert, "127.0.0.1", "Elita", (_, _, _) => true);
        var sessions = (ConcurrentDictionary<string, (string User, DateTime Expires)>)typeof(MobileAccessAuthentication).GetField("_sessions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(auth)!;
        var attempts = (ConcurrentDictionary<string, Queue<DateTime>>)typeof(MobileAccessAuthentication).GetField("_attempts", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(auth)!;
        var now = DateTime.UtcNow;
        sessions["old"] = ("old", now.AddMinutes(-1)); sessions["live"] = ("live", now.AddMinutes(1));
        attempts["old"] = new Queue<DateTime>(new[] { now.AddMinutes(-2) }); attempts["live"] = new Queue<DateTime>(new[] { now });
        auth.TrimExpired(now);
        Assert.False(sessions.ContainsKey("old")); Assert.True(sessions.ContainsKey("live"));
        Assert.False(attempts.ContainsKey("old")); Assert.True(attempts.ContainsKey("live"));
    }

    [Fact]
    public void MissingIpOrDomain_FailsClosed()
    {
        using var cert = Certificate(false);
        Assert.Throws<ArgumentException>(() => new MobileAccessAuthentication(cert, "127.0.0.1", "Elita", (_, _, _) => true));
        using var valid = Certificate();
        Assert.Throws<ArgumentException>(() => new MobileAccessAuthentication(valid, "127.0.0.1", "", (_, _, _) => true));
    }

    [Fact]
    public async Task Tls_GatesEveryRoute_AndRecordsAuthenticatedBugIdentity()
    {
        using var cert = Certificate();
        var auth = new MobileAccessAuthentication(cert, "127.0.0.1", "Elita", (domain, user, pass) => domain == "Elita" && user == "tester" && pass == "ok");
        string? who = null;
        var fixture = Path.GetTempFileName();
        File.WriteAllText(fixture, "schematic-fixture");
        try
        {
        using var server = new MobileAccessServer(0, "tok", (path, query) => new MobileSite.Page(200, "secret:" + path),
            authentication: auth, submitAuthenticatedBug: (body, user) => { who = user; return (new MobileSite.Page(200, "ok"), true); },
            schematicFile: id => id == "fixture" ? (File.OpenRead(fixture), "fixture.pdf") : null);
        using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator, AllowAutoRedirect = false, CookieContainer = new CookieContainer() };
        using var http = new HttpClient(handler);
        var baseUrl = $"https://127.0.0.1:{server.Port}";
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(baseUrl + "/tok/s")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(baseUrl + "/tok/v/1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(baseUrl + "/tok/s/file/fixture")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync(baseUrl + "/tok/bug", new StringContent("v=1"))).StatusCode);
        var badOrigin = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/tok/login") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["user"] = "Elita\\tester", ["password"] = "ok" }) };
        badOrigin.Headers.Add("Origin", "https://attacker.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(badOrigin)).StatusCode);
        var login = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/tok/login") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["user"] = "Elita\\tester", ["password"] = "ok" }) };
        login.Headers.Add("Origin", baseUrl);
        Assert.Equal(HttpStatusCode.SeeOther, (await http.SendAsync(login)).StatusCode);
        var page = await http.GetStringAsync(baseUrl + "/tok/s");
        Assert.Contains("secret:s", page);
        Assert.Contains("/tok/logout", page);
        Assert.Equal("schematic-fixture", await http.GetStringAsync(baseUrl + "/tok/s/file/fixture"));
        var post = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/tok/bug") { Content = new StringContent("v=1&text=problem") };
        post.Headers.Add("Origin", baseUrl);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(post)).StatusCode);
        Assert.Equal("Elita\\tester", who);
        var logout = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/tok/logout");
        logout.Headers.Add("Origin", baseUrl);
        Assert.Equal(HttpStatusCode.SeeOther, (await http.SendAsync(logout)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(baseUrl + "/tok/s")).StatusCode);
        }
        finally { File.Delete(fixture); }
    }
}
