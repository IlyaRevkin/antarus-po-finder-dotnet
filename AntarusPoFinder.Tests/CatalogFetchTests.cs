using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>
/// Выдача файла наружу. Это первое, что каталог делает, а не рассказывает, поэтому проверки здесь
/// прежде всего про границы: что отдаётся, что не отдаётся ни при каких условиях и почему.
/// </summary>
public sealed class CatalogFetchTests : IDisposable
{
    private readonly string _root;
    private readonly string _versionDir;

    public CatalogFetchTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "fetch-" + Guid.NewGuid().ToString("N")[..8]);
        _versionDir = Path.Combine(_root, "ПЖ", "КПЧ", "SMH4", "1.0.0001.0001");
        Directory.CreateDirectory(Path.Combine(_versionDir, "Прошивка"));
        File.WriteAllText(Path.Combine(_versionDir, "Прошивка", "firmware.psl"), "прошивка");

        // Файл ВНЕ версии — чтобы проверить, что до него не дотянуться именем.
        File.WriteAllText(Path.Combine(_root, "секрет.txt"), "это читать нельзя");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private FwVersionRecord Record() => new()
    {
        Id = 1,
        SyncId = "11111111-1111-1111-1111-111111111111",
        DiskPath = _versionDir,
        VersionRaw = "1.0.0001.0001",
        GroupName = "ПЖ",
        SubtypeName = "КПЧ",
        CtrlName = "SMH4",
        Status = "active",
        UploadDate = "2026-01-01 10:00",
    };

    private CatalogService Service() =>
        new(() => new[] { Record() }, new CatalogFiles(_root, _root));

    private static JsonElement Ask(CatalogService service, string method, string parameters)
    {
        var line = $$"""{"schemaVersion":1,"requestId":"t","method":"{{method}}","params":{{parameters}}}""";
        return JsonDocument.Parse(service.Handle(line)).RootElement.Clone();
    }

    private static string Error(JsonElement response)
        => response.GetProperty("error").GetProperty("code").GetString()!;

    private const string Id = "11111111-1111-1111-1111-111111111111";

    [Fact]
    public void Файл_версии_выдаётся_целиком()
    {
        var response = Ask(Service(), "catalog.fetch",
            $$"""{"firmwareId":"{{Id}}","role":"psl","name":"firmware.psl"}""");

        var result = response.GetProperty("result");
        var content = Convert.FromBase64String(result.GetProperty("content").GetString()!);

        Assert.Equal("прошивка", Encoding.UTF8.GetString(content));
        Assert.Equal(content.LongLength, result.GetProperty("bytes").GetInt64());
    }

    [Fact]
    public void Хэш_относится_к_тому_что_приехало()
    {
        // Иначе получатель сверял бы свою копию с состоянием чужого диска, а не с тем, что ему
        // отправили.
        var result = Ask(Service(), "catalog.fetch",
            $$"""{"firmwareId":"{{Id}}","role":"psl","name":"firmware.psl"}""").GetProperty("result");

        var content = Convert.FromBase64String(result.GetProperty("content").GetString()!);
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant();

        Assert.Equal(sha, result.GetProperty("sha256").GetString());
    }

    [Fact]
    public void Файла_нет_в_манифесте_значит_его_не_выдадут()
    {
        var response = Ask(Service(), "catalog.fetch",
            $$"""{"firmwareId":"{{Id}}","role":"psl","name":"нет-такого.psl"}""");

        Assert.Equal("not_found", Error(response));
    }

    [Fact]
    public void Выход_за_папку_версии_невозможен()
    {
        // Главная проверка этого файла: имя приходит снаружи и НЕ является частью пути. Файл
        // существует и лежит выше по дереву — и всё равно не выдаётся.
        //
        // Рубежей два, и годится любой: общий разбор протокола отклоняет значения, похожие на
        // пути (path_rejected), а выдача ищет файл только среди перечисленных в манифесте
        // (not_found). Прибивать тест к одному коду нельзя — он проверял бы, каким именно рубежом
        // нас спасло, а спасти обязан любой.
        foreach (var name in new[]
                 {
                     @"..\..\..\..\секрет.txt",
                     "../../../../секрет.txt",
                     @"..\секрет.txt",
                     "секрет.txt",
                 })
        {
            var response = Ask(Service(), "catalog.fetch",
                $$"""{"firmwareId":"{{Id}}","role":"psl","name":"{{name.Replace("\\", "\\\\")}}"}""");

            Assert.False(response.TryGetProperty("result", out _), "выдали файл по имени «" + name + "»");
            Assert.Contains(Error(response), new[] { "not_found", "path_rejected" });
        }
    }

    [Fact]
    public void Абсолютный_путь_в_имени_тоже_не_работает()
    {
        var response = Ask(Service(), "catalog.fetch",
            $$"""{"firmwareId":"{{Id}}","role":"psl","name":"C:\\Windows\\win.ini"}""");

        Assert.False(response.TryGetProperty("result", out _));
        Assert.Contains(Error(response), new[] { "not_found", "path_rejected" });
    }

    [Fact]
    public void Чужая_роль_при_верном_имени_не_проходит()
    {
        // Один и тот же файл в «Прошивка\» и в «Инструкция\» — разные артефакты.
        var response = Ask(Service(), "catalog.fetch",
            $$"""{"firmwareId":"{{Id}}","role":"instruction","name":"firmware.psl"}""");

        Assert.Equal("not_found", Error(response));
    }

    [Fact]
    public void Слишком_большой_файл_получает_свой_код()
    {
        File.WriteAllBytes(Path.Combine(_versionDir, "Прошивка", "толстый.psl"),
            new byte[CatalogService.MaxFetchBytes + 1]);

        var response = Ask(Service(), "catalog.fetch",
            $$"""{"firmwareId":"{{Id}}","role":"psl","name":"толстый.psl"}""");

        // Отдельный код, а не «плохой запрос»: запрос правильный, повторять его в другом виде
        // бессмысленно — файл надо брать с общего диска.
        Assert.Equal("too_large", Error(response));
    }

    [Fact]
    public void Без_роли_или_имени_это_плохой_запрос()
    {
        Assert.Equal("bad_request", Error(Ask(Service(), "catalog.fetch",
            $$"""{"firmwareId":"{{Id}}","name":"firmware.psl"}""")));
        Assert.Equal("bad_request", Error(Ask(Service(), "catalog.fetch",
            $$"""{"firmwareId":"{{Id}}","role":"psl"}""")));
    }

    [Fact]
    public void Путь_в_параметрах_отклоняется_как_везде()
    {
        var response = Ask(Service(), "catalog.fetch",
            $$"""{"firmwareId":"{{Id}}","role":"psl","name":"firmware.psl","path":"C:\\"}""");

        Assert.Equal("path_rejected", Error(response));
    }

    [Fact]
    public void Чужая_прошивка_не_выдаётся()
    {
        var response = Ask(Service(), "catalog.fetch",
            """{"firmwareId":"00000000-0000-0000-0000-000000000000","role":"psl","name":"firmware.psl"}""");

        Assert.Equal("not_found", Error(response));
    }

    [Fact]
    public void В_ответе_нет_путей()
    {
        // Собирается конкатенацией, а не одним литералом: две закрывающие скобки подряд в конце
        // JSON спорят с синтаксисом интерполяции raw-строк.
        var line = """{"schemaVersion":1,"requestId":"t","method":"catalog.fetch","params":"""
                   + $$"""{"firmwareId":"{{Id}}","role":"psl","name":"firmware.psl"}"""
                   + "}";
        var answer = Service().Handle(line);

        Assert.DoesNotContain(_root, answer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_versionDir, answer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Выдача_числится_среди_умений()
    {
        var hello = JsonDocument.Parse(Service().Handle(
            """{"schemaVersion":1,"requestId":"t","method":"service.hello"}"""));
        var methods = hello.RootElement.GetProperty("result").GetProperty("methods")
            .EnumerateArray().Select(m => m.GetString()).ToList();

        Assert.Contains("catalog.fetch", methods);
    }
}
