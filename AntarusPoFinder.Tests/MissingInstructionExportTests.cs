using System.Globalization;
using System.Text;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using TextFieldParser = Microsoft.VisualBasic.FileIO.TextFieldParser;

namespace AntarusPoFinder.Tests;

/// <summary>Только Core и локальные временные файлы: без WPF, БД и сети.</summary>
public class MissingInstructionExportTests
{
    private static FwVersionRecord Version(string root, bool opc = false, string subtype = "2.0")
    {
        var path = Path.Combine(root, "ПО", "ПЖ", subtype, "SMH5", "2.1.0042.0001.20260422_1348");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "firmware.psl"), "firmware");
        return new FwVersionRecord { SubtypeId = 7, GroupName = "ПЖ", SubtypeName = subtype,
            CtrlName = "SMH5", VersionRaw = "2.1.0042.0001.20260422_1348", DiskPath = path, IsOpc = opc };
    }

    private static string Put(string folder, string name, string content = "document")
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static List<MissingInstructionEntry> Collect(string root, params FwVersionRecord[] versions) =>
        MissingInstructionExport.Collect(versions, new HashSet<int>(), root);

    [Fact]
    public void HtmlBesideStub_IsExcluded_WithoutChangingSourceFiles()
    {
        using var root = new TempRoot();
        var version = Version(root.Path);
        var folder = VersionLayout.SlotFolder(version.DiskPath, HierarchyFolders.Instructions);
        Put(folder, InstructionStub.GenericFileName, "stub");
        Put(folder, "ПЖ SMH5 4.36.Х — инструкция.HTML", "<html>instruction</html>");
        var before = Snapshot(root.Path);
        Assert.Empty(Collect(root.Path, version));
        Assert.Equal(before, Snapshot(root.Path));
    }

    [Theory]
    [InlineData(".pdf", false)]
    [InlineData(".docx", false)]
    [InlineData(".txt", false)]
    [InlineData(".pdf", true)]
    [InlineData(".html", false)]
    [InlineData(".HTML", true)]
    [InlineData(".htm", false)]
    public void RealInstruction_IsExcluded_InVersionOrLegacySharedFolder(string extension, bool shared)
    {
        using var root = new TempRoot();
        var version = Version(root.Path);
        var folder = shared
            ? Path.Combine(VersionLayout.ControllerFolderOf(version.DiskPath)!, HierarchyFolders.Instructions)
            : VersionLayout.SlotFolder(version.DiskPath, HierarchyFolders.Instructions);
        Put(folder, "Руководство" + extension);
        Assert.Empty(Collect(root.Path, version));
    }

    [Fact]
    public void StoredInstruction_IsLocalizedAndExcluded()
    {
        using var root = new TempRoot();
        var version = Version(root.Path);
        var actual = Put(Path.Combine(root.Path, "ПО", "Документы"), "РЭ.pdf");
        version.InstructionsPath = actual.Replace(root.Path, @"Q:\OtherMachine");
        Assert.Empty(Collect(root.Path, version));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyStub_IsIncluded_WithoutChangingAnySourceFiles(bool stamped)
    {
        using var root = new TempRoot();
        var version = Version(root.Path);
        var folder = VersionLayout.SlotFolder(version.DiskPath, HierarchyFolders.Instructions);
        Put(folder, stamped ? InstructionNaming.Prefix + "version.pdf" : InstructionStub.GenericFileName,
            stamped ? "%PDF\n" + InstructionStub.Marker : "stub");
        var before = Snapshot(root.Path);
        var row = Assert.Single(Collect(root.Path, version));
        Assert.True(row.HasStub);
        Assert.Equal(version.DiskPath, row.VersionDirectory);
        Assert.Equal(before, Snapshot(root.Path));
    }

    [Fact]
    public void NoInstructionSubtype_IsExcluded_EvenWhenVersionFolderIsMissing()
    {
        using var root = new TempRoot();
        var version = new FwVersionRecord { SubtypeId = 7, DiskPath = Path.Combine(root.Path, "absent") };
        Assert.Empty(MissingInstructionExport.Collect(new[] { version }, new HashSet<int> { 7 }, root.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Opc_UsesSameSelectionAsOrdinaryVersion_InLegacyOpcLayout(bool hasDocument)
    {
        using var root = new TempRoot();
        var version = Version(root.Path, opc: true);
        version.DiskPath = Path.Combine(root.Path, "ПО", "ПЖ", "2.0", "ОПЦ", version.VersionRaw);
        Directory.CreateDirectory(version.DiskPath);
        if (hasDocument)
            Put(VersionLayout.SlotFolder(version.DiskPath, HierarchyFolders.Instructions), "РЭ.pdf");
        var entries = Collect(root.Path, version);
        if (hasDocument) Assert.Empty(entries);
        else Assert.True(Assert.Single(entries).Version.IsOpc);
    }

    [Fact]
    public void LinkedSubtype_UsesItsOwnDocument_AndFallsBackToOriginalForOnlyStub()
    {
        using var root = new TempRoot();
        var original = Version(root.Path);
        var linked = new FwVersionRecord { SubtypeId = 8, GroupName = "ПЖ", SubtypeName = "FD",
            CtrlName = "SMH5", DiskPath = original.DiskPath, VersionRaw = original.VersionRaw };
        var own = VersionDocFolders.OwnControllerFolderNear(linked.DiskPath, "ПЖ", "FD", "SMH5")!;
        var ownDocs = VersionDocFolders.WriteFolder(linked.DiskPath, own, HierarchyFolders.Instructions);
        Put(ownDocs, "РЭ.pdf");
        Assert.Empty(Collect(root.Path, linked));
        File.Delete(Path.Combine(ownDocs, "РЭ.pdf"));
        Put(ownDocs, InstructionStub.GenericFileName);
        Assert.Single(Collect(root.Path, linked));
        Put(VersionLayout.SlotFolder(original.DiskPath, HierarchyFolders.Instructions), "Общая.pdf");
        Assert.Empty(Collect(root.Path, linked));
    }

    [Fact]
    public void JunkShortcutsAndPreviousRevisions_AreNotInstructions()
    {
        using var root = new TempRoot();
        var version = Version(root.Path);
        var folder = VersionLayout.SlotFolder(version.DiskPath, HierarchyFolders.Instructions);
        Put(folder, "Thumbs.db");
        Put(folder, "РЭ.pdf.lnk");
        Put(Path.Combine(folder, InstructionStorage.PreviousFolderName), "Старая.pdf");
        Assert.False(Assert.Single(Collect(root.Path, version)).HasStub);
    }

    [Fact]
    public void StubInVersion_DoesNotUseUnrelatedControllerInstruction()
    {
        using var root = new TempRoot();
        var version = Version(root.Path);
        Put(VersionLayout.SlotFolder(version.DiskPath, HierarchyFolders.Instructions), InstructionStub.GenericFileName);
        Put(Path.Combine(VersionLayout.ControllerFolderOf(version.DiskPath)!, HierarchyFolders.Instructions), "Общая.pdf");
        Assert.True(Assert.Single(Collect(root.Path, version)).HasStub);
    }

    [Fact]
    public void RenamedRolledBackArchivedVersion_IsIncluded_WithActualPathAndFirmwareFolderDate()
    {
        using var root = new TempRoot();
        var version = Version(root.Path);
        var renamed = version.DiskPath + "_ОТКАТАНО";
        Directory.Move(version.DiskPath, renamed);
        var firmware = VersionLayout.FirmwareFolder(renamed);
        Directory.CreateDirectory(firmware);
        var timestamp = new DateTime(2026, 4, 22, 13, 48, 0, DateTimeKind.Local);
        Directory.SetLastWriteTime(firmware, timestamp);
        version.Status = FwStatus.RolledBack;
        version.Archived = true;
        var row = Assert.Single(Collect(root.Path, version));
        Assert.Equal(renamed, row.VersionDirectory);
        Assert.Equal(firmware, row.FirmwareDirectory);
        Assert.Equal(timestamp, row.FirmwareDirectoryModified);
    }

    [Fact]
    public void MissingVersionFolder_LandsInTableWithReason_MissingRootStillFails()
    {
        using var root = new TempRoot();
        var version = new FwVersionRecord { VersionRaw = "missing", DiskPath = Path.Combine(root.Path, "absent") };
        // Папка версии не найдена — версия всё равно в таблице, с причиной в отдельной колонке:
        // на общем диске часть путей всегда указывает мимо, и ронять на этом всю выгрузку нельзя.
        var rows = Collect(root.Path, version);
        var row = Assert.Single(rows);
        Assert.NotEqual("", row.DiskIssue);
        Assert.Contains(row.DiskIssue, MissingInstructionExport.Build(rows));
        // А вот недоступный КОРЕНЬ — другое дело: тогда не прочитано ничего и таблица была бы ложью.
        Assert.Throws<DirectoryNotFoundException>(() => Collect(Path.Combine(root.Path, "absent"), version));
    }

    [Fact]
    public void Build_IsPure_AndPreservesAllColumnsAndCsvSpecialCharacters()
    {
        var v = new FwVersionRecord { GroupName = "Тип; с разделителем", SubtypeName = "Шкаф \"А\"",
            CtrlName = "Контроллер", VersionRaw = "1.2.3.4", IsOpc = true, Archived = true,
            Released = true, Execution = "3 насоса", HwVersion = 42, RequestNum = "123", CabinetSn = "SN42",
            Description = "строка 1\r\nстрока 2", SourceName = "original.psl", AuthorName = "Автор" };
        var row = new MissingInstructionEntry(v, @"C:\nonexistent;folder", @"C:\nonexistent;folder\Прошивка",
            new DateTime(2026, 4, 22, 13, 48, 0), true);
        var text = MissingInstructionExport.Build(new[] { row });
        Assert.Contains("\"Тип; с разделителем\";\"Шкаф \"\"А\"\"\"", text);
        using var reader = new TextFieldParser(new StringReader(text));
        reader.SetDelimiters(";");
        reader.HasFieldsEnclosedInQuotes = true;
        var header = reader.ReadFields()!;
        var cells = reader.ReadFields()!;
        Assert.Equal(21, header.Length);
        Assert.Equal(new[] { v.GroupName, v.SubtypeName, v.CtrlName, v.VersionRaw, row.VersionDirectory,
            "Да", "ОПЦ", "2026-04-22 13:48:00", "Выпущена", "Да", row.FirmwareDirectory, "", v.Execution,
            "42", v.RequestNum, v.CabinetSn, v.Description, v.SourceName,
            v.AuthorName, FwStatus.Active, "Да" }, cells);
        Assert.True(reader.EndOfData);
        Assert.Single(MissingInstructionExport.Build(Array.Empty<MissingInstructionEntry>()).Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Theory]
    [InlineData(FwStatus.Active, false, "На модерации")]
    [InlineData(FwStatus.Active, true, "Выпущена")]
    [InlineData(FwStatus.RolledBack, true, FwHistoryStatus.RolledBack)]
    [InlineData(FwStatus.Disabled, false, FwHistoryStatus.Disabled)]
    [InlineData("", false, "На модерации")]
    [InlineData("future_status", true, "future_status")]
    public void Build_PreservesPublicationAndModerationState(string status, bool released, string expected)
    {
        var row = new MissingInstructionEntry(new FwVersionRecord { Status = status, Released = released }, "v", "f", DateTime.UnixEpoch, false);
        using var csv = new TextFieldParser(new StringReader(MissingInstructionExport.Build(new[] { row })));
        csv.SetDelimiters(";");
        csv.ReadFields();
        Assert.Equal(expected, csv.ReadFields()![8]);
    }

    [Fact]
    public void Write_UsesUtf8Bom_AndLeavesSourceUnchanged()
    {
        using var source = new TempRoot();
        using var output = new TempRoot();
        var version = Version(source.Path);
        var before = Snapshot(source.Path);
        var entries = Collect(source.Path, version);
        var path = MissingInstructionExport.Write(output.Path, entries, source.Path, new DateTime(2026, 4, 22));
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, File.ReadAllBytes(path).Take(3));
        Assert.Equal(MissingInstructionExport.Build(entries), File.ReadAllText(path, Encoding.UTF8));
        Assert.Equal(before, Snapshot(source.Path));
        Assert.Single(Directory.GetFiles(output.Path));
    }

    [Fact]
    public void Write_RejectsSourceAndNetworkDestinations_WithoutWriting()
    {
        using var source = new TempRoot();
        var version = Version(source.Path);
        var before = Snapshot(source.Path);
        var rows = Array.Empty<MissingInstructionEntry>();
        Assert.Throws<InvalidOperationException>(() => MissingInstructionExport.Write(source.Path, rows, source.Path, DateTime.Now));
        Assert.Throws<InvalidOperationException>(() => MissingInstructionExport.Write(version.DiskPath, rows, source.Path, DateTime.Now));
        // Только проверка строки UNC, обращения к сети здесь нет.
        Assert.Throws<InvalidOperationException>(() => MissingInstructionExport.Write(@"\\example\share", rows, source.Path, DateTime.Now));
        Assert.Equal(before, Snapshot(source.Path));
    }

    private static string[] Snapshot(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .OrderBy(p => p, StringComparer.Ordinal).Select(p => p + "|" + File.GetLastWriteTimeUtc(p).ToString("O", CultureInfo.InvariantCulture)
            + "|" + Convert.ToBase64String(File.ReadAllBytes(p))).ToArray();
}
