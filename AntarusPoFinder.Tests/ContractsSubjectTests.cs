using System.Text.Json;
using AntarusPoFinder.Contracts;

namespace AntarusPoFinder.Tests;

/// <summary>Договор обмена с «Амперус Лаб»: субъект, манифест, оболочки запроса и ответа.
/// Проверяется не сериализация ради сериализации, а те свойства, ради которых пакет и заведён, —
/// переносимость ключа между машинами и отсутствие путей в договоре.</summary>
public class ContractsSubjectTests
{
    private static SubjectId Subject(string firmwareId = "sync-1", string execution = "",
        string family = "", ArtifactRole role = ArtifactRole.Psl)
        => new("work", firmwareId, execution, family, role);

    [Fact]
    public void EmptyExecutionAndFamily_AreValid()
    {
        // Пустое исполнение означает базовую сборку, пустое семейство — «не копия». Так устроено
        // подавляющее большинство прошивок: откажись договор их описывать, он был бы бесполезен.
        var subject = Subject();
        Assert.Equal("", subject.ExecutionId);
        Assert.Equal("", subject.FamilyId);
    }

    [Fact]
    public void SameFirmwareOnTwoMachines_GivesSameSubject()
    {
        // Единственная причина, по которой ключом выбран sync_id, а не путь и не номер строки:
        // у коллеги та же прошивка лежит под другой буквой диска и с другим Id в базе.
        Assert.Equal(Subject(), Subject());
        Assert.Equal(Subject().ToString(), Subject().ToString());
    }

    [Fact]
    public void DifferentExecutions_AreDifferentSubjects()
    {
        Assert.NotEqual(Subject(execution: "3-nasosa"), Subject(execution: "pch-danfoss"));
    }

    [Fact]
    public void CopyUnderAnotherSubtype_KeepsFamilyButChangesSubject()
    {
        var original = Subject(firmwareId: "sync-1");
        var copy = Subject(firmwareId: "sync-2", family: "sync-1");
        Assert.NotEqual(original, copy);
        Assert.Equal("sync-1", copy.FamilyId);
    }

    [Theory]
    [InlineData(@"Z:\Software\firmware.psl")]
    [InlineData(@"\\ANT-SRV\WebDisk\x")]
    [InlineData("..")]
    [InlineData("a/b")]
    public void PathInsteadOfIdentifier_IsRejected(string value)
    {
        // Путь, принятый снаружи как идентификатор, — это и непереносимость между машинами, и
        // возможность указать на чужой файл. Договор его не принимает вовсе.
        Assert.ThrowsAny<ArgumentException>(() => Subject(firmwareId: value));
    }

    [Fact]
    public void SerializedSubject_CarriesNoPathsAndNoVersionName()
    {
        var json = JsonSerializer.Serialize(Subject(execution: "3-nasosa", role: ArtifactRole.Lfs));
        Assert.Contains("\"firmware_id\":\"sync-1\"", json);
        Assert.Contains("\"artifact_role\":\"lfs\"", json);
        // Тест на ОТСУТСТВИЕ: именно эти поля были главным ключом в коде и именно их нельзя
        // выпускать наружу — они непереносимы между машинами.
        Assert.DoesNotContain("disk_path", json);
        Assert.DoesNotContain("version_name", json);
        Assert.DoesNotContain(@"\\", json);
    }

