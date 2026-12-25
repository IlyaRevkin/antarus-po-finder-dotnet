using System.Text.Json;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

public class StorageStatusServiceTests
{
    private static S3Settings Full => new(
        Endpoint: "https://хранилище.example",
        Bucket: "ведро",
        Region: "ru-1",
        Prefix: "",
        AccessKey: "КЛЮЧ-ДОСТУПА",
        SecretKey: "СЕКРЕТ-КОТОРЫЙ-НЕЛЬЗЯ-ПОКАЗЫВАТЬ",
        WebUrl: "https://сайт.example",
        Enabled: true);

    private static JsonElement Ask(StorageStatusService service, string method)
    {
        var answer = service.Handle($$"""{"requestId":"r","schemaVersion":1,"method":"{{method}}"}""");
        return JsonDocument.Parse(answer).RootElement.Clone();
    }

    [Fact]
    public void Приветствие_называет_службу_и_её_методы()
    {
        var result = Ask(new StorageStatusService(() => StorageFacts.From(Full)), "service.hello").GetProperty("result");

        Assert.Equal("finder.storage", result.GetProperty("serviceId").GetString());
        var methods = result.GetProperty("methods").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Contains("storage.status", methods);
        Assert.DoesNotContain(methods, m => m is not null && (m.Contains("publish") || m.Contains("upload")));
    }

    [Fact]
    public void Настроенное_хранилище_готово()
    {
        var result = Ask(new StorageStatusService(() => StorageFacts.From(Full)), "storage.status").GetProperty("result");

        Assert.True(result.GetProperty("canPublish").GetBoolean());
        Assert.Equal("ready", result.GetProperty("reason").GetString());
    }

    [Fact]
    public void Без_ключей_это_штатное_состояние_а_не_ошибка()
    {
        var settings = Full with { AccessKey = "", SecretKey = "" };

        var result = Ask(new StorageStatusService(() => StorageFacts.From(settings)), "storage.status").GetProperty("result");

        Assert.False(result.GetProperty("canPublish").GetBoolean());
        Assert.True(result.GetProperty("hasAddress").GetBoolean());
        Assert.False(result.GetProperty("hasCredentials").GetBoolean());
        Assert.Equal("no_credentials", result.GetProperty("reason").GetString());
    }

    [Fact]
    public void Выключенная_выкладка_отличается_от_незаполненных_реквизитов()
    {
        var result = Ask(new StorageStatusService(() => StorageFacts.From(Full with { Enabled = false })), "storage.status")
            .GetProperty("result");

        Assert.Equal("disabled", result.GetProperty("reason").GetString());
        Assert.True(result.GetProperty("hasCredentials").GetBoolean());
    }

    [Fact]
    public void Нет_настроек_вовсе_тоже_ответ()
    {
        var result = Ask(new StorageStatusService(() => null), "storage.status").GetProperty("result");

        Assert.Equal("no_settings", result.GetProperty("reason").GetString());
        Assert.False(result.GetProperty("canPublish").GetBoolean());
    }

    [Fact]
    public void Ответ_не_содержит_ни_реквизитов_ни_адресов()
    {
        // Ради этого правила служба и написана отдельно: ответ целиком попадает в журнал обмена.
        var answer = new StorageStatusService(() => StorageFacts.From(Full)).Handle(
            """{"requestId":"r","schemaVersion":1,"method":"storage.status"}""");

        Assert.DoesNotContain("СЕКРЕТ", answer);
        Assert.DoesNotContain("КЛЮЧ-ДОСТУПА", answer);
        Assert.DoesNotContain("ведро", answer);
        Assert.DoesNotContain("example", answer);
        Assert.DoesNotContain("ru-1", answer);
    }

    [Fact]
    public void Незнакомый_метод_отклоняется()
    {
        var error = Ask(new StorageStatusService(() => StorageFacts.From(Full)), "storage.publish").GetProperty("error");

        Assert.Equal("unknown_method", error.GetProperty("code").GetString());
    }

    [Fact]
    public void Фактов_нет_когда_базы_нет()
        => Assert.Null(StorageFacts.Read(Path.Combine(Path.GetTempPath(), "нет-такой-базы-" + Guid.NewGuid().ToString("N") + ".db")));

    [Fact]
    public void Чтение_из_базы_не_переносит_схему_вперёд()
    {
        // Ради этого StorageFacts.Read и написан своим соединением: обычное открытие базы
        // мигрирует её, а служба обязана оставить базу установленного рядом Финдера как была.
        var file = Path.Combine(Path.GetTempPath(), "storage-facts-" + Guid.NewGuid().ToString("N")[..8] + ".db");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + file))
        {
            connection.Open();
            using var create = connection.CreateCommand();
            create.CommandText = """
                CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT);
                INSERT INTO settings VALUES ('s3_endpoint','https://где-то'),('s3_bucket','ведро'),
                    ('s3_access_key','ключ'),('s3_secret_key','enc:секрет'),('s3_publish','true');
                """;
            create.ExecuteNonQuery();
        }
        var before = new FileInfo(file).Length;

        var facts = StorageFacts.Read(file);

        Assert.NotNull(facts);
        Assert.True(facts!.CanPublish);
        Assert.True(facts.HasCredentials);
        Assert.Equal(before, new FileInfo(file).Length);

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(file);
    }

    [Fact]
    public void Пустой_секрет_в_базе_это_отсутствие_ключей()
    {
        var file = Path.Combine(Path.GetTempPath(), "storage-facts-" + Guid.NewGuid().ToString("N")[..8] + ".db");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + file))
        {
            connection.Open();
            using var create = connection.CreateCommand();
            create.CommandText = """
                CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT);
                INSERT INTO settings VALUES ('s3_endpoint','https://где-то'),('s3_bucket','ведро'),
                    ('s3_access_key',''),('s3_secret_key',''),('s3_publish','true');
                """;
            create.ExecuteNonQuery();
        }

        var facts = StorageFacts.Read(file);

        Assert.False(facts!.HasCredentials);
        Assert.False(facts.CanPublish);

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(file);
    }
}
