using System.Text.Json;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

/// <summary>Общее приветствие платформы: его обязана понимать каждая служба.</summary>
public class CatalogHelloTests
{
    /// <summary>Служба, у которой и база, и файлы заведомо недоступны: приветствие обязано
    /// ответить и в таком состоянии.</summary>
    private static CatalogService Service()
        => new(() => throw new InvalidOperationException("приветствие не должно трогать базу"),
               new CatalogFiles(@"Z:\нет такой папки", @"Z:\нет такой папки"));

    [Fact]
    public void Приветствие_называет_службу_версию_договора_и_методы()
    {
        var answer = Service().Handle("""{"requestId":"r1","schemaVersion":1,"method":"service.hello"}""");

        using var doc = JsonDocument.Parse(answer);
        var result = doc.RootElement.GetProperty("result");
        Assert.Equal("finder.catalog", result.GetProperty("serviceId").GetString());
        Assert.Equal(1, result.GetProperty("schemaVersion").GetInt32());
        var methods = result.GetProperty("methods").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Contains("service.hello", methods);
        Assert.Contains("catalog.list", methods);
    }

    [Fact]
    public void Приветствие_не_открывает_ни_базу_ни_файлы()
    {
        // Рама спрашивает «кто ты» у каждой службы при каждом запуске. Если бы приветствие
        // открывало базу, запуск платформы на машине без базы падал бы на ровном месте, а служба
        // без файлов считалась бы сломанной, хотя говорить она готова.
        var answer = Service().Handle("""{"requestId":"r2","schemaVersion":1,"method":"service.hello"}""");

        Assert.DoesNotContain("internal_error", answer);
        Assert.Contains("finder.catalog", answer);
    }

    [Fact]
    public void Приветствие_с_лишним_полем_отвергается()
    {
        var answer = Service().Handle("""{"requestId":"r3","schemaVersion":1,"method":"service.hello","params":{"limit":1}}""");

        Assert.Contains("bad_request", answer);
    }

    [Fact]
    public void Приветствие_с_путём_отвергается_отдельным_кодом()
    {
        // Путь в запросе — не просто лишнее поле: так служба превратилась бы в «прочитай мне вот
        // этот файл». Поэтому у него свой код, и он должен срабатывать и на приветствии тоже.
        var answer = Service().Handle("""{"requestId":"r4","schemaVersion":1,"method":"service.hello","params":{"path":"C:\\"}}""");

        Assert.Contains("path_rejected", answer);
    }
}
