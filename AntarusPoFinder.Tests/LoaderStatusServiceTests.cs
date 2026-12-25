using System.Text.Json;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

public class LoaderStatusServiceTests
{
    private static JsonElement Ask(LoaderStatusService service, string method, string extra = "")
    {
        var answer = service.Handle($$"""{"requestId":"r","schemaVersion":1,"method":"{{method}}"{{extra}}}""");
        var doc = JsonDocument.Parse(answer);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void Приветствие_называет_службу_и_её_методы()
    {
        var result = Ask(new LoaderStatusService(), "service.hello").GetProperty("result");

        Assert.Equal("finder.loader", result.GetProperty("serviceId").GetString());
        var methods = result.GetProperty("methods").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Contains("loader.status", methods);
        Assert.DoesNotContain(methods, m => m is not null && m.Contains("deploy"));
    }

    [Fact]
    public void Ненайденный_Лоадер_это_честный_ответ_а_не_ошибка()
    {
        // Лоадера нет — служба всё равно отвечает и говорит, сколько мест проверила. Отказ здесь
        // был бы неверен: рама должна показать «Лоадер не установлен», а не «служба сломалась».
        var result = Ask(new LoaderStatusService(() => @"Z:\нет\такого\SegneticsLoader.Automation.exe"), "loader.status")
            .GetProperty("result");

        Assert.False(result.GetProperty("installed").GetBoolean());
        Assert.Equal("none", result.GetProperty("source").GetString());
        Assert.True(result.GetProperty("placesTried").GetInt32() > 0);
    }

    [Fact]
    public void Найденный_Лоадер_описан_видом_места_а_не_путём()
    {
        var folder = Path.Combine(Path.GetTempPath(), "loader-host-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var exe = Path.Combine(folder, "SegneticsLoader.Automation.exe");
        File.WriteAllText(exe, "не настоящий, но существующий");

        var answer = new LoaderStatusService(() => exe).Handle(
            """{"requestId":"r","schemaVersion":1,"method":"loader.status"}""");

        Assert.Contains("\"installed\":true", answer);
        // Самое важное: путь наружу не уходит ни целиком, ни кусками.
        Assert.DoesNotContain(folder, answer);
        Assert.DoesNotContain("SegneticsLoader", answer);
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void Заливка_через_службу_не_предусмотрена()
    {
        // Пока замок от двух одновременных загрузок живёт внутри одного процесса, команда из рамы
        // молча сняла бы эту гарантию: Loader один на машину, второй перехватит тот же порт.
        var answer = new LoaderStatusService().Handle(
            """{"requestId":"r","schemaVersion":1,"method":"loader.deploy"}""");

        Assert.Contains("unknown_method", answer);
    }

    [Fact]
    public void Запрос_с_путём_отвергается()
    {
        var answer = new LoaderStatusService().Handle(
            """{"requestId":"r","schemaVersion":1,"method":"loader.status","params":{"path":"C:\\"}}""");

        Assert.Contains("path_rejected", answer);
    }
}
