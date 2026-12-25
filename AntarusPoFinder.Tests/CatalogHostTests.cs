using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>Консольный агент каталога (tools/CatalogHost) — то, через что «Амперус Лаб» читает
/// каталог Finder, не трогая базу напрямую.
///
/// Проверяется здесь не «работает ли выдача», а два свойства, на которых интеграция и держится:
///
/// <list type="number">
/// <item><description><b>Субъект переносим.</b> Одна и та же прошивка на двух машинах — ОДИН
/// субъект, хотя локальный <c>id</c> и путь на диске у них разные. Исполнения одной версии и копия
/// под другой подтип — субъекты РАЗНЫЕ, иначе Лаб забирала бы не ту сборку.</description></item>
/// <item><description><b>Наружу не уходит ни одного пути.</b> <c>disk_path</c> непереносим между
/// машинами (<c>Z:\Software</c> у одной, <c>\\ANT-SRV\WebDisk\Software</c> у другой) и небезопасен
/// как внешний вход. Проверка идёт по СЕРИАЛИЗОВАННОМУ ответу, а не по полям модели: уехать путь
/// может только текстом, и ловить его надо там же.</description></item>
/// </list>
///
/// Плюс политика «непонятое — не успех»: битый JSON, чужая схема, незнакомый метод и поле с путём
/// обязаны давать ошибку с КОДОМ, а не частичный ответ и не молчание.</summary>
public class CatalogHostTests
{
    // ── Заготовки ───────────────────────────────────────────────────────────────────────────────

    private static FwVersionRecord Version(string syncId, string execution = "", string copyOf = "",
        int id = 1, string diskPath = @"Z:\Software\ПО\НГР\КНС\SMH4\2.1.001.0001") => new()
    {
        Id = id,
        SyncId = syncId,
        Execution = execution,
        CopyOf = copyOf,
        DiskPath = diskPath,
        VersionRaw = "2.1.001.0001.20260101_0000",
        Filename = "2.1.001.0001.psl",
        HwVersion = 1,
        SwVersion = 1,
        GroupName = "НГР",
        SubtypeName = "КНС",
        CtrlName = "SMH4",
        LaunchTypes = new List<string> { "ПЧ" },
        Tags = "КНС, насосная",
        Status = "active",
        UploadDate = "2026-01-01 10:00",
        Description = "Описание",
    };

    /// <summary>Файлов у этих проверок нет вовсе: протокол к диску отношения не имеет, а зависимость
    /// от сетевой папки сделала бы проверку протокола проверкой наличия шары.</summary>
    private sealed class NoFiles : ICatalogFiles
    {
        public CatalogManifest Manifest(FwVersionRecord record) => new(Array.Empty<CatalogFileEntry>(), 0, 0);

        public CatalogVerifyResult Verify(FwVersionRecord record, IReadOnlyList<CatalogFileEntry> expected) =>
            new(0, 0);

        public CatalogFileContent Fetch(FwVersionRecord record, string role, string name, long maxBytes) =>
            throw new CatalogException(ServiceErrorCode.NotFound, "Такого файла у этой версии нет.");
    }

    private static CatalogService Service(params FwVersionRecord[] records) =>
        new(() => records, new NoFiles());

    private static JsonElement Ask(CatalogService service, string line) =>
        JsonDocument.Parse(service.Handle(line)).RootElement.Clone();

    private static string Request(string method, string? parameters = null, int schema = 1, string id = "r1") =>
        $$"""{"schemaVersion":{{schema}},"requestId":"{{id}}","method":"{{method}}"{{(parameters is null ? "" : ",\"params\":" + parameters)}}}""";

    private static string ErrorCode(JsonElement response) => response.GetProperty("error").GetProperty("code").GetString()!;

    // ── Субъект ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>Одна прошивка на двух машинах: локальный id другой, диск другой, sync_id один — и
    /// субъект обязан совпасть до последнего поля. Это и есть смысл «переносимого идентификатора»:
    /// ссылка, выданная Лаб у одного, должна разрешаться у другого.</summary>
    [Fact]
    public void SameFirmwareOnTwoMachinesHasOneSubject()
    {
        var here = Version("fw-sync-1", id: 17, diskPath: @"Z:\Software\ПО\НГР\КНС\SMH4\2.1.001.0001");
        var there = Version("fw-sync-1", id: 904, diskPath: @"\\ANT-SRV\WebDisk\Software\ПО\НГР\КНС\SMH4\2.1.001.0001");

        Assert.Equal(CatalogSubject.From(here), CatalogSubject.From(there));
    }

