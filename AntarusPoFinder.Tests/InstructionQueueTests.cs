using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using Xunit;
using System.IO;
using System.IO.Compression;
using System.Xml.Linq;

namespace AntarusPoFinder.Tests;

public class InstructionQueueTests
{
    [Theory]
    [InlineData(true, false, false, "Нужно написать")]
    [InlineData(true, false, true, "Пропущено")]
    [InlineData(true, true, true, "Есть инструкция")]
    [InlineData(false, false, false, "Диск недоступен")]
    public void StateDoesNotConfuseOfflineDiskWithMissingInstruction(bool online, bool exists, bool skip, string expected) =>
        Assert.Equal(expected, InstructionQueue.State(online, exists, skip));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InstructionDraftIncludesCabinetOnlyForOpc(bool isOpc)
    {
        const string details = "Заявка 70102 · Шкаф SNШ261235936";
        var record = new FwVersionRecord { IsOpc = isOpc, RequestNum = "70102", CabinetSn = "Ш261235936" };
        var draft = InstructionDraft.Load(InstructionDraft.Create("КНС", "2.1.0004.0004", record).Save());
        Assert.Equal(isOpc, draft.Markdown().Contains(details));
        using var buffer = new MemoryStream();
        InstructionDraftDocx.Write(buffer, draft);
        buffer.Position = 0;
        using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);
        using var xml = archive.GetEntry("word/document.xml")!.Open();
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var lines = XDocument.Load(xml).Descendants(w + "t").Select(e => e.Value).ToList();
        Assert.Equal(draft.Firmware, lines[1]);
        Assert.Equal(isOpc ? details : "Титульный лист", lines[2]);
    }

    [Fact]
    public void SkipUsesPortableIdentityForOpcAndOrdinaryVersions()
    {
        Assert.Equal("instruction_queue_skip_abc-12", InstructionQueue.SkipKey(new FwVersionRecord { SyncId = "abc-12", IsOpc = true }));
        Assert.Equal("instruction_queue_skip_abc-12", InstructionQueue.SkipKey(new FwVersionRecord { SyncId = "abc-12" }));
        Assert.Null(InstructionQueue.SkipKey(new FwVersionRecord()));
        Assert.Null(InstructionQueue.SkipKey(new FwVersionRecord { SyncId = "bad/path" }));
    }

    [Fact]
    public void DraftRoundTripPreservesOrderAndOptionContent()
    {
        var draft = InstructionDraft.Create("ВЗУ / SMH4", "1.1.0001.0002");
        draft.Blocks.Insert(1, new InstructionDraft.Block { Title = "Опция: модуль", Text = "DI1 — сухой контакт" });
        var restored = InstructionDraft.Load(draft.Save());
        Assert.Equal("Опция: модуль", restored.Blocks[1].Title);
        Assert.Contains("DI1 — сухой контакт", restored.Markdown());
        Assert.True(restored.Markdown().IndexOf("Титульный лист") < restored.Markdown().IndexOf("Опция: модуль"));
    }

    [Fact]
    public void OldDraftWithoutSignalsLoadsAndDocxPreservesTypedSignalsAndOrder()
    {
        var old = InstructionDraft.Load("{\"Firmware\":\"A\",\"Blocks\":[{\"Title\":\"Титул\",\"Text\":\"Текст\"},{\"Title\":\"Карта\",\"Text\":\"\"}]}");
        Assert.Empty(old.Blocks[1].Signals);
        old.Blocks[1].Signals.Add(new InstructionDraft.Signal { Device = "FMR-1", Channel = "DI1", Type = "сухой контакт", Name = "Давление < норма" });
        using var buffer = new MemoryStream();
        InstructionDraftDocx.Write(buffer, old);
        buffer.Position = 0;
        using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);
        using var xml = archive.GetEntry("word/document.xml")!.Open();
        var document = XDocument.Load(xml);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var text = string.Join("|", document.Descendants(w + "t").Select(e => e.Value));
        Assert.True(text.IndexOf("Титул") < text.IndexOf("Карта"));
        Assert.Contains("FMR-1|DI1|сухой контакт|Давление < норма", text);
    }

    [Fact]
    public void TitleBlockEndsWithExplicitPageBreak()
    {
        using var buffer = new MemoryStream();
        InstructionDraftDocx.Write(buffer, InstructionDraft.Create("ВЗУ", "1.1.0001.0002"));
        buffer.Position = 0;
        using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);
        using var xml = archive.GetEntry("word/document.xml")!.Open();
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        Assert.Contains(XDocument.Load(xml).Descendants(w + "br"), br => (string?)br.Attribute(w + "type") == "page");
    }
}
