using System;
using System.IO;
using System.Linq;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

/// <summary>Covers FirmwareUploadService — the upload transaction extracted out of UploadView.
/// Upload_Click (Спринт 2, Задача 1). A fresh Database seeds the default catalogue (see
/// HierarchyDefaultsData), so every test just picks a real group/subtype/controller/modification out
/// of it instead of hand-rolling hierarchy rows.</summary>
public class FirmwareUploadServiceTests : IDisposable
{
    private readonly TempDb _dbFile = new();
    private readonly TempRoot _tempRoot = new();
    private readonly Database _db;
    private readonly HierarchyService _hierarchy;
    private string Root => _tempRoot.Path;

    public FirmwareUploadServiceTests()
    {
        _db = new Database(_dbFile.Path);
        _hierarchy = new HierarchyService(_db);
        _hierarchy.EnsureStructure(Root);
    }

    public void Dispose()
    {
        _db.Dispose();
        _dbFile.Dispose();
        _tempRoot.Dispose();
    }

    // ── seeding helpers ──────────────────────────────────────────────────────

    /// <summary>ТГР has exactly one ("—" placeholder) subtype — the simplest group/subtype combo,
    /// no extra subfolder segment in the resulting path.</summary>
    private (EquipmentGroup group, EquipmentSubType subtype, ControllerModification mod) SeedTgrSmh5()
    {
        var group = _db.GetAllEquipmentGroups().Single(g => g.Name == "ТГР");
        var subtype = _db.GetSubtypesForGroup(group.Id!.Value).Single();
        var mod = _db.GetAllModifications().Single(m => m.ControllerName == "SMH5" && m.DisplayName == "SMH5");
        return (group, subtype, mod);
    }

    private static string WriteTempFile(string extension, string content = "dummy firmware bytes")
    {
        var path = Path.Combine(Path.GetTempPath(), $"antarus_upload_test_{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, content);
        return path;
    }

    private FirmwareUploadRequest BaseRequest(string sourcePath, EquipmentGroup group, EquipmentSubType subtype, ControllerModification mod) => new()
    {
        SourcePath = sourcePath,
        Group = group,
        Subtype = subtype,
        Modification = mod,
        LaunchTypes = new() { "УПП" },
        Description = "тестовая загрузка",
        IncludeDateInVersion = false,
        RootPath = Root,
        AuthorUserName = "tester",
    };

    // ── success paths ────────────────────────────────────────────────────────

    [Fact]
    public void Upload_PlainPslFile_Success()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            Assert.True(result.IsSuccess);
            Assert.NotNull(result.Record);
            Assert.Equal("3.0.0005.0001", result.Record!.VersionRaw); // ТГР prefix=3, "—" prefix=0, SMH5 hw=5, first sw
            Assert.True(Directory.Exists(result.DestinationFolder));
            Assert.True(File.Exists(Path.Combine(result.DestinationFolder!, result.DestinationFilename!)));
            Assert.True(File.Exists(Path.Combine(result.DestinationFolder!, "CHANGELOG.md")));

            var changelog = File.ReadAllText(Path.Combine(result.DestinationFolder!, "CHANGELOG.md"));
            Assert.Contains("тестовая загрузка", changelog);
            Assert.Contains("УПП", changelog);

            var stored = _db.GetFwVersionById(result.FwVersionId);
            Assert.NotNull(stored);
            Assert.Equal("active", stored!.Status);
            Assert.Contains("ТГР", stored.Tags.Split(' '));
            Assert.Contains("SMH5", stored.Tags.Split(' '));
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Upload_WithHmiFolder_CopiesHmiIntoVersionedSubfolder()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        var hmiDir = Path.Combine(Path.GetTempPath(), $"antarus_hmi_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(hmiDir);
        File.WriteAllText(Path.Combine(hmiDir, "screen1.fsprj"), "hmi data");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.HmiEnabled = true;
            request.HmiSourcePath = hmiDir;
            request.HmiExecutableHint = "screen1.fsprj";

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            Assert.Empty(result.Warnings);
            var expectedHmiFolder = Path.Combine(_hierarchy.HmiPath(Root, group.Name, subtype.Name, mod.ControllerName), $"{result.Record!.VersionRaw}_hmi");
            Assert.Equal(expectedHmiFolder, result.Record.HmiPath);
            Assert.True(File.Exists(Path.Combine(expectedHmiFolder, "screen1.fsprj")));
            Assert.Equal("screen1.fsprj", result.Record.HmiExecutableHint);
        }
        finally
        {
            File.Delete(src);
            Directory.Delete(hmiDir, recursive: true);
        }
    }

