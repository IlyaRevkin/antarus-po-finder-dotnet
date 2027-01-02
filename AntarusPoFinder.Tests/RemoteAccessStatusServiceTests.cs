using System.Text.Json;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Core.Services.RemoteAssist;

namespace AntarusPoFinder.Tests;

/// <summary>На машине разработчика RustDesk может быть установлен по-настоящему, поэтому поиск
/// файла здесь подменён: иначе проверки зелены или красны в зависимости от чужого компьютера.</summary>
public sealed class RemoteAccessStatusServiceTests : IDisposable
{
    private readonly Func<string, bool>? _previousProbe = RustDeskService.FileExistsOverride;

    public RemoteAccessStatusServiceTests() => RustDeskService.FileExistsOverride = _ => false;

    public void Dispose() => RustDeskService.FileExistsOverride = _previousProbe;

    private static JsonElement Ask(RemoteAccessStatusService service, string method)
    {
        var answer = service.Handle($$"""{"requestId":"r","schemaVersion":1,"method":"{{method}}"}""");
        return JsonDocument.Parse(answer).RootElement.Clone();
    }

    [Fact]
    public void Приветствие_называет_службу_и_её_методы()
    {
        var result = Ask(new RemoteAccessStatusService(), "service.hello").GetProperty("result");

        Assert.Equal("finder.remote", result.GetProperty("serviceId").GetString());
        var methods = result.GetProperty("methods").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Equal(new[] { "service.hello", "remote.status" }, methods);
    }

    [Fact]
    public void Приветствие_не_обещает_подключения()
    {
        // Сеанс удалённой помощи начинается с согласия человека за тем компьютером. Строка из
        // чужого процесса согласием не является, поэтому такого метода нет вовсе.
        var methods = Ask(new RemoteAccessStatusService(), "service.hello")
            .GetProperty("result").GetProperty("methods").EnumerateArray()
            .Select(x => x.GetString() ?? "").ToArray();

        Assert.DoesNotContain(methods, m => m.Contains("connect") || m.Contains("session") || m.Contains("start"));
    }

    [Fact]
    public void Ненайденный_клиент_это_честный_ответ()
    {
        var result = Ask(new RemoteAccessStatusService(() => @"Z:\нет\такого\RustDesk.exe"), "remote.status")
            .GetProperty("result");

        Assert.False(result.GetProperty("installed").GetBoolean());
        Assert.Equal("", result.GetProperty("version").GetString());
    }

    [Fact]
    public void Пустые_реквизиты_означают_работу_по_текущим_настройкам_клиента()
    {
        var service = new RemoteAccessStatusService(
            () => @"Z:\нет\такого\RustDesk.exe",
            () => new RemoteAccessSettings("", "", ""));

        var result = Ask(service, "remote.status").GetProperty("result");

        Assert.Equal("use_existing", result.GetProperty("settings").GetString());
    }

    [Fact]
    public void Половина_реквизитов_это_незаконченная_настройка()
    {
        var service = new RemoteAccessStatusService(
            () => @"Z:\нет\такого\RustDesk.exe",
            () => new RemoteAccessSettings("сервер", "", ""));

        var result = Ask(service, "remote.status").GetProperty("result");

        Assert.Equal("incomplete", result.GetProperty("settings").GetString());
    }

    [Fact]
    public void Заполненные_реквизиты_не_попадают_в_ответ()
    {
        var service = new RemoteAccessStatusService(
            () => @"Z:\нет\такого\RustDesk.exe",
            () => new RemoteAccessSettings("сервер-встреч", "сервер-передачи", "enc:СЕКРЕТНЫЙ-КЛЮЧ"));

        var answer = service.Handle("""{"requestId":"r","schemaVersion":1,"method":"remote.status"}""");

        Assert.Contains("\"settings\":\"configured\"", answer);
        Assert.DoesNotContain("СЕКРЕТНЫЙ", answer);
        Assert.DoesNotContain("сервер-встреч", answer);
        Assert.DoesNotContain("сервер-передачи", answer);
    }

    [Fact]
    public void Идентификатор_машины_наружу_не_уходит()
    {
        // Идентификатор RustDesk — это адрес, по которому к человеку стучатся.
        var answer = new RemoteAccessStatusService().Handle(
            """{"requestId":"r","schemaVersion":1,"method":"remote.status"}""");

        Assert.DoesNotContain("\"id\"", answer);
        Assert.DoesNotContain("localId", answer);
    }

    [Fact]
    public void Незнакомый_метод_отклоняется()
    {
        var error = Ask(new RemoteAccessStatusService(), "remote.connect").GetProperty("error");

        Assert.Equal("unknown_method", error.GetProperty("code").GetString());
    }

    [Fact]
    public void Без_базы_реквизитов_нет()
        => Assert.Null(RemoteAccessSettings.Read(Path.Combine(Path.GetTempPath(), "нет-" + Guid.NewGuid().ToString("N") + ".db")));

    [Fact]
    public void EveryLaunchRequiresLocalConfirmation()
    {
        RustDeskService.FileExistsOverride = _ => true;
        var decisions = new Queue<bool>(new[] { false, true, false });
        var launches = new List<string>();
        var service = new RemoteAccessStatusService(() => "RustDesk.exe",
            () => new RemoteAccessSettings("test-host", "test-relay", "test-key"))
        {
            ConfirmHelp = decisions.Dequeue,
            LaunchClient = launches.Add
        };

        var forged = service.Handle("""{"requestId":"r","schemaVersion":1,"method":"remote.requestHelp","params":{"consent":true}}""");
        Assert.Contains("\"error\"", forged);
        Assert.Equal(3, decisions.Count);
        JsonElement Request() => Ask(service, "remote.requestHelp").GetProperty("result");
        Assert.False(Request().GetProperty("started").GetBoolean());
        Assert.Empty(launches);
        Assert.True(Request().GetProperty("started").GetBoolean());
        Assert.False(Request().GetProperty("started").GetBoolean());
        Assert.Equal("RustDesk.exe", Assert.Single(launches));
    }
}
