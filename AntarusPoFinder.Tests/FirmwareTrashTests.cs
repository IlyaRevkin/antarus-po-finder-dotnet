using System;
using System.IO;
using System.Linq;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>Корзина прошивок — удаление с отсрочкой (docs/firmware-trash.md).
///
/// Повод — живой случай 28.12.2026: наладчик удалил рабочую версию ПЖ 2.0, папка ушла с сетевого
/// диска, надгробие разъехалось по машинам, и возвращать оказалось нечего и нечем.
///
/// Проверяется не столько «удалили и вернули» (это как раз простая часть), сколько то, ради чего всё
/// и затевалось: возврат происходит не в тот каталог, который был неделю назад, а в тот, который
/// есть сейчас. За неделю выходят новые версии, кто-то отмечает другую «текущей», кто-то заливает ту
/// же прошивку заново на то же место. Ни один из этих случаев не должен ни потерять данные, ни молча
/// перебить чужое решение.</summary>
public class FirmwareTrashTests
{
    private const string VersionRaw = "1.50.1.1.20260801_1200";

    private static (int FwId, EquipmentSubType Subtype, ControllerModification Mod, string Folder) Seed(
        Database db, HierarchyService hier, string root, string versionRaw = VersionRaw, int sw = 1)
    {
        var group = db.GetAllEquipmentGroups().First(g => g.Name == "НГР");
        var subtype = db.GetSubtypesForGroup(group.Id!.Value).First(s => s.Name == "КНС");
        var mod = db.GetAllModifications().First(m => m.ControllerName == "SMH4");

        var folder = hier.FwPath(root, group.Name, subtype.Name, mod.ControllerName, versionRaw);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "fw.psl"), "прошивка " + versionRaw);

        var id = db.AddFwVersion(new FwVersionRecord
        {
            SubtypeId = subtype.Id!.Value, ControllerId = mod.ControllerId,
            EqPrefix = group.Prefix, SubPrefix = subtype.Prefix,
            HwVersion = mod.HwVersion, SwVersion = sw, DtStr = "20260801_1200",
            VersionRaw = versionRaw, Filename = "fw.psl", DiskPath = folder,
            Description = "версия для проверки корзины", Changelog = "версия для проверки корзины",
            Status = "active", Released = true,
        });
        Assert.True(id > 0);
        return (id, subtype, mod, folder);
    }

    private static bool Visible(Database db, string versionRaw) =>
        db.GetAllFwVersionsWithNames(includeArchived: true).Any(v => v.VersionRaw == versionRaw);

    private static ImportCounts SyncAtoB(TwoMachines m, string root)
    {
        ConfigSyncService.Export(m.SvcA, root, "profileA");
        return ConfigSyncService.Apply(m.SvcB, ConfigSyncService.ConfigPathFor(root), root).Counts;
    }

    private static ImportCounts SyncBtoA(TwoMachines m, string root)
    {
        ConfigSyncService.Export(m.SvcB, root, "profileB");
        return ConfigSyncService.Apply(m.SvcA, ConfigSyncService.ConfigPathFor(root), root).Counts;
    }

    /// <summary>Что вообще значит «в корзине»: из выдач пропала сразу, как при обычном удалении, —
    /// но файлы живы, просто лежат в другом месте, и запись числится в списке корзины.</summary>
    [Fact]
    public void Trashed_LeavesListings_ButFilesSurviveInTrash()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        var seed = Seed(m.DbA, m.HierA, m.Root.Path);
        var row = m.DbA.GetFwVersionById(seed.FwId)!;

        var moved = FirmwareTrash.Move(row.SyncId, row.VersionRaw, seed.Folder, "", "ivanov", DateTime.Now, DateTime.Now.AddDays(7));
        m.DbA.TrashFwVersion(seed.FwId, DateTime.Now, 7, "ivanov", moved.TrashPath);

        Assert.False(Visible(m.DbA, VersionRaw));
        Assert.False(Directory.Exists(seed.Folder));

        var inTrash = Assert.Single(m.DbA.GetTrashedFwVersions());
        Assert.Equal("ivanov", inTrash.DeletedBy);
        Assert.True(Directory.Exists(inTrash.TrashPath));
        Assert.Contains(Directory.EnumerateFiles(inTrash.TrashPath, "*", SearchOption.AllDirectories),
            f => Path.GetFileName(f) == "fw.psl");
    }

    /// <summary>Возврат: и строка, и файлы на прежнем месте.</summary>
    [Fact]
    public void Restored_PutsRowAndFilesBack()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        var seed = Seed(m.DbA, m.HierA, m.Root.Path);
        var row = m.DbA.GetFwVersionById(seed.FwId)!;

        var moved = FirmwareTrash.Move(row.SyncId, row.VersionRaw, seed.Folder, "", "ivanov", DateTime.Now, DateTime.Now.AddDays(7));
        m.DbA.TrashFwVersion(seed.FwId, DateTime.Now, 7, "ivanov", moved.TrashPath);

        var back = FirmwareTrash.Restore(moved.TrashPath, seed.Folder, "", VersionRaw);
        m.DbA.RestoreFwVersionFromTrash(seed.FwId, DateTime.Now);

        Assert.True(back.FilesReturned);
        Assert.True(Visible(m.DbA, VersionRaw));
        Assert.Equal("прошивка " + VersionRaw, File.ReadAllText(Path.Combine(seed.Folder, "fw.psl")));
        Assert.Empty(m.DbA.GetTrashedFwVersions());
    }

    /// <summary>Главный вопрос: за неделю в корзине вышли новые версии. Вернувшаяся встаёт обратно в
    /// ряд по своему номеру и НЕ делается текущей — возврат отменяет удаление, а не переписывает
    /// историю, случившуюся после него.</summary>
    [Fact]
    public void Restored_AfterNewerVersionsArrived_DoesNotBecomeCurrent()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        var root = m.Root.Path;
        var old = Seed(m.DbA, m.HierA, root, "1.50.1.1.20260801_1200", sw: 1);
        var oldRow = m.DbA.GetFwVersionById(old.FwId)!;

        var moved = FirmwareTrash.Move(oldRow.SyncId, oldRow.VersionRaw, old.Folder, "", "ivanov", DateTime.Now, DateTime.Now.AddDays(7));
        m.DbA.TrashFwVersion(old.FwId, DateTime.Now, 7, "ivanov", moved.TrashPath);

        // Пока лежала в корзине — вышли две новые.
        Seed(m.DbA, m.HierA, root, "1.50.1.2.20260802_1200", sw: 2);
        var newest = Seed(m.DbA, m.HierA, root, "1.50.1.3.20260803_1200", sw: 3);

        FirmwareTrash.Restore(moved.TrashPath, old.Folder, "", oldRow.VersionRaw);
        var gotMark = m.DbA.RestoreFwVersionFromTrash(old.FwId, DateTime.Now);

        Assert.True(Visible(m.DbA, "1.50.1.1.20260801_1200"));
        Assert.False(gotMark);
        Assert.False(m.DbA.GetFwVersionById(old.FwId)!.ManualCurrent);
        // Самая свежая по номеру так и осталась самой свежей — порядок возврат не трогал.
        Assert.True(m.DbA.GetFwVersionById(newest.FwId)!.SwVersion >
                    m.DbA.GetFwVersionById(old.FwId)!.SwVersion);
    }

    /// <summary>На удалённой стояла ручная отметка «текущая», и за неделю её отдали другой версии.
    /// Возврат отметку НЕ отбирает: в группе она может быть одна, и перебивать чужое, уже принятое
    /// решение молча — хуже, чем вернуть версию без отметки.</summary>
    [Fact]
    public void Restored_DoesNotTakeManualCurrentBackFromAnother()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        var root = m.Root.Path;
        var old = Seed(m.DbA, m.HierA, root, "1.50.1.1.20260801_1200", sw: 1);
        var other = Seed(m.DbA, m.HierA, root, "1.50.1.2.20260802_1200", sw: 2);

        Assert.True(m.DbA.SetFwVersionManualCurrent(old.FwId));
        var oldRow = m.DbA.GetFwVersionById(old.FwId)!;

        var moved = FirmwareTrash.Move(oldRow.SyncId, oldRow.VersionRaw, old.Folder, "", "ivanov", DateTime.Now, DateTime.Now.AddDays(7));
        m.DbA.TrashFwVersion(old.FwId, DateTime.Now, 7, "ivanov", moved.TrashPath);

        // Пока лежала в корзине — текущей отметили соседку.
        Assert.True(m.DbA.SetFwVersionManualCurrent(other.FwId));

        FirmwareTrash.Restore(moved.TrashPath, old.Folder, "", oldRow.VersionRaw);
        var gotMark = m.DbA.RestoreFwVersionFromTrash(old.FwId, DateTime.Now);

        Assert.False(gotMark);
        Assert.True(m.DbA.GetFwVersionById(other.FwId)!.ManualCurrent);
        Assert.False(m.DbA.GetFwVersionById(old.FwId)!.ManualCurrent);
    }

    /// <summary>А если отметку за это время никто себе не забрал — она возвращается вместе с
    /// версией. Иначе «вернули как было» означало бы «вернули, но хуже».</summary>
    [Fact]
    public void Restored_TakesManualCurrentBack_WhenNobodyElseClaimedIt()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        var seed = Seed(m.DbA, m.HierA, m.Root.Path);
        Assert.True(m.DbA.SetFwVersionManualCurrent(seed.FwId));
        var row = m.DbA.GetFwVersionById(seed.FwId)!;

        var moved = FirmwareTrash.Move(row.SyncId, row.VersionRaw, seed.Folder, "", "ivanov", DateTime.Now, DateTime.Now.AddDays(7));
        m.DbA.TrashFwVersion(seed.FwId, DateTime.Now, 7, "ivanov", moved.TrashPath);
        Assert.False(m.DbA.GetFwVersionById(seed.FwId)!.ManualCurrent);

        FirmwareTrash.Restore(moved.TrashPath, seed.Folder, "", row.VersionRaw);
        Assert.True(m.DbA.RestoreFwVersionFromTrash(seed.FwId, DateTime.Now));
        Assert.True(m.DbA.GetFwVersionById(seed.FwId)!.ManualCurrent);
    }

    /// <summary>Самый вероятный способ наступить на грабли: пока версия лежала в корзине, ту же
    /// прошивку залили заново — на тот же путь. Файлы из корзины НЕ подменяют собой свежие: это
    /// чужая новая работа. Запись оживает, файлы остаются в корзине, причина отдаётся словами.</summary>
    [Fact]
    public void Restore_RefusesToOverwriteFolderTakenByAnother()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        var seed = Seed(m.DbA, m.HierA, m.Root.Path);
        var row = m.DbA.GetFwVersionById(seed.FwId)!;

        var moved = FirmwareTrash.Move(row.SyncId, row.VersionRaw, seed.Folder, "", "ivanov", DateTime.Now, DateTime.Now.AddDays(7));
        m.DbA.TrashFwVersion(seed.FwId, DateTime.Now, 7, "ivanov", moved.TrashPath);

        // Ту же прошивку залили заново на то же место.
        Directory.CreateDirectory(seed.Folder);
        File.WriteAllText(Path.Combine(seed.Folder, "fw.psl"), "СВЕЖАЯ ЗАЛИВКА");

        var back = FirmwareTrash.Restore(moved.TrashPath, seed.Folder, "", row.VersionRaw);

        Assert.False(back.FilesReturned);
        Assert.Equal("на прежнем пути уже лежит папка", back.Reason);
        Assert.Equal("СВЕЖАЯ ЗАЛИВКА", File.ReadAllText(Path.Combine(seed.Folder, "fw.psl")));
        Assert.True(Directory.Exists(moved.TrashPath));
    }

    /// <summary>Возврат идемпотентен: файлы уже вернула соседняя машина (диск-то общий) — вторая
    /// попытка ничего не ломает и не считается ошибкой.</summary>
    [Fact]
    public void Restore_IsIdempotent_WhenTrashAlreadyEmptied()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        var seed = Seed(m.DbA, m.HierA, m.Root.Path);
        var row = m.DbA.GetFwVersionById(seed.FwId)!;

        var moved = FirmwareTrash.Move(row.SyncId, row.VersionRaw, seed.Folder, "", "ivanov", DateTime.Now, DateTime.Now.AddDays(7));
        Assert.True(FirmwareTrash.Restore(moved.TrashPath, seed.Folder, "", row.VersionRaw).FilesReturned);

        var second = FirmwareTrash.Restore(moved.TrashPath, seed.Folder, "", row.VersionRaw);
        Assert.False(second.FilesReturned);
        Assert.Empty(second.Warnings);
        Assert.True(File.Exists(Path.Combine(seed.Folder, "fw.psl")));
    }

    /// <summary>Срок вышел — стираем совсем, и надгробие снова становится вечным.</summary>
    [Fact]
    public void Sweep_PurgesAfterDeadline()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        var seed = Seed(m.DbA, m.HierA, m.Root.Path);
        var row = m.DbA.GetFwVersionById(seed.FwId)!;

        var deletedAt = DateTime.Now.AddDays(-8);
        var moved = FirmwareTrash.Move(row.SyncId, row.VersionRaw, seed.Folder, "", "ivanov", deletedAt, deletedAt.AddDays(7));
        m.DbA.TrashFwVersion(seed.FwId, deletedAt, 7, "ivanov", moved.TrashPath);

        var result = FirmwareTrashCleanup.Sweep(m.DbA, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            DateTime.Now, sharedConfigConfigured: true);

        Assert.Equal(1, result.Purged);
        Assert.False(Directory.Exists(moved.TrashPath));
        Assert.Empty(m.DbA.GetTrashedFwVersions());
        Assert.False(Visible(m.DbA, VersionRaw));
    }

    /// <summary>И то, ради чего уборка вообще спрашивает про синхронизацию. Машина, давно не
    /// читавшая общий конфиг, НЕ стирает: пока она молчала, версию могли вернуть на соседней, и
    /// возврат приедет к файлам, которых уже нет. Ждать дешевле, чем стирать чужое решение.</summary>
    [Fact]
    public void Sweep_PostponesWhenMachineHasNotSyncedRecently()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        var seed = Seed(m.DbA, m.HierA, m.Root.Path);
        var row = m.DbA.GetFwVersionById(seed.FwId)!;

        var deletedAt = DateTime.Now.AddDays(-8);
        var moved = FirmwareTrash.Move(row.SyncId, row.VersionRaw, seed.Folder, "", "ivanov", deletedAt, deletedAt.AddDays(7));
        m.DbA.TrashFwVersion(seed.FwId, deletedAt, 7, "ivanov", moved.TrashPath);

        var stale = DateTime.Now.AddDays(-5).ToString("yyyy-MM-dd HH:mm:ss");
        var result = FirmwareTrashCleanup.Sweep(m.DbA, stale, DateTime.Now, sharedConfigConfigured: true);

        Assert.Equal(0, result.Purged);
        Assert.Equal(1, result.Postponed);
        Assert.True(Directory.Exists(moved.TrashPath));
    }

    /// <summary>Одиночная установка без общего конфига стирает по сроку без оглядки: там нет второй
    /// машины, с которой можно разойтись, и вечная корзина была бы ничем не оправдана.</summary>
    [Fact]
    public void Sweep_PurgesOnStandaloneMachine_EvenWithoutSyncHistory()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        var seed = Seed(m.DbA, m.HierA, m.Root.Path);
        var row = m.DbA.GetFwVersionById(seed.FwId)!;

        var deletedAt = DateTime.Now.AddDays(-8);
        var moved = FirmwareTrash.Move(row.SyncId, row.VersionRaw, seed.Folder, "", "ivanov", deletedAt, deletedAt.AddDays(7));
        m.DbA.TrashFwVersion(seed.FwId, deletedAt, 7, "ivanov", moved.TrashPath);

        var result = FirmwareTrashCleanup.Sweep(m.DbA, "", DateTime.Now, sharedConfigConfigured: false);
        Assert.Equal(1, result.Purged);
    }

    /// <summary>Удаление с отсрочкой доезжает до второй машины — и там тоже как КОРЗИНА, а не как
    /// снос: иначе отсрочку отменяли бы явочным порядком, по машине за раз.</summary>
    [Fact]
    public void Trash_TravelsToOtherMachine_AsTrash()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        var root = m.Root.Path;
        var seed = Seed(m.DbA, m.HierA, root);
        SyncAtoB(m, root);
        Assert.True(Visible(m.DbB, VersionRaw));

        var row = m.DbA.GetFwVersionById(seed.FwId)!;
        var moved = FirmwareTrash.Move(row.SyncId, row.VersionRaw, seed.Folder, "", "ivanov", DateTime.Now, DateTime.Now.AddDays(7));
        m.DbA.TrashFwVersion(seed.FwId, DateTime.Now, 7, "ivanov", moved.TrashPath);

        SyncAtoB(m, root);

        Assert.False(Visible(m.DbB, VersionRaw));
        var onB = Assert.Single(m.DbB.GetTrashedFwVersions());
        Assert.Equal(VersionRaw, onB.DisplayVersion);
        // Файлы на общем диске унесла машина A — у B в корзине их и не должно быть, но срок возврата
        // она обязана знать: именно он решает, можно ли ещё вернуть.
        Assert.False(string.IsNullOrEmpty(onB.PurgeAfter));
    }

    /// <summary>Вся затея целиком: удалили на одной машине, вернули на другой — и возврат доезжает
    /// обратно. Раньше это было невозможно в принципе: надгробие считалось вечным, и приехавшая
    /// «живая» строка молча отбрасывалась.</summary>
    [Fact]
    public void Restore_TravelsBackToTheMachineThatDeleted()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        var root = m.Root.Path;
        var seed = Seed(m.DbA, m.HierA, root);
        SyncAtoB(m, root);

        var row = m.DbA.GetFwVersionById(seed.FwId)!;
        var moved = FirmwareTrash.Move(row.SyncId, row.VersionRaw, seed.Folder, "", "ivanov", DateTime.Now, DateTime.Now.AddDays(7));
        m.DbA.TrashFwVersion(seed.FwId, DateTime.Now, 7, "ivanov", moved.TrashPath);
        SyncAtoB(m, root);
        Assert.False(Visible(m.DbB, VersionRaw));

        // На B спохватились и вернули.
        var onB = Assert.Single(m.DbB.GetTrashedFwVersions());
        FirmwareTrash.Restore(moved.TrashPath, onB.DiskPath, "", VersionRaw);
        m.DbB.RestoreFwVersionFromTrash(onB.Id, DateTime.Now.AddMinutes(1));
        Assert.True(Visible(m.DbB, VersionRaw));

        var counts = SyncBtoA(m, root);

        Assert.True(Visible(m.DbA, VersionRaw));
        Assert.Equal(1, counts.FwVersionsRestored);
        Assert.Empty(m.DbA.GetTrashedFwVersions());
    }

    /// <summary>Обратная совместимость, без которой всё остальное не имеет права существовать: у
    /// строк, удалённых ДО корзины, надгробие остаётся ВЕЧНЫМ. Там нет ни срока, ни файлов, и
    /// приехавшая «живая» строка с машины, которая про удаление ещё не знает, не должна её
    /// воскрешать — именно от этого правило когда-то и завели.</summary>
    [Fact]
    public void OldTombstoneWithoutTrash_StillNeverRevives()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        var root = m.Root.Path;
        var seed = Seed(m.DbA, m.HierA, root);
        SyncAtoB(m, root);

        // B удалила по-старому: надгробие без срока.
        var onB = m.DbB.GetAllFwVersionsWithNames(includeArchived: true).Single(v => v.VersionRaw == VersionRaw);
        m.DbB.TombstoneFwVersion(onB.Id!.Value);
        Assert.False(Visible(m.DbB, VersionRaw));

        // A про удаление не знает и присылает строку живой.
        SyncAtoB(m, root);

        Assert.False(Visible(m.DbB, VersionRaw));
    }

    /// <summary>И то же самое после окончательного стирания: вернуть уже нечего, и чужой устаревший
    /// снимок не должен заводить запись заново.</summary>
    [Fact]
    public void PurgedVersion_NeverRevives()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        var root = m.Root.Path;
        var seed = Seed(m.DbA, m.HierA, root);
        SyncAtoB(m, root);

        var onB = m.DbB.GetAllFwVersionsWithNames(includeArchived: true).Single(v => v.VersionRaw == VersionRaw);
        m.DbB.TrashFwVersion(onB.Id!.Value, DateTime.Now.AddDays(-8), 7, "ivanov", "");
        m.DbB.PurgeTrashedFwVersion(onB.Id!.Value, DateTime.Now);

        SyncAtoB(m, root);

        Assert.False(Visible(m.DbB, VersionRaw));
        Assert.Empty(m.DbB.GetTrashedFwVersions());
    }

    /// <summary>Срок ноль дней — прежнее поведение целиком. Настройка существует именно для этого:
    /// кому отсрочка мешает, тот её выключает, а не обходит стороной.</summary>
    [Fact]
    public void ZeroDays_MeansImmediateAndIrreversible()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        m.CfgA.SetFirmwareTrashDays(0);
        Assert.Equal(0, m.CfgA.FirmwareTrashDays());

        var seed = Seed(m.DbA, m.HierA, m.Root.Path);
        m.DbA.TombstoneFwVersion(seed.FwId);

        Assert.False(Visible(m.DbA, VersionRaw));
        Assert.Empty(m.DbA.GetTrashedFwVersions());
    }
}
