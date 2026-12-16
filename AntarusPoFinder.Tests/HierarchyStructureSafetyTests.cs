using System;
using System.IO;
using System.Linq;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

// Только Core и изолированные временные папки: ни WPF, ни настроенный сетевой диск не нужны.
public sealed class HierarchyStructureSafetyTests : IDisposable
{
    private readonly TempRoot _root = new();
    private readonly TempDb _dbFile = new();
    private readonly Database _db;
    private readonly HierarchyService _hierarchy;

    public HierarchyStructureSafetyTests()
    {
        _db = new Database(_dbFile.Path);
        _hierarchy = new HierarchyService(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        _dbFile.Dispose();
        _root.Dispose();
    }

    [Theory]
    [InlineData("ПО", false)]
    [InlineData("Параметры", false)]
    [InlineData("ПО", true)]
    [InlineData("Параметры", true)]
    public void StructureCheck_LeavesUnknownBranchInPlaceAndReportsIt(string section, bool splitPhases)
    {
        var source = CreateBranch(section, "Новая ветка");
        var before = Tree(source);

        var result = splitPhases
            ? HierarchyService.ApplyStructurePlan(_hierarchy.PlanStructure(_root.Path))
            : _hierarchy.EnsureStructure(_root.Path);

        Assert.True(result.Ok, string.Join("\n", result.Errors));
        Assert.True(result.CreatedCount > 0);
        Assert.Equal(before, Tree(source));
        var entry = Assert.Single(result.UnknownItems);
        Assert.Equal(new UnknownEntry(source, "Новая ветка", "dir", section), entry);
        Assert.False(Directory.Exists(Destination(section, entry.Name)));
        // Тот же элемент попадёт в уже существующий периодический скан для UnknownEquipment.
        Assert.Contains(entry, _hierarchy.ScanUnknownFiles(_root.Path));

        var again = _hierarchy.EnsureStructure(_root.Path);
        Assert.Equal(entry, Assert.Single(again.UnknownItems));
        Assert.Equal(before, Tree(source));
    }

    [Theory]
    [InlineData("ПО")]
    [InlineData("Параметры")]
    public void ExplicitMove_ExecutesExactPlanWithEntireContents(string section)
    {
        var source = CreateBranch(section, "Новая ветка");
        var before = Tree(source);
        var scan = HierarchyService.FindUnknownTopLevel(_root.Path, _hierarchy.SnapshotNames());
        Assert.Empty(scan.Errors);
        var plan = HierarchyService.PlanUnknownMoves(_root.Path, scan.Entries);
        var move = Assert.Single(plan);
        Assert.Equal(source, move.Entry.Path);
        Assert.Equal(Destination(section, "Новая ветка"), move.Destination);
        Assert.True(Directory.Exists(source));
        // Подготовка плана ничего не создаёт, в том числе саму папку «Неизвестное».
        Assert.False(Directory.Exists(Path.GetDirectoryName(move.Destination)));

        var result = HierarchyService.ApplyUnknownMoves(plan);

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.Moved);
        Assert.Equal(move.Destination, Assert.Single(result.MovedPaths));
        Assert.False(Directory.Exists(source));
        Assert.Equal(before, Tree(move.Destination));
    }

    [Theory]
    [InlineData("ПО", false)]
    [InlineData("ПО", true)]
    [InlineData("Параметры", false)]
    [InlineData("Параметры", true)]
    public void ExplicitMove_DestinationAppearingAfterPlanIsAnErrorAndPreservesBothSides(string section, bool destinationIsFile)
    {
        var source = CreateBranch(section, "Конфликт");
        var before = Tree(source);
        var scan = HierarchyService.FindUnknownTopLevel(_root.Path, _hierarchy.SnapshotNames());
        var plan = HierarchyService.PlanUnknownMoves(_root.Path, scan.Entries);
        var destination = Assert.Single(plan).Destination;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (destinationIsFile) File.WriteAllText(destination, "existing data");
        else
        {
            Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(destination, "existing.txt"), "existing data");
        }

        var result = HierarchyService.ApplyUnknownMoves(plan);