    /// <summary>Исполнения — РАЗНЫЕ одновременно актуальные прошивки одного шкафа (FwExecution), и
    /// снаружи они обязаны различаться. Пустое исполнение при этом — полноправная «базовая сборка»,
    /// а не «данных нет».</summary>
    [Fact]
    public void ExecutionsOfOneVersionAreDifferentSubjects()
    {
        var baseBuild = CatalogSubject.From(Version("fw-a"));
        var pumps = CatalogSubject.From(Version("fw-b", execution: "3 насоса"));

        Assert.NotEqual(baseBuild, pumps);
        Assert.Equal("", baseBuild.ExecutionId);
        Assert.Equal("3 насоса", pumps.ExecutionId);
        // Исполнение нормализуется тем же, чем при вводе: иначе «3  насоса» из базы и «3 насоса» из
        // запроса Лаб оказались бы разными субъектами одной прошивки.
        Assert.Equal(pumps, CatalogSubject.From(Version("fw-b", execution: "  3   насоса ")));
    }

    /// <summary>Копия прошивки под другой подтип — самостоятельная версия (свои файлы, свой номер),
    /// значит свой субъект. Но родню знать надо: familyId у копии — sync_id исходной.</summary>
    [Fact]
    public void CopyUnderAnotherSubtypeKeepsFamily()
    {
        var original = CatalogSubject.From(Version("fw-origin"));
        var copy = CatalogSubject.From(Version("fw-copy", copyOf: "fw-origin"));

        Assert.NotEqual(original.FirmwareId, copy.FirmwareId);
        Assert.Equal("fw-origin", copy.FamilyId);
        Assert.Equal("", original.FamilyId);
    }

    /// <summary>Запись без sync_id наружу не показывается вовсе: сослаться на неё с другой машины
    /// нечем — такой строки там просто нет.</summary>
    [Fact]
    public void RecordWithoutSyncIdIsNotListed()
    {
        var response = Ask(Service(Version(""), Version("fw-1")), Request("catalog.list"));
        Assert.Equal(1, response.GetProperty("result").GetProperty("count").GetInt32());
    }

    // ── Пути наружу не уходят ───────────────────────────────────────────────────────────────────

