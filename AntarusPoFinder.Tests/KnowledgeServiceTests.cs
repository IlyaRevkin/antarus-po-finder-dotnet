using System;
using System.IO;
using System.Text.Json;
using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>
/// База знаний наружу. Главное, что здесь проверяется, — ПУТЕЙ В ОТВЕТАХ НЕТ: ответ службы целиком
/// попадает в журнал обмена, и раскладка общего диска предприятия там никому не нужна.
/// </summary>
public sealed class KnowledgeServiceTests : IDisposable
{
    private readonly string _folder;

    public KnowledgeServiceTests()
    {
        _folder = Path.Combine(Path.GetTempPath(), "kb-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(_folder, "Прошивки"));
        File.WriteAllText(Path.Combine(_folder, "Авария.md"), "# Авария насоса\n\nСмотри журнал.\n");
        File.WriteAllText(Path.Combine(_folder, "Прошивки", "10 Где брать.md"),
            "# Где брать прошивки\n\nНа общем диске.\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    private KnowledgeService Service(string? folder = null) => new(() => folder ?? _folder);

    private static JsonElement Result(string answer)
    {
        var document = JsonDocument.Parse(answer);
        Assert.False(document.RootElement.TryGetProperty("error", out _),
            "Ожидали результат, а служба ответила отказом: " + answer);
        return document.RootElement.GetProperty("result").Clone();
    }

    private static (string Code, string Message) Error(string answer)
    {
        using var document = JsonDocument.Parse(answer);
        var error = document.RootElement.GetProperty("error");
        return (error.GetProperty("code").GetString()!, error.GetProperty("message").GetString()!);
    }

    private static string Ask(KnowledgeService service, string method, string? parameters = null)
        => service.Handle($$"""{"requestId":"t","schemaVersion":1,"method":"{{method}}"{{(parameters is null ? "" : ",\"params\":" + parameters)}}}""");

    [Fact]
    public void Служба_представляется_своим_именем()
    {
        var result = Result(Ask(Service(), "service.hello"));

        Assert.Equal("finder.knowledge", result.GetProperty("serviceId").GetString());
        Assert.Equal(1, result.GetProperty("schemaVersion").GetInt32());
    }

    [Fact]
    public void Список_отдаёт_статьи_и_разделы()
    {
        var result = Result(Ask(Service(), "knowledge.list"));

        Assert.Equal(2, result.GetProperty("total").GetInt32());
        var sections = result.GetProperty("sections").EnumerateArray().Select(s => s.GetString()).ToList();
        Assert.Contains("Прошивки", sections);
    }

    [Fact]
    public void В_ответе_нет_ни_одного_пути()
    {
        var answer = Ask(Service(), "knowledge.list");

        Assert.DoesNotContain(_folder, answer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".md", answer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\", answer, StringComparison.Ordinal);
    }

    [Fact]
    public void Заголовок_из_файла_важнее_имени_файла()
    {
        var result = Result(Ask(Service(), "knowledge.list"));
        var titles = result.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("title").GetString()).ToList();

        Assert.Contains("Авария насоса", titles);
        Assert.DoesNotContain("Авария", titles);
    }

    [Fact]
    public void Статья_читается_по_прозвищу()
    {
        var service = Service();
        var list = Result(Ask(service, "knowledge.list"));
        var id = list.GetProperty("items")[0].GetProperty("articleId").GetString();

        var read = Result(Ask(service, "knowledge.read", $$"""{"articleId":"{{id}}"}"""));

        Assert.Contains("Смотри журнал", read.GetProperty("text").GetString());
        Assert.False(read.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void Прозвище_одинаково_в_разных_запусках()
    {
        var first = Result(Ask(Service(), "knowledge.list")).GetProperty("items")[0]
            .GetProperty("articleId").GetString();
        var second = Result(Ask(Service(), "knowledge.list")).GetProperty("items")[0]
            .GetProperty("articleId").GetString();

        // Служба живёт один обмен и ничего не помнит — прозвище обязано считаться заново так же.
        Assert.Equal(first, second);
    }

    [Fact]
    public void Прозвище_не_зависит_от_буквы_диска()
    {
        // Тот же относительный путь под другим корнем — то же прозвище: у коллеги общий диск
        // подключён другой буквой, а ссылка на статью обязана работать.
        Assert.Equal(
            KnowledgeService.ArticleId(@"Y:\Конфиг\База знаний", @"Y:\Конфиг\База знаний\Прошивки\10 Где брать.md"),
            KnowledgeService.ArticleId(@"Z:\Общее\База знаний", @"Z:\Общее\База знаний\Прошивки\10 Где брать.md"));
    }

    [Fact]
    public void Чужое_прозвище_это_не_найдено()
    {
        var error = Error(Ask(Service(), "knowledge.read", """{"articleId":"0123456789abcdef"}"""));

        Assert.Equal("not_found", error.Code);
    }

    [Fact]
    public void Чтение_без_прозвища_это_плохой_запрос()
    {
        var error = Error(Ask(Service(), "knowledge.read"));

        Assert.Equal("bad_request", error.Code);
    }

    [Fact]
    public void Поиск_идёт_и_по_тексту()
    {
        var result = Result(Ask(Service(), "knowledge.search", """{"query":"журнал"}"""));

        Assert.Equal(1, result.GetProperty("total").GetInt32());
        Assert.Equal("Авария насоса",
            result.GetProperty("items")[0].GetProperty("title").GetString());
    }

    [Fact]
    public void Поиск_не_различает_регистр()
    {
        Assert.Equal(1, Result(Ask(Service(), "knowledge.search", """{"query":"ЖУРНАЛ"}"""))
            .GetProperty("total").GetInt32());
    }

    [Fact]
    public void Отбор_по_разделу_работает()
    {
        var result = Result(Ask(Service(), "knowledge.list", """{"section":"Прошивки"}"""));

        Assert.Equal(1, result.GetProperty("total").GetInt32());
        Assert.Equal("Где брать прошивки",
            result.GetProperty("items")[0].GetProperty("title").GetString());
    }

    [Fact]
    public void Ненастроенная_папка_это_понятный_отказ_а_не_пустота()
    {
        // Пустая вики и недоступный общий диск выглядят одинаково, а чинятся по-разному.
        var error = Error(Ask(new KnowledgeService(() => null), "knowledge.list"));

        Assert.Equal("not_found", error.Code);
        Assert.Contains("базы знаний", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Недоступная_папка_это_пустой_список_а_не_падение()
    {
        var missing = Path.Combine(_folder, "нет-такой-папки");
        var result = Result(Ask(Service(missing), "knowledge.list"));

        Assert.Equal(0, result.GetProperty("total").GetInt32());
    }

    [Fact]
    public void Запись_служба_не_умеет()
    {
        var error = Error(Ask(Service(), "knowledge.save", """{"articleId":"x","text":"привет"}"""));

        Assert.Equal("unknown_method", error.Code);
    }

    [Fact]
    public void Путь_в_параметрах_отклоняется()
    {
        // Общее правило договора: путей в запросах нет ВООБЩЕ.
        var error = Error(Ask(Service(), "knowledge.list", """{"folder":"C:\\Windows"}"""));

        // Код у отказа свой, более точный, чем общий «плохой запрос»: по нему видно, что отклонили
        // именно путь, а не опечатку в имени параметра.
        Assert.Equal("path_rejected", error.Code);
    }

    [Fact]
    public void Неизвестный_параметр_отклоняется()
    {
        var error = Error(Ask(Service(), "knowledge.list", """{"цвет":"красный"}"""));

        Assert.Equal("bad_request", error.Code);
    }

    [Fact]
    public void Длинная_статья_обрезается_и_говорит_об_этом()
    {
        File.WriteAllText(Path.Combine(_folder, "Длинная.md"), new string('я', 250_000));
        var service = Service();
        var list = Result(Ask(service, "knowledge.list"));
        var id = list.GetProperty("items").EnumerateArray()
            .First(i => i.GetProperty("title").GetString() == "Длинная")
            .GetProperty("articleId").GetString();

        var read = Result(Ask(service, "knowledge.read", $$"""{"articleId":"{{id}}"}"""));

        Assert.True(read.GetProperty("truncated").GetBoolean());
        Assert.Equal(200_000, read.GetProperty("text").GetString()!.Length);
    }
}