    [Fact]
    public void ArtifactRole_IsReadByNameNotByNumber()
    {
        // Числа в JSON не принимаются намеренно: перестановка значений перечисления иначе молча
        // сменила бы роль файла у уже выпущенных снимков.
        Assert.Equal(ArtifactRole.Lfs, JsonSerializer.Deserialize<ArtifactRole>("\"lfs\""));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ArtifactRole>("2"));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ArtifactRole>("\"exe\""));
    }

    [Fact]
    public void ManifestFile_DemandsRealHashAndRelativeName()
    {
        var file = new ManifestFile(ArtifactRole.Psl, "Прошивка/2.1.0004.0041.psl", 42, new string('a', 64));
        Assert.Equal(42, file.Length);

        Assert.ThrowsAny<ArgumentException>(() => new ManifestFile(ArtifactRole.Psl, "x.psl", 1, "коротко"));
        Assert.ThrowsAny<ArgumentException>(() => new ManifestFile(ArtifactRole.Psl, @"C:\x.psl", 1, new string('a', 64)));
        Assert.ThrowsAny<ArgumentException>(() => new ManifestFile(ArtifactRole.Psl, "../x.psl", 1, new string('a', 64)));
    }

    [Fact]
    public void Origin_AcceptsDomainLoginAndToolVersion()
    {
        // Доменный логин приезжает с обратным слэшем, а название инструмента — с пробелами и
        // версией. Мерка идентификатора отвергала бы оба нормальных значения.
        var origin = new SnapshotOrigin(@"ANT\naladka3", "Antarus Finder 3.1.0.0");
        Assert.Equal(@"ANT\naladka3", origin.Actor);

        Assert.ThrowsAny<ArgumentException>(() => new SnapshotOrigin(@"C:\Users\naladka3", "x"));
        Assert.ThrowsAny<ArgumentException>(() => new SnapshotOrigin(@"\\ANT-SRV\share", "x"));
    }

    [Fact]
    public void Response_CarriesEitherResultOrError_NeverBoth()
    {
        var request = new Request("req-1", "catalog.get");
        var ok = new Response<Snapshot>(request, SampleSnapshot());
        Assert.NotNull(ok.Result);
        Assert.Null(ok.Error);
        Assert.Equal("req-1", ok.RequestId);
        Assert.Equal(Request.CurrentSchemaVersion, ok.SchemaVersion);

        Assert.ThrowsAny<ArgumentException>(() => new Response<Snapshot>(request));
        Assert.ThrowsAny<ArgumentException>(() =>
            new Response<Snapshot>(request, SampleSnapshot(), new ResponseError("busy", "занято")));
    }

    [Fact]
    public void Snapshot_IsNotChangedByEditingTheListItWasBuiltFrom()
    {
        var files = new List<ManifestFile>
        {
            new(ArtifactRole.Psl, "a.psl", 1, new string('a', 64)),
        };
        var snapshot = new Snapshot(Subject(), "manifest-1", files, new SnapshotOrigin("ilia", "finder"),
            DateTimeOffset.UtcNow, technicalRevision: 0);

        files.Add(new ManifestFile(ArtifactRole.Lfs, "b.lfs", 1, new string('b', 64)));
        Assert.Single(snapshot.Files);
    }

    [Fact]
    public void CatalogSubject_TurnsIntoArtifactSubjectOfTheContract()
    {
        // Два уровня: «какая это прошивка» и «на какой её файл ты ссылаешься». Проект и собранная
        // прошивка — один субъект каталога, но разные субъекты договора, и хеши у них свои.
        var record = new AntarusPoFinder.Core.Domain.FwVersionRecord
        {
            SyncId = "sync-1",
            Execution = " ПЧ  Danfoss ",
            CopyOf = "",
        };
        var catalogSubject = AntarusPoFinder.Core.Services.CatalogSubject.From(record);

        var psl = catalogSubject.ToArtifact("work", ArtifactRole.Psl);
        var lfs = catalogSubject.ToArtifact("work", ArtifactRole.Lfs);

        Assert.NotEqual(psl, lfs);
        Assert.Equal(psl.FirmwareId, lfs.FirmwareId);
        // Исполнение нормализуется тем же кодом, что и при вводе: иначе «ПЧ  Danfoss» из базы и
        // «ПЧ Danfoss» из запроса Лаб оказались бы разными субъектами одной прошивки.
        Assert.Equal("ПЧ Danfoss", psl.ExecutionId);
    }

    private static Snapshot SampleSnapshot() => new(
        Subject(), "manifest-1",
        new[] { new ManifestFile(ArtifactRole.Psl, "a.psl", 1, new string('a', 64)) },
        new SnapshotOrigin("ilia", "finder"), DateTimeOffset.UtcNow, technicalRevision: 0);
}