    /// <summary>Главная проверка этого файла. Ни ответ списка, ни полный снимок не содержат ни
    /// пути, ни имени колонки с путём — проверяется по готовой строке ответа.</summary>
    [Fact]
    public void ResponsesCarryNoPathsAndNoVersionName()
    {
        var service = Service(Version("fw-1"));
        foreach (var line in new[]
                 {
                     service.Handle(Request("catalog.list")),
                     service.Handle(Request("catalog.get", """{"firmwareId":"fw-1"}""")),
                 })
        {
            foreach (var forbidden in new[]
                     {
                         "diskPath", "DiskPath", "localPath", "sourcePath", "instructionsPath",
                         "versionName", "VersionName", "path",
                         // Внутренний признак «запись годна к выдаче» — не поле субъекта: снаружи
                         // ему верить нечему, нечитаемая запись в ответ просто не попадает.
                         "isAddressable",
                     })
                Assert.DoesNotContain(forbidden, line, StringComparison.Ordinal);

            Assert.DoesNotContain(@"Z:\", line, StringComparison.Ordinal);
            Assert.DoesNotContain(@"\\ANT-SRV", line, StringComparison.Ordinal);
        }
    }

    /// <summary>Номер версии наружу едет — но подписью для человека, в отдельном поле, а не ключом:
    /// один и тот же номер носят копии под разные подтипы.</summary>
    [Fact]
    public void VersionRawTravelsAsSignatureOnly()
    {
        var response = Ask(Service(Version("fw-1")), Request("catalog.get", """{"firmwareId":"fw-1"}"""));
        var result = response.GetProperty("result");

        Assert.Equal("2.1.001.0001.20260101_0000", result.GetProperty("versionSignature").GetString());
        Assert.Equal("fw-1", result.GetProperty("subject").GetProperty("firmwareId").GetString());
    }

    // ── Отказы ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void BrokenJsonIsAnError()
    {
        var response = Ask(Service(), "{это не json");
        Assert.Equal(ServiceErrorCode.BadJson, ErrorCode(response));
    }

    [Fact]
    public void UnknownSchemaIsAnError()
    {
        var response = Ask(Service(), Request("catalog.list", schema: 99));
        Assert.Equal(ServiceErrorCode.UnsupportedSchema, ErrorCode(response));
        // requestId в отказе обязателен: иначе отказ не с чем сопоставить в журнале.
        Assert.Equal("r1", response.GetProperty("requestId").GetString());
    }

    [Fact]
    public void UnknownMethodIsAnError()
    {
        var response = Ask(Service(), Request("catalog.drop"));
        Assert.Equal(ServiceErrorCode.UnknownMethod, ErrorCode(response));
    }

    /// <summary>Поле с путём — отказ, и неважно, где оно лежит и что в нём: корень задаётся один раз
    /// ключом запуска, и разговаривать с нами о путях внешняя сторона не может в принципе.</summary>
    [Theory]
    [InlineData("""{"firmwareId":"fw-1","diskPath":"Z:\\Software"}""")]
    [InlineData("""{"firmwareId":"fw-1","root":""}""")]
    [InlineData("""{"firmwareId":"Z:\\Software\\ПО"}""")]
    [InlineData("""{"firmwareId":"../../secrets"}""")]
    public void PathInRequestIsRejected(string parameters)
    {
        var response = Ask(Service(Version("fw-1")), Request("catalog.get", parameters));
        Assert.Equal(ServiceErrorCode.PathRejected, ErrorCode(response));
    }

    /// <summary>Опечатка в имени фильтра не должна возвращать полный список молча: внешняя сторона
    /// считала бы, что отфильтровала, и получила бы чужие прошивки.</summary>
    [Fact]
    public void UnknownParameterIsAnError()
    {
        var response = Ask(Service(Version("fw-1")), Request("catalog.list", """{"executionid":"3 насоса"}"""));
        Assert.Equal(ServiceErrorCode.BadRequest, ErrorCode(response));
    }

    [Fact]
    public void MissingFirmwareIsNotFound()
    {
        var response = Ask(Service(Version("fw-1")), Request("catalog.get", """{"firmwareId":"fw-9"}"""));
        Assert.Equal(ServiceErrorCode.NotFound, ErrorCode(response));
    }

    /// <summary>Исполнение в запросе необязательно, но если оно пришло и не совпало — отказ, а не
    /// «вот вам базовая сборка»: о подмене внешняя сторона узнала бы уже у шкафа.</summary>
    [Fact]
    public void ExecutionMismatchIsNotFound()
    {
        var service = Service(Version("fw-1", execution: "3 насоса"));
        Assert.Equal(ServiceErrorCode.NotFound,
            ErrorCode(Ask(service, Request("catalog.get", """{"firmwareId":"fw-1","executionId":"ПЧ Danfoss"}"""))));
        Assert.True(Ask(service, Request("catalog.get", """{"firmwareId":"fw-1","executionId":"3 насоса"}"""))
            .TryGetProperty("result", out _));
    }

    /// <summary>Ошибка одного запроса не роняет процесс: следующая строка обрабатывается как
    /// обычно. Это разница между «не прочиталась одна прошивка» и «интеграция отвалилась».</summary>
    [Fact]
    public void ErrorDoesNotPoisonTheNextRequest()
    {
        var service = Service(Version("fw-1"));
        Assert.Equal(ServiceErrorCode.BadJson, ErrorCode(Ask(service, "мусор")));
        Assert.Equal(ServiceErrorCode.UnknownMethod, ErrorCode(Ask(service, Request("catalog.nope"))));
        Assert.Equal(1, Ask(service, Request("catalog.list")).GetProperty("result").GetProperty("count").GetInt32());
    }

    // ── Фильтры списка ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ListFiltersByExecutionAndFamily()
    {
        var service = Service(
            Version("fw-base"),
            Version("fw-pumps", execution: "3 насоса"),
            Version("fw-copy", copyOf: "fw-base"));

        var pumps = Ask(service, Request("catalog.list", """{"executionId":"3 насоса"}"""))
            .GetProperty("result").GetProperty("items");
        Assert.Equal("fw-pumps", pumps[0].GetProperty("subject").GetProperty("firmwareId").GetString());
        Assert.Equal(1, pumps.GetArrayLength());

        var family = Ask(service, Request("catalog.list", """{"familyId":"fw-base"}"""))
            .GetProperty("result").GetProperty("items");
        Assert.Equal(1, family.GetArrayLength());
        Assert.Equal("fw-copy", family[0].GetProperty("subject").GetProperty("firmwareId").GetString());
    }

    /// <summary>Архивные по умолчанию не показываются — ровно как в самой программе.</summary>
    [Fact]
    public void ArchivedAreHiddenUnlessAsked()
    {
        var archived = Version("fw-old");
        archived.Archived = true;
        var service = Service(archived, Version("fw-new"));

        Assert.Equal(1, Ask(service, Request("catalog.list")).GetProperty("result").GetProperty("count").GetInt32());
        Assert.Equal(2, Ask(service, Request("catalog.list", """{"includeArchived":true}"""))
            .GetProperty("result").GetProperty("count").GetInt32());
    }

    // ── Файлы ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>Манифест собирается по раскладке VersionLayout: файл прошивки из «Прошивка\»,
    /// документы — из папок версии. Имена в манифесте — ИМЕНА, без разделителей: путь наружу не
    /// уходит и отсюда.</summary>
    [Fact]
    public void ManifestCollectsRolesByLayout()
    {
        using var root = new TempRoot();
        var record = SeedOnDisk(root.Path, out var service);

        var result = Ask(service, Request("catalog.get", $$"""{"firmwareId":"{{record.SyncId}}"}"""))
            .GetProperty("result").GetProperty("files");

        var files = result.GetProperty("files").EnumerateArray()
            .ToDictionary(f => f.GetProperty("role").GetString()!, f => f.GetProperty("name").GetString()!);
        Assert.Equal("fw.psl", files[CatalogArtifactRole.Psl]);
        Assert.Equal("Инструкция.pdf", files[CatalogArtifactRole.Instruction]);
        Assert.DoesNotContain(files.Values, name => name.Contains('\\') || name.Contains('/'));
        // CHANGELOG.md — служебный файл раскладки, он не артефакт прошивки; readme автора — файл
        // неизвестной роли, и каталог честно говорит, что в манифест он не попал.
        Assert.Equal(1, result.GetProperty("unknownFiles").GetInt32());
    }

    /// <summary>Сверка хэшей: пока файлы на месте — verified/bytes, подменили файл — отказ целиком,
    /// без «сверено 2 из 3». Частичный успех здесь означал бы прошивку, собранную из разных
    /// сборок.</summary>
    [Fact]
    public void VerifyCatchesAChangedFile()
    {
        using var root = new TempRoot();
        var record = SeedOnDisk(root.Path, out var service);
        var ask = Request("catalog.get", $$"""{"firmwareId":"{{record.SyncId}}"}""");
        var manifest = Ask(service, ask).GetProperty("result").GetProperty("files").GetProperty("files");
        var files = JsonSerializer.Serialize(manifest);

        var ok = Ask(service, Request("catalog.verify",
            $$"""{"firmwareId":"{{record.SyncId}}","files":{{files}}}""")).GetProperty("result");
        Assert.Equal(2, ok.GetProperty("verified").GetInt32());
        Assert.True(ok.GetProperty("bytes").GetInt64() > 0);

        File.WriteAllText(Path.Combine(root.Path, "ПО", "версия", VersionLayout.FirmwareFolderName, "fw.psl"), "ДРУГОЕ");
        var broken = Ask(service, Request("catalog.verify",
            $$"""{"firmwareId":"{{record.SyncId}}","files":{{files}}}"""));
        Assert.Equal(ServiceErrorCode.VerifyFailed, ErrorCode(broken));
    }

    /// <summary>Папка версии под НАШИМ корнем, а не по пути из базы: в базе лежит абсолютный путь
    /// чужой машины, и совпасть с нашим диском он не обязан. Если хвоста под корнем нет — честная
    /// ошибка, и в ней нет ни пути из базы, ни нашего корня.</summary>
    [Fact]
    public void FilesUnavailableWhenVersionIsNotUnderTheRoot()
    {
        using var root = new TempRoot();
        var record = Version("fw-1", diskPath: @"Q:\Другой диск\ПО\версия");
        var service = new CatalogService(() => new[] { record },
            new CatalogFiles(root.Path, @"Z:\Software"));

        var response = Ask(service, Request("catalog.get", """{"firmwareId":"fw-1"}"""));
        Assert.Equal(ServiceErrorCode.FilesUnavailable, ErrorCode(response));
        Assert.DoesNotContain("Q:", response.GetProperty("error").GetProperty("message").GetString()!,
            StringComparison.Ordinal);
    }

    /// <summary>ОБОРВАННАЯ ПЕРЕСТРОЙКА. Шара отваливается посреди переноса файлов, и у версии
    /// часть прошивки уже лежит в «Прошивка\», а часть осталась в корне версии. VersionLayout
    /// держит обе папки именно ради этого. Если манифест собирать по ПИШУЩЕЙ раскладке, вторая
    /// половина пропадёт молча: её не будет ни в файлах, ни в счётчике неучтённых, и внешняя
    /// сторона получит манифест, неотличимый от полного, — то есть сверит прошивку не целиком и
    /// скажет «совпало».</summary>
    [Fact]
    public void ManifestKeepsFirmwareLeftInTheVersionRootAfterAnInterruptedMove()
    {
        using var root = new TempRoot();
        var versionDir = Path.Combine(root.Path, "ПО", "версия");
        Directory.CreateDirectory(Path.Combine(versionDir, VersionLayout.FirmwareFolderName));
        File.WriteAllText(Path.Combine(versionDir, VersionLayout.FirmwareFolderName, "переехал.psl"), "первый");
        File.WriteAllText(Path.Combine(versionDir, "не успел.lfs"), "второй");

        var record = Version("fw-1", diskPath: @"Z:\Software\ПО\версия");
        var service = new CatalogService(() => new[] { record }, new CatalogFiles(root.Path, @"Z:\Software"));

        var files = Ask(service, Request("catalog.get", """{"firmwareId":"fw-1"}"""))
            .GetProperty("result").GetProperty("files").GetProperty("files");
        var names = files.EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToArray();
        Assert.Contains("переехал.psl", names);
        Assert.Contains("не успел.lfs", names);
    }

    /// <summary>ДОКУМЕНТ ЛЕЖИТ У КОНТРОЛЛЕРА, А НЕ У ВЕРСИИ. Перестройка диска не копирует
    /// инструкцию в каждую версию — это удвоило бы диск и убило бы саму мысль «документ правят в
    /// одном месте». Поэтому своя папка «Инструкция» у переехавшей версии обычно пуста, а карточка
    /// показывает документ контроллера. Каталог обязан отдавать наружу то же самое: иначе роль
    /// instruction объявлена в договоре, а в манифесте её нет почти никогда.</summary>
    [Fact]
    public void ManifestTakesTheInstructionFromTheControllerFolderWhenTheVersionHasNone()
    {
        using var root = new TempRoot();
        var controllerDir = Path.Combine(root.Path, "ПО", "контроллер");
        var versionDir = Path.Combine(controllerDir, "версия");
        Directory.CreateDirectory(Path.Combine(versionDir, VersionLayout.FirmwareFolderName));
        Directory.CreateDirectory(Path.Combine(versionDir, HierarchyFolders.Instructions));
        Directory.CreateDirectory(Path.Combine(controllerDir, HierarchyFolders.Instructions));
        File.WriteAllText(Path.Combine(versionDir, VersionLayout.FirmwareFolderName, "fw.psl"), "прошивка");
        File.WriteAllText(Path.Combine(controllerDir, HierarchyFolders.Instructions, "Инструкция.pdf"), "документ");

        var record = Version("fw-1", diskPath: @"Z:\Software\ПО\контроллер\версия");
        var service = new CatalogService(() => new[] { record }, new CatalogFiles(root.Path, @"Z:\Software"));

        var files = Ask(service, Request("catalog.get", """{"firmwareId":"fw-1"}"""))
            .GetProperty("result").GetProperty("files").GetProperty("files");
        Assert.Contains(files.EnumerateArray(),
            f => f.GetProperty("name").GetString() == "Инструкция.pdf");
    }

    /// <summary>Перестроенная версия на диске: «Прошивка\» с файлом и readme, «Инструкция\» с
    /// документом, CHANGELOG.md в корне. Путь в базе — от ЧУЖОГО корня, как оно и бывает.</summary>
    private static FwVersionRecord SeedOnDisk(string root, out CatalogService service)
    {
        var versionDir = Path.Combine(root, "ПО", "версия");
        Directory.CreateDirectory(Path.Combine(versionDir, VersionLayout.FirmwareFolderName));
        Directory.CreateDirectory(Path.Combine(versionDir, HierarchyFolders.Instructions));
        File.WriteAllText(Path.Combine(versionDir, VersionLayout.FirmwareFolderName, "fw.psl"), "прошивка");
        File.WriteAllText(Path.Combine(versionDir, VersionLayout.FirmwareFolderName, "readme.txt"), "от автора");
        File.WriteAllText(Path.Combine(versionDir, HierarchyFolders.Instructions, "Инструкция.pdf"), "инструкция");
        File.WriteAllText(Path.Combine(versionDir, ChangelogFile.FileName), "# журнал");

        var record = Version("fw-1", diskPath: @"Z:\Software\ПО\версия");
        service = new CatalogService(() => new[] { record }, new CatalogFiles(root, @"Z:\Software"));
        return record;
    }
}