        Assert.Equal(0, result.Moved);
        Assert.Empty(result.MovedPaths);
        var error = Assert.Single(result.Errors);
        Assert.Contains(source, error);
        Assert.Contains(destination, error);
        Assert.Contains("уже существует", error);
        Assert.Equal(before, Tree(source));
        Assert.Equal("existing data", File.ReadAllText(destinationIsFile ? destination : Path.Combine(destination, "existing.txt")));
        if (!destinationIsFile) Assert.Single(Directory.EnumerateFileSystemEntries(destination));
        Assert.False(Directory.Exists(destination + "_1"));
        Assert.False(File.Exists(destination + "_1"));
    }

    [Theory]
    [InlineData("ПО")]
    [InlineData("Параметры")]
    public void ExplicitMove_AlsoPreservesUnknownFileBytes(string section)
    {
        var source = Path.Combine(_root.Path, section, "unknown.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        byte[] bytes = { 0, 255, 17, 128 };
        File.WriteAllBytes(source, bytes);

        var result = _hierarchy.CollectUnknowns(_root.Path);

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.Moved);
        Assert.False(File.Exists(source));
        Assert.Equal(bytes, File.ReadAllBytes(Destination(section, "unknown.bin")));
    }

    [Theory]
    [InlineData("ПО")]
    [InlineData("Параметры")]
    public void KnownNames_AreUntouchedByStructureCheckAndBothExplicitCollectionOverloads(string section)
    {
        // Кириллица и другой регистр тоже считаются знакомыми.
        var known = CreateBranch(section, "взу");
        var marker = File.ReadAllBytes(Path.Combine(known, "nested", "data.bin"));
        CreateBranch(section, "Чужое");

        var structure = _hierarchy.EnsureStructure(_root.Path);
        Assert.DoesNotContain(structure.UnknownItems, entry => entry.Path == known);
        var first = _hierarchy.CollectUnknowns(_root.Path);
        Assert.Empty(first.Errors);
        Assert.Equal(1, first.Moved);
        CreateBranch(section, "Ещё чужое");
        var second = HierarchyService.CollectUnknowns(_root.Path, _hierarchy.SnapshotNames());
        Assert.Empty(second.Errors);
        Assert.Equal(1, second.Moved);

        Assert.True(Directory.Exists(known));
        Assert.Equal(marker, File.ReadAllBytes(Path.Combine(known, "nested", "data.bin")));
        Assert.False(Directory.Exists(Destination(section, "взу")));
        // Сами служебные папки «Неизвестное» и их содержимое повторно не собираются.
        Assert.Empty(_hierarchy.CollectUnknowns(_root.Path).MovedPaths);
    }

    [Fact]
    public void ExplicitCollection_ReportsConflictButStillMovesIndependentBranch()
    {
        var source = CreateBranch("ПО", "Занято");
        var before = Tree(source);
        var destination = Destination("ПО", "Занято");
        Directory.CreateDirectory(destination);
        var other = CreateBranch("Параметры", "Свободно");
        var otherBefore = Tree(other);

        var result = _hierarchy.CollectUnknowns(_root.Path);

        Assert.Single(result.Errors);
        Assert.Equal(1, result.Moved);
        Assert.Equal(before, Tree(source));
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
        Assert.False(Directory.Exists(other));
        Assert.Equal(otherBefore, Tree(Destination("Параметры", "Свободно")));
    }

    [Fact]
    public void NamedDeletion_StillMovesOnlyRequestedTopLevelBranchesWithLegacySuffixes()
    {
        var po = CreateBranch("ПО", "Удалённый тип");
        var parameters = CreateBranch("Параметры", "Удалённый тип");
        var poBefore = Tree(po);
        var parametersBefore = Tree(parameters);
        var unrelated = CreateBranch("ПО", "Другая новая ветка");
        var unrelatedBefore = Tree(unrelated);
        var existing = Destination("ПО", "Удалённый тип");
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing, "old.txt"), "previously moved");

        // Та же цепочка, что в SettingsView.MoveDeletedFolder, уже после подтверждения удаления.
        _hierarchy.EnsureStructure(_root.Path);
        var result = _hierarchy.MoveNamedFolders(_root.Path, "Удалённый тип");

        Assert.Empty(result.Errors);
        Assert.Equal(2, result.Moved);
        Assert.False(Directory.Exists(po));
        Assert.False(Directory.Exists(parameters));
        Assert.Equal(poBefore, Tree(existing + "_1"));
        Assert.Equal(parametersBefore, Tree(Destination("Параметры", "Удалённый тип")));
        Assert.Equal("previously moved", File.ReadAllText(Path.Combine(existing, "old.txt")));
        Assert.Equal(unrelatedBefore, Tree(unrelated));
    }

    [Fact]
    public void NamedDeletion_DoesNotMoveKnownTopLevelBranches()
    {
        var po = CreateBranch("ПО", "ВЗУ");
        var parameters = CreateBranch("Параметры", "ВЗУ");
        var poBefore = Tree(po);
        var parametersBefore = Tree(parameters);

        var result = _hierarchy.MoveNamedFolders(_root.Path, "ВЗУ");

        Assert.Empty(result.Errors);
        Assert.Equal(0, result.Moved);
        Assert.Equal(poBefore, Tree(po));
        Assert.Equal(parametersBefore, Tree(parameters));
    }

    [Fact]
    public void ExplicitPlan_SameNameFromDifferentBranchesMovesOneAndReportsOther()
    {
        var first = CreateBranch("ПО", "Группа1/Одинаково");
        var second = CreateBranch("ПО", "Группа2/Одинаково");
        var secondBefore = Tree(second);
        var entries = new[]
        {
            new UnknownEntry(first, "Одинаково", "dir", "ПО"),
            new UnknownEntry(second, "Одинаково", "dir", "ПО"),
        };

        var result = HierarchyService.ApplyUnknownMoves(HierarchyService.PlanUnknownMoves(_root.Path, entries));

        Assert.Equal(1, result.Moved);
        Assert.Single(result.Errors);
        Assert.False(Directory.Exists(first));
        Assert.Equal(secondBefore, Tree(second));
        Assert.Equal(secondBefore, Tree(Destination("ПО", "Одинаково")));
    }

    private string CreateBranch(string section, string name)
    {
        var path = Path.Combine(_root.Path, section, name);
        Directory.CreateDirectory(Path.Combine(path, "nested", "empty"));
        File.WriteAllText(Path.Combine(path, "readme.txt"), "Содержимое общей ветки");
        File.WriteAllBytes(Path.Combine(path, "nested", "data.bin"), new byte[] { 0, 255, 128, 10 });
        return path;
    }

    private string Destination(string section, string name) => Path.Combine(_root.Path, section,
        section == "ПО" ? HierarchyFolders.UnknownFw : HierarchyFolders.UnknownParams, name);

    private static string[] Tree(string root) => Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(root, path) + (Directory.Exists(path)
            ? "/"
            : ":" + Convert.ToHexString(File.ReadAllBytes(path))))
        .OrderBy(path => path, StringComparer.Ordinal).ToArray();
}