    /// <summary>Пятый тип пуска «Отсутствует» — это обычное значение launch_types, а не отдельный
    /// флаг: валидация «выберите хотя бы один тип пуска» должна его принимать, а сам он должен
    /// доезжать в БД и в CHANGELOG.md ровно как остальные четыре.</summary>
    [Fact]
    public void Upload_LaunchTypeNone_IsAcceptedAndStored()
    {
        Assert.Contains(ConfigService.LaunchTypeNone, ConfigService.LaunchTypes);

        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.LaunchTypes = new() { ConfigService.LaunchTypeNone };

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            var stored = _db.GetFwVersionById(result.FwVersionId);
            Assert.Equal(new[] { ConfigService.LaunchTypeNone }, stored!.LaunchTypes);
            Assert.Contains(ConfigService.LaunchTypeNone,
                File.ReadAllText(Path.Combine(result.DestinationFolder!, "CHANGELOG.md")));
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Upload_OpcRequestAndSnEnabled_FilenameAndFolderReflectBoth()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.OpcEnabled = true;
            request.RequestNumRaw = "1312";
            request.CabinetSnRaw = "42";

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            Assert.Contains("_(01312)", result.DestinationFilename);
            Assert.Contains("_SN00042", result.DestinationFilename);
            Assert.Contains("ОПЦ", result.DestinationFolder!.Split(Path.DirectorySeparatorChar));
            Assert.True(result.Record!.IsOpc);
            Assert.Equal("01312", result.Record.RequestNum);
            Assert.Equal("00042", result.Record.CabinetSn);
        }
        finally { File.Delete(src); }
    }

    /// <summary>Галочка «ОПЦ» одна, а полей два — и хотя бы одно обязано быть заполнено. Пустые оба —
    /// загрузка отказывает тем же понятным текстом, что показывает форма (см. OpcFields).</summary>
    [Fact]
    public void Upload_OpcEnabledWithBothFieldsEmpty_ValidationFails()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.OpcEnabled = true;

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.ValidationFailed, result.Outcome);
            Assert.Equal(OpcFields.BothEmptyError, result.Errors.Single());
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Upload_OpcEnabledWithOnlyCabinetSn_Success()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.OpcEnabled = true;
            request.CabinetSnRaw = "42";

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            Assert.Contains("_SN00042", result.DestinationFilename);
            Assert.DoesNotContain("_(", result.DestinationFilename);
            Assert.True(result.Record!.IsOpc);
        }
        finally { File.Delete(src); }
    }

    /// <summary>Поля ОПЦ учитываются только при включённой галочке — набранный и передумавший
    /// оператор не должен получить SN в имени файла обычной версии.</summary>
    [Fact]
    public void Upload_OpcDisabled_IgnoresFilledFields()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.OpcEnabled = false;
            request.CabinetSnRaw = "42";
            request.RequestNumRaw = "1312";

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            Assert.False(result.Record!.IsOpc);
            Assert.Equal("", result.Record.CabinetSn);
            Assert.Equal("", result.Record.RequestNum);
            Assert.DoesNotContain("SN", result.DestinationFilename!);
        }
        finally { File.Delete(src); }
    }

    /// <summary>ОПЦ берёт номер sw у БАЗОВОЙ версии, а не следующий по порядку.
    ///
    /// «Я когда ОПЦ загружаю, чаще всего за основу берётся уже имеющаяся прошивка. И вот нужно, чтобы
    /// не sw увеличивался при загрузке, а чтобы я мог выбрать имеющуюся версию прошивки, и к ней
    /// соответственно цифры ОПЦ добавляются». Основу не выбрали — ею считается текущая последняя
    /// версия шкафа; именно этот случай здесь и проверяется (галочка «не увеличивать sw» на решение
    /// по-прежнему не влияет никак).</summary>
    [Fact]
    public void Upload_OpcEnabled_TakesTheCurrentVersionNumber_InsteadOfTheNextOne()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var first = WriteTempFile(".psl");
        var second = WriteTempFile(".psl");
        try
        {
            var firstResult = FirmwareUploadService.Upload(_db, _hierarchy, BaseRequest(first, group, subtype, mod));
            Assert.Equal(FirmwareUploadOutcome.Success, firstResult.Outcome);
            var firstSw = firstResult.Record!.SwVersion;

            var request = BaseRequest(second, group, subtype, mod);
            request.KeepSwVersion = true;
            request.OpcEnabled = true;
            request.CabinetSnRaw = "42";

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            Assert.Equal(firstSw, result.Record!.SwVersion);
        }
        finally { File.Delete(first); File.Delete(second); }
    }

    /// <summary>Выбранная основа — не обязательно самая свежая: наладчик собирает ОПЦ и от прошлой
    /// версии, если шкаф уехал с ней.</summary>
    [Fact]
    public void Upload_OpcWithChosenBase_TakesThatBaseNumber()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var first = WriteTempFile(".psl");
        var second = WriteTempFile(".psl");
        var opcSrc = WriteTempFile(".psl");
        try
        {
            var firstResult = FirmwareUploadService.Upload(_db, _hierarchy, BaseRequest(first, group, subtype, mod));
            Assert.Equal(FirmwareUploadOutcome.Success, firstResult.Outcome);
            var secondResult = FirmwareUploadService.Upload(_db, _hierarchy, BaseRequest(second, group, subtype, mod));
            Assert.Equal(FirmwareUploadOutcome.Success, secondResult.Outcome);
            Assert.True(secondResult.Record!.SwVersion > firstResult.Record!.SwVersion);

            var request = BaseRequest(opcSrc, group, subtype, mod);
            request.OpcEnabled = true;
            request.CabinetSnRaw = "42";
            request.OpcBaseSwVersion = firstResult.Record!.SwVersion;

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            Assert.Equal(firstResult.Record!.SwVersion, result.Record!.SwVersion);
        }
        finally { File.Delete(first); File.Delete(second); File.Delete(opcSrc); }
    }

    /// <summary>ОПЦ не расходует номера обычной линейки. Проверяется на ОПЦ с бо́льшим номером, чем
    /// вся линейка, — именно такие и накопились в базах: до этой правки разовая сборка получала
    /// MAX+1, и следующая нормальная прошивка выходила через один. После правки она такую ОПЦ просто
    /// не видит и продолжает свой счёт.</summary>
    [Fact]
    public void Upload_NextNumber_IgnoresAnOpcVersionThatRanAhead()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var first = WriteTempFile(".psl");
        var third = WriteTempFile(".psl");
        try
        {
            var firstResult = FirmwareUploadService.Upload(_db, _hierarchy, BaseRequest(first, group, subtype, mod));
            Assert.Equal(FirmwareUploadOutcome.Success, firstResult.Outcome);

            // ОПЦ, ушедшая вперёд линейки (так их заводила прежняя версия программы).
            _db.AddFwVersion(new FwVersionRecord
            {
                SubtypeId = subtype.Id!.Value,
                ControllerId = mod.ControllerId,
                EqPrefix = group.Prefix,
                SubPrefix = subtype.Prefix,
                HwVersion = mod.HwVersion,
                SwVersion = firstResult.Record!.SwVersion + 8,
                VersionRaw = "opc-ahead",
                Status = "active",
                IsOpc = true,
                CabinetSn = "00042",
            });

            var next = FirmwareUploadService.Upload(_db, _hierarchy, BaseRequest(third, group, subtype, mod));

            Assert.Equal(FirmwareUploadOutcome.Success, next.Outcome);
            Assert.Equal(firstResult.Record!.SwVersion + 1, next.Record!.SwVersion);
        }
        finally { File.Delete(first); File.Delete(third); }
    }

    /// <summary>Папки ОПЦ и её основы не сталкиваются, хотя номер версии у них теперь ОДИН И ТОТ ЖЕ:
    /// имя папки ОПЦ собрано из номера заявки и серийника шкафа (HierarchyService.FwPath). Проверка
    /// стоит именно здесь: совпадение номеров — прямое следствие правки, и «перезаписать?» на ровном
    /// месте было бы худшим из возможных её последствий.</summary>
    [Fact]
    public void Upload_OpcOnTheSameNumber_LandsInItsOwnFolder()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var first = WriteTempFile(".psl");
        var opcSrc = WriteTempFile(".psl");
        try
        {
            var baseResult = FirmwareUploadService.Upload(_db, _hierarchy, BaseRequest(first, group, subtype, mod));
            Assert.Equal(FirmwareUploadOutcome.Success, baseResult.Outcome);

            var opcRequest = BaseRequest(opcSrc, group, subtype, mod);
            opcRequest.OpcEnabled = true;
            opcRequest.CabinetSnRaw = "42";
            opcRequest.RequestNumRaw = "1312";
            var opcResult = FirmwareUploadService.Upload(_db, _hierarchy, opcRequest);

            Assert.Equal(FirmwareUploadOutcome.Success, opcResult.Outcome);
            Assert.Equal(baseResult.Record!.SwVersion, opcResult.Record!.SwVersion);
            Assert.NotEqual(baseResult.Record!.DiskPath, opcResult.Record!.DiskPath);
        }
        finally { File.Delete(first); File.Delete(opcSrc); }
    }

    /// <summary>Исполнение доезжает до записи прошивки в неизменном виде (с точностью до
    /// нормализации пробелов — см. FwExecution): на нём держится всё остальное, а потерянное молча
    /// оно снаружи выглядит как «функции нет».</summary>
    [Fact]
    public void Upload_Execution_IsStoredOnTheVersion()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.Execution = "  3 насоса  ";

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            Assert.Equal("3 насоса", result.Record!.Execution);
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Upload_FolderSource_MergeCopiesContentsAndUsesFolderName()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var srcDir = Path.Combine(Path.GetTempPath(), $"antarus_folder_src_{Guid.NewGuid():N}");
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(srcDir, "main.lfs"), "plc project");
        File.WriteAllText(Path.Combine(srcDir, "driver.dll"), "support file");
        try
        {
            var request = BaseRequest(srcDir, group, subtype, mod);

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            Assert.Equal(Path.GetFileName(srcDir), result.DestinationFilename);
            Assert.True(File.Exists(Path.Combine(result.DestinationFolder!, "main.lfs")));
            Assert.True(File.Exists(Path.Combine(result.DestinationFolder!, "driver.dll")));
        }
        finally { Directory.Delete(srcDir, recursive: true); }
    }

    [Fact]
    public void Upload_WithReservation_UsesReservedNumberAndFulfillsIt()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var reservation = _db.ReserveNextVersion(subtype.Id!.Value, mod.ControllerId, mod.HwVersion,
            group.Prefix, subtype.Prefix, "programmer1", includeDate: false);

        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.Reservation = reservation;

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            Assert.Equal(reservation.VersionRaw, result.Record!.VersionRaw);
            Assert.Empty(_db.GetActiveReservations(subtype.Id!.Value, mod.ControllerId, mod.HwVersion));
        }
        finally { File.Delete(src); }
    }

    // ── PSL / KINCO autodetection ────────────────────────────────────────────

    [Fact]
    public void AutodetectFromPsl_SyntheticSample_MatchesSeededModification()
    {
        var samplePath = Path.Combine(AppContext.BaseDirectory, "TestData", "sample_smh4.psl");
        Assert.True(File.Exists(samplePath), $"test resource missing: {samplePath}");

        var smh4 = _db.GetAllControllerModels().Single(c => c.Name == "SMH4");
        _db.AddControllerModification(smh4.Id!.Value, "SMH4-1234", 99, "test modification matching sample psl device key");
        var mods = _db.GetAllModifications();

        var result = FirmwareUploadService.AutodetectFromPsl(samplePath, mods);

        Assert.NotNull(result);
        Assert.Equal("SMH4-1234-01-2", result!.DeviceKey);
        Assert.NotNull(result.Modification);
        Assert.Equal("SMH4-1234", result.Modification!.DisplayName);
    }

    [Fact]
    public void AutodetectFromPsl_SyntheticSample_NoMatchingModification_ReturnsDeviceKeyWithNullModification()
    {
        var samplePath = Path.Combine(AppContext.BaseDirectory, "TestData", "sample_smh4.psl");
        var mods = _db.GetAllModifications(); // default catalogue has "SMH4" but not "SMH4-1234"

        var result = FirmwareUploadService.AutodetectFromPsl(samplePath, mods);

        Assert.NotNull(result);
        Assert.Equal("SMH4-1234-01-2", result!.DeviceKey);
        Assert.Null(result.Modification);
    }

    [Fact]
    public void AutodetectFromPsl_MissingFile_ReturnsNull()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"antarus_missing_{Guid.NewGuid():N}.psl");

        var result = FirmwareUploadService.AutodetectFromPsl(missing, _db.GetAllModifications());

        Assert.Null(result);
    }

    [Fact]
    public void AutodetectKinco_ReturnsSeededKincoModification()
    {
        var match = FirmwareUploadService.AutodetectKinco(_db.GetAllModifications());

        Assert.NotNull(match);
        Assert.Equal("KINCO", match!.ControllerName);
    }

    [Fact]
    public void FindModificationByPslKey_EmptyModel_ReturnsNull()
    {
        Assert.Null(FirmwareUploadService.FindModificationByPslKey("", "1234", _db.GetAllModifications()));
    }

    // ── confirmation flow (unknown extension / overwrite) ────────────────────

    [Fact]
    public void Upload_UnknownExtension_NeedsConfirmationThenSucceedsWhenConfirmed()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".xyz"); // not in the default allowed-extensions seed (psl/lfs/kpr/kpj/dpj)
        try
        {
            var request = BaseRequest(src, group, subtype, mod);

            var first = FirmwareUploadService.Upload(_db, _hierarchy, request);
            Assert.Equal(FirmwareUploadOutcome.NeedsConfirmation, first.Outcome);
            Assert.Equal(FirmwareConfirmationKind.UnknownExtension, first.ConfirmationKind);

            request.ConfirmUnknownExtension = true;
            var second = FirmwareUploadService.Upload(_db, _hierarchy, request);
            Assert.Equal(FirmwareUploadOutcome.Success, second.Outcome);
        }
        finally { File.Delete(src); }
    }

    /// <summary>Полный аналог Upload_UnknownExtension_NeedsConfirmationThenSucceedsWhenConfirmed выше,
    /// но для HMI-вложения и отдельного списка allowed_extensions_hmi (fsprj/emt/emtp/emsln по
    /// умолчанию) — проверяет, что расширение основной прошивки (.psl, разрешено) не мешает отдельной
    /// проверке HMI-файла с неразрешённым расширением.</summary>
    [Fact]
    public void Upload_UnknownHmiExtension_NeedsConfirmationThenSucceedsWhenConfirmed()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        var hmiSrc = WriteTempFile(".xyz", "hmi data"); // not in the default HMI allowed-extensions seed
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.HmiEnabled = true;
            request.HmiSourcePath = hmiSrc;

            var first = FirmwareUploadService.Upload(_db, _hierarchy, request);
            Assert.Equal(FirmwareUploadOutcome.NeedsConfirmation, first.Outcome);
            Assert.Equal(FirmwareConfirmationKind.UnknownHmiExtension, first.ConfirmationKind);

            request.ConfirmUnknownHmiExtension = true;
            var second = FirmwareUploadService.Upload(_db, _hierarchy, request);
            Assert.Equal(FirmwareUploadOutcome.Success, second.Outcome);
        }
        finally { File.Delete(src); File.Delete(hmiSrc); }
    }

    [Fact]
    public void Upload_DestinationFolderAlreadyExists_NeedsConfirmationThenOverwrites()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        // sw_version 1 is what a fresh (no active versions yet) request will compute — pre-create its
        // destination folder on disk (without a DB row) to simulate a stray/leftover folder.
        var fwv = FwVersionNumber.Build(group.Prefix, subtype.Prefix, mod.HwVersion, 1, includeDate: false);
        var dstFolder = _hierarchy.FwPath(Root, group.Name, subtype.Name, mod.ControllerName, fwv.Raw, isOpc: false);
        Directory.CreateDirectory(dstFolder);
        File.WriteAllText(Path.Combine(dstFolder, "stale.txt"), "leftover");

        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);

            var first = FirmwareUploadService.Upload(_db, _hierarchy, request);
            Assert.Equal(FirmwareUploadOutcome.NeedsConfirmation, first.Outcome);
            Assert.Equal(FirmwareConfirmationKind.OverwriteExisting, first.ConfirmationKind);

            request.ConfirmOverwriteExisting = true;
            var second = FirmwareUploadService.Upload(_db, _hierarchy, request);
            Assert.Equal(FirmwareUploadOutcome.Success, second.Outcome);
            Assert.Equal(dstFolder, second.DestinationFolder);
        }
        finally { File.Delete(src); }
    }

    // ── KeepSwVersion («Не увеличивать версию ПО (sw)») ─────────────────────────

    [Fact]
    public void KeepSwVersion_ReusesCurrentSwNumber_InsteadOfIncrementing()
    {
        var (group, subtype, mod) = SeedTgrSmh5();

        var src1 = WriteTempFile(".psl");
        FirmwareUploadResult first;
        try
        {
            var request1 = BaseRequest(src1, group, subtype, mod);
            first = FirmwareUploadService.Upload(_db, _hierarchy, request1);
            Assert.Equal(FirmwareUploadOutcome.Success, first.Outcome);
            Assert.Equal(1, first.Record!.SwVersion);
        }
        finally { File.Delete(src1); }

        var src2 = WriteTempFile(".psl");
        try
        {
            var request2 = BaseRequest(src2, group, subtype, mod);
            request2.KeepSwVersion = true;

            var second = FirmwareUploadService.Upload(_db, _hierarchy, request2);
            // IncludeDateInVersion=false (как в BaseRequest) + тот же sw ⇒ та же папка, что и у первой
            // загрузки — срабатывает уже существующая проверка "папка версии уже существует" (см.
            // KeepSwVersion_WithoutDateStamp_CollidesWithSameFolder_NeedsOverwriteConfirmation ниже,
            // где это специально проверяется). Здесь просто доводим загрузку до конца тем же путём,
            // каким это сделал бы UploadView.Upload_Click.
            if (second.Outcome == FirmwareUploadOutcome.NeedsConfirmation)
            {
                Assert.Equal(FirmwareConfirmationKind.OverwriteExisting, second.ConfirmationKind);
                request2.ConfirmOverwriteExisting = true;
                second = FirmwareUploadService.Upload(_db, _hierarchy, request2);
            }

            Assert.Equal(FirmwareUploadOutcome.Success, second.Outcome);
            // Без KeepSwVersion следующая загрузка получила бы sw=2 (см. GetNextSwVersion) — здесь
            // же обновился только приложенный файл, сама версия ПЛК осталась прежней.
            Assert.Equal(1, second.Record!.SwVersion);
        }
        finally { File.Delete(src2); }
    }

    [Fact]
    public void KeepSwVersion_FirstUploadEver_BehavesLikeNormalIncrement()
    {
        // Нечего "оставлять прежним" — версий этого шкафа ещё не было. GetLastActiveFwVersion вернёт
        // null, и код обязан упасть обратно на обычный GetNextSwVersion (даёт sw=1), а не бросить
        // исключение или записать sw=0.
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.KeepSwVersion = true;

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            Assert.Equal(1, result.Record!.SwVersion);
        }
        finally { File.Delete(src); }
    }

    /// <summary>Взаимодействие с проверкой «папка версии уже существует»: если оператор одновременно
    /// выключил «Дата/время в номере версии» И включил «Не увеличивать sw», у обеих загрузок получается
    /// БУКВАЛЬНО одинаковый version_raw — значит, тот же путь на диске, и срабатывает уже существующий
    /// механизм подтверждения перезаписи (никакого отдельного кода для этого не потребовалось).</summary>
    [Fact]
    public void KeepSwVersion_WithoutDateStamp_CollidesWithSameFolder_NeedsOverwriteConfirmation()
    {
        var (group, subtype, mod) = SeedTgrSmh5();

        var src1 = WriteTempFile(".psl");
        FirmwareUploadResult first;
        try
        {
            var request1 = BaseRequest(src1, group, subtype, mod); // IncludeDateInVersion = false в BaseRequest
            first = FirmwareUploadService.Upload(_db, _hierarchy, request1);
            Assert.Equal(FirmwareUploadOutcome.Success, first.Outcome);
        }
        finally { File.Delete(src1); }

        var src2 = WriteTempFile(".psl");
        try
        {
            var request2 = BaseRequest(src2, group, subtype, mod);
            request2.KeepSwVersion = true;

            var second = FirmwareUploadService.Upload(_db, _hierarchy, request2);
            Assert.Equal(FirmwareUploadOutcome.NeedsConfirmation, second.Outcome);
            Assert.Equal(FirmwareConfirmationKind.OverwriteExisting, second.ConfirmationKind);

            request2.ConfirmOverwriteExisting = true;
            var third = FirmwareUploadService.Upload(_db, _hierarchy, request2);
            Assert.Equal(FirmwareUploadOutcome.Success, third.Outcome);
            Assert.Equal(first.Record!.VersionRaw, third.Record!.VersionRaw);
            Assert.Equal(first.Record.SwVersion, third.Record.SwVersion);
        }
        finally { File.Delete(src2); }
    }

    [Fact]
    public void KeepSwVersion_IsIgnored_WhenAReservationIsUsed()
    {
        // Резерв уже несёт свой закреплённый номер (см. Prepare — ветка reservation берётся первой),
        // KeepSwVersion не должен его перебивать.
        var (group, subtype, mod) = SeedTgrSmh5();
        var reservation = _db.ReserveNextVersion(subtype.Id!.Value, mod.ControllerId, mod.HwVersion,
            group.Prefix, subtype.Prefix, "tester", includeDate: false);

        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.KeepSwVersion = true;
            request.Reservation = reservation;

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            Assert.Equal(reservation.VersionRaw, result.Record!.VersionRaw);
        }
        finally { File.Delete(src); }
    }

    // ── validation ────────────────────────────────────────────────────────────

    [Fact]
    public void Upload_MissingSourcePath_ReturnsValidationFailed()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var request = BaseRequest("", group, subtype, mod);

        var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

        Assert.Equal(FirmwareUploadOutcome.ValidationFailed, result.Outcome);
        Assert.Equal("Выберите файл прошивки.", result.Errors.Single());
    }

    [Fact]
    public void Upload_MissingController_ReturnsValidationFailed()
    {
        var (group, subtype, _) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, null!);
            request.Modification = null;

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.ValidationFailed, result.Outcome);
            Assert.Equal("Укажите тип шкафа, подтип и контроллер.", result.Errors.Single());
        }
        finally { File.Delete(src); }
    }

    /// <summary>Автор версии хранится ИМЕНЕМ, а не только ссылкой на локальную таблицу users:
    /// строки users в общем конфиге не ездят, и у коллеги author_id не значил бы ничего (тикет
    /// «автор прошивки — поле и показ в карточке/истории»).</summary>
    [Fact]
    public void Upload_RemembersAuthorName()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.AuthorUserName = "Иванов И.И.";

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            var stored = _db.GetFwVersionById(result.FwVersionId)!;
            Assert.Equal("Иванов И.И.", stored.AuthorName);
            Assert.NotNull(stored.AuthorId);
        }
        finally { File.Delete(src); }
    }

    /// <summary>Исходное имя файла обязано пережить загрузку: на диск он ложится переименованным в
    /// номер версии, и, кроме этого столбца, прежнее название взять потом неоткуда (тикет «исходное
    /// название прошивки сохранять и показывать»).</summary>
    [Fact]
    public void Upload_RemembersSourceFileName()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        try
        {
            var result = FirmwareUploadService.Upload(_db, _hierarchy, BaseRequest(src, group, subtype, mod));

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            var stored = _db.GetFwVersionById(result.FwVersionId)!;
            Assert.Equal(Path.GetFileName(src), stored.SourceName);
            // Имя на диске — это НОМЕР версии, а не исходное название: если они совпали, столбец
            // ничего не добавил бы и тест ничего бы не проверял.
            Assert.NotEqual(stored.SourceName, stored.Filename);
        }
        finally { File.Delete(src); }
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(" \t ", false)]
    [InlineData("", true)]
    [InlineData(" \t ", true)]
    public void Upload_ExplicitlyEmptySourceName_RejectsBeforeWriting(string sourceName, bool folder)
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        using var sourceRoot = new TempRoot();
        var src = folder ? sourceRoot.Path : WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.SourceNameOverride = sourceName;
            var filesBefore = Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Order().ToArray();

            // Форма всегда передаёт текст поля. Если человек стёр подставленное имя, нельзя
            // молча вернуть его из пути: тогда звёздочка обязательного поля ничего не означает.
            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.ValidationFailed, result.Outcome);
            Assert.Equal(FirmwareUploadService.SourceNameMissingError, Assert.Single(result.Errors));
            Assert.Empty(_db.GetAllFwVersionsWithNames());
            Assert.Equal(filesBefore, Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Order().ToArray());
        }
        finally { if (!folder) File.Delete(src); }
    }

    [Fact]
    public void Upload_SourceNameFromProgrammer_WinsOverFileNameAndIsTrimmed()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.SourceNameOverride = "  НГР_КПЧ_v12 от программиста.psl  ";

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
            var stored = _db.GetFwVersionById(result.FwVersionId)!;
            Assert.Equal("НГР_КПЧ_v12 от программиста.psl", stored.SourceName);
            Assert.NotEqual(stored.SourceName, stored.Filename);
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Upload_NoLaunchTypes_ReturnsValidationFailed()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.LaunchTypes.Clear();

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            // В бете тип пуска необязателен (FirmwareUploadService.LaunchTypeRequired), и версия
            // заводится без него; в рабочей версии правило прежнее. Тест проверяет ровно ту сборку,
            // в которой запущен, — иначе прогон с -c Beta падал бы на осознанном послаблении.
            if (FirmwareUploadService.LaunchTypeRequired)
            {
                Assert.Equal(FirmwareUploadOutcome.ValidationFailed, result.Outcome);
                Assert.Equal("Выберите хотя бы один тип пуска.", result.Errors.Single());
            }
            else
            {
                Assert.Equal(FirmwareUploadOutcome.Success, result.Outcome);
                Assert.Empty(result.Record!.LaunchTypes);
            }
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Upload_EmptyDescription_ReturnsValidationFailed()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.Description = "   ";

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.ValidationFailed, result.Outcome);
            Assert.Equal("Укажите описание изменений в этой версии.", result.Errors.Single());
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Upload_RootPathMissing_ReturnsValidationFailed()
    {
        var (group, subtype, mod) = SeedTgrSmh5();
        var src = WriteTempFile(".psl");
        try
        {
            var request = BaseRequest(src, group, subtype, mod);
            request.RootPath = Path.Combine(Root, "does-not-exist-at-all");

            var result = FirmwareUploadService.Upload(_db, _hierarchy, request);

            Assert.Equal(FirmwareUploadOutcome.ValidationFailed, result.Outcome);
            Assert.Equal("Сетевой диск недоступен. Проверьте настройки.", result.Errors.Single());
        }
        finally { File.Delete(src); }
    }
}
