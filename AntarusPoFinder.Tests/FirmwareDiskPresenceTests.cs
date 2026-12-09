using System.IO;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>Жалоба: «выбрал фильтр — найдено 0 и приписка “скрыто отсутствующих на диске”, но
/// прошивка на диске есть и hw я переименовал». Причина — папку версии переименовали на диске
/// (откат дописал «_ОТКАТАНО», правка hw сменила имя), а disk_path в базе остался прежним: точной
/// папки по нему нет, и версию без локальной копии прятали как «удалённую». Файлы при этом лежат
/// рядом, под соседним именем с тем же номером версии — FirmwareDiskPresence обязана это увидеть.</summary>
public class FirmwareDiskPresenceTests
{
    private static string CtrlDir(TempRoot root) =>
        Path.Combine(root.Path, "ПО", "ПЖ", "КПЧ", "SMH4");

    private static string SeedVersionFolder(TempRoot root, string folderName)
    {
        var dir = Path.Combine(CtrlDir(root), folderName);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "fw.psl"), "x");
        return dir;
    }

    [Fact]
    public void ExactFolderWithFiles_IsPresent()
    {
        using var root = new TempRoot();
        var raw = "1.1.4.36.20260716_0848";
        var dir = SeedVersionFolder(root, raw);

        Assert.Equal(FirmwareDiskPresence.VersionDiskState.Present, FirmwareDiskPresence.VersionPresentOnDisk(dir, raw));
    }

    [Fact]
    public void RolledBackRename_ExactPathMissing_ButSiblingWithSameNumberIsPresent()
    {
        using var root = new TempRoot();
        var raw = "1.1.4.38.20260716_1814";
        // На диске папку переименовали при откате; disk_path в базе указывает на прежнее имя.
        SeedVersionFolder(root, raw + "_ОТКАТАНО");
        var stalePath = Path.Combine(CtrlDir(root), raw);

        Assert.False(Directory.Exists(stalePath));
        Assert.Equal(FirmwareDiskPresence.VersionDiskState.Present, FirmwareDiskPresence.VersionPresentOnDisk(stalePath, raw));
    }

    [Fact]
    public void ReDatedRename_SameHwSw_DifferentDate_IsPresent()
    {
        using var root = new TempRoot();
        // Перезалили ту же версию с другой датой — номер (eq.sub.hw.sw) тот же.
        SeedVersionFolder(root, "1.1.4.38.20260801_0900");
        var stalePath = Path.Combine(CtrlDir(root), "1.1.4.38.20260716_1814");

        Assert.Equal(FirmwareDiskPresence.VersionDiskState.Present, FirmwareDiskPresence.VersionPresentOnDisk(stalePath, "1.1.4.38.20260716_1814"));
    }

    [Fact]
    public void GenuinelyDeleted_ControllerFolderExists_NoMatchingSibling_IsAbsent()
    {
        using var root = new TempRoot();
        // В папке контроллера есть другие версии, но именно этой (с её номером) — нет.
        SeedVersionFolder(root, "1.1.4.40.20260801_0900");
        var deleted = Path.Combine(CtrlDir(root), "1.1.4.99.20260101_0000");

        Assert.Equal(FirmwareDiskPresence.VersionDiskState.Absent, FirmwareDiskPresence.VersionPresentOnDisk(deleted, "1.1.4.99.20260101_0000"));
    }

    [Fact]
    public void RenamedHw_SameBuildStamp_IsPresent()
    {
        using var root = new TempRoot();
        // hw переписали прямо на диске (1.1.4 → 1.1.5), а метку даты-времени сборки не трогали —
        // это ТА ЖЕ сборка под другим именем, файлы на месте. Прятать её нельзя: ровно жалоба
        // «прошивка есть на диске и hw я переименовал, а поиск её не находит».
        SeedVersionFolder(root, "1.1.5.38.20260716_1814");
        var stalePath = Path.Combine(CtrlDir(root), "1.1.4.38.20260716_1814");

        Assert.Equal(FirmwareDiskPresence.VersionDiskState.Present, FirmwareDiskPresence.VersionPresentOnDisk(stalePath, "1.1.4.38.20260716_1814"));
    }

    [Fact]
    public void DifferentHwAndDate_DoesNotCountAsThisVersion()
    {
        using var root = new TempRoot();
        // Другой hw И другая дата-время — это ДРУГАЯ сборка, а не переименованная наша: за нашу
        // версию её выдавать нельзя (иначе настоящее удаление маскировалось бы чужой прошивкой).
        SeedVersionFolder(root, "1.1.5.38.20260801_0900");
        var stalePath = Path.Combine(CtrlDir(root), "1.1.4.38.20260716_1814");

        Assert.Equal(FirmwareDiskPresence.VersionDiskState.Absent, FirmwareDiskPresence.VersionPresentOnDisk(stalePath, "1.1.4.38.20260716_1814"));
    }

    [Fact]
    public void MatchingSiblingButEmpty_IsNotCountedAsPresent()
    {
        using var root = new TempRoot();
        // Папку той же версии оставили, но пустой — файлов нет, показывать нечего.
        Directory.CreateDirectory(Path.Combine(CtrlDir(root), "1.1.4.38.20260716_1814_ОТКАТАНО"));
        var stalePath = Path.Combine(CtrlDir(root), "1.1.4.38.20260716_1814");

        Assert.Equal(FirmwareDiskPresence.VersionDiskState.Absent, FirmwareDiskPresence.VersionPresentOnDisk(stalePath, "1.1.4.38.20260716_1814"));
    }

    [Fact]
    public void ControllerFolderMissing_IsAbsent()
    {
        using var root = new TempRoot();
        var stalePath = Path.Combine(CtrlDir(root), "1.1.4.38.20260716_1814");

        Assert.Equal(FirmwareDiskPresence.VersionDiskState.Absent, FirmwareDiskPresence.VersionPresentOnDisk(stalePath, "1.1.4.38.20260716_1814"));
    }

    [Fact]
    public void EmptyFirmwareDir_IsAbsent()
    {
        Assert.Equal(FirmwareDiskPresence.VersionDiskState.Absent, FirmwareDiskPresence.VersionPresentOnDisk("", "1.1.4.38.20260716_1814"));
        Assert.Equal(FirmwareDiskPresence.VersionDiskState.Absent, FirmwareDiskPresence.VersionPresentOnDisk(null, "1.1.4.38.20260716_1814"));
    }

    // ── ResolveVersionDir: РЕАЛЬНАЯ папка для открытия/копирования ─────────────
    // Отдельно от «есть/нет»: открытие/синхра/обход должны идти на ту же переименованную папку, что
    // видит показ карточки. Раньше они шли по точному disk_path вслепую — отсюда залипшая «локальная
    // копия устарела, обновляем», «папка …\version не найдена» и не открывающийся ПЛК на живой прошивке.

    [Fact]
    public void Resolve_ExactFolderExists_ReturnsIt()
    {
        using var root = new TempRoot();
        var raw = "1.1.4.36.20260716_0848";
        var dir = SeedVersionFolder(root, raw);

        Assert.Equal(dir, FirmwareDiskPresence.ResolveVersionDir(dir, raw));
    }

    [Fact]
    public void Resolve_ExactMissing_ReturnsRenamedSiblingSameNumber()
    {
        using var root = new TempRoot();
        var raw = "1.1.4.38.20260716_1814";
        var real = SeedVersionFolder(root, raw + "_ОТКАТАНО");
        var stalePath = Path.Combine(CtrlDir(root), raw);

        Assert.Equal(real, FirmwareDiskPresence.ResolveVersionDir(stalePath, raw));
    }

    [Fact]
    public void Resolve_ExactMissing_ReturnsSiblingSameBuildStamp()
    {
        using var root = new TempRoot();
        // hw переписали на диске, метку сборки не трогали — та же сборка под другим именем.
        var real = SeedVersionFolder(root, "1.1.5.38.20260716_1814");
        var stalePath = Path.Combine(CtrlDir(root), "1.1.4.38.20260716_1814");

        Assert.Equal(real, FirmwareDiskPresence.ResolveVersionDir(stalePath, "1.1.4.38.20260716_1814"));
    }

    /// <summary>Соседняя сборка не должна подменять запрошенную, даже когда её имя идёт
    /// по алфавиту РАНЬШЕ. Прежний код брал первую подходящую папку по порядку обхода каталога,
    /// а Windows отдаёт их по алфавиту — поэтому «не та» сборка с меньшим номером выигрывала
    /// молча, и наладчик увозил комплект от чужой сборки под именем нужной. Условие совпадения
    /// было «номер ИЛИ дата», и обе папки ему удовлетворяли.</summary>
    [Fact]
    public void Resolve_SiblingSortedFirst_DoesNotWinOverRequestedBuild()
    {
        var requested = "1.1.4.38.20260801_0900";
        var requestedFolder = requested + "_RENAMED";
        var wrongBuild = "1.1.4.38.20260716_1814";

        using var root = new TempRoot();
        var stalePath = Path.Combine(CtrlDir(root), requested);
        SeedVersionFolder(root, wrongBuild);
        SeedVersionFolder(root, requestedFolder);

        Assert.Equal(
            Path.Combine(CtrlDir(root), requestedFolder),
            FirmwareDiskPresence.ResolveVersionDir(stalePath, requested));
    }

    [Fact]
    public void Resolve_TwoSameHardwareBuilds_PrefersRequestedStampRegardlessOfCreationOrder()
    {
        var requested = "1.1.4.38.20260716_1814";
        var requestedFolder = requested + "_RENAMED";
        var other = "1.1.4.38.20260801_0900";

        foreach (var order in new[] { new[] { requestedFolder, other }, new[] { other, requestedFolder } })
        {
            using var root = new TempRoot();
            var stalePath = Path.Combine(CtrlDir(root), requested);
            foreach (var folder in order)
                SeedVersionFolder(root, folder);

            Assert.Equal(
                Path.Combine(CtrlDir(root), requestedFolder),
                FirmwareDiskPresence.ResolveVersionDir(stalePath, requested));
        }
    }

    [Fact]
    public void Resolve_GenuinelyDeleted_ReturnsNull()
    {
        using var root = new TempRoot();
        SeedVersionFolder(root, "1.1.4.40.20260801_0900");
        var deleted = Path.Combine(CtrlDir(root), "1.1.4.99.20260101_0000");

        Assert.Null(FirmwareDiskPresence.ResolveVersionDir(deleted, "1.1.4.99.20260101_0000"));
    }

    [Fact]
    public void Resolve_EmptyOrNull_ReturnsNull()
    {
        Assert.Null(FirmwareDiskPresence.ResolveVersionDir("", "1.1.4.38.20260716_1814"));
        Assert.Null(FirmwareDiskPresence.ResolveVersionDir(null, "1.1.4.38.20260716_1814"));
    }
}
