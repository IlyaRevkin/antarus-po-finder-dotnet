using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

/// <summary>Формат ссылки под QR в окне «QR и этикетка», пока его не сохранили отдельной кнопкой,
/// идёт следом за галочкой «Интерактивные инструкции». Жалоба, из-за которой появились тесты:
/// галочка включена, а окно печати всё равно открывается со «Старый (PDF)».</summary>
public class InstructionLabelFormatDefaultTests
{
    [Fact]
    public void FreshDb_FallsBackToPdf()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        Assert.Equal(InstructionLinkFormat.Pdf, new ConfigService(db).InstructionLabelFormat());
    }

    [Fact]
    public void InteractivePreference_MakesLabelInteractive()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        cfg.SetInteractiveInstructions(true);
        Assert.Equal(InstructionLinkFormat.Interactive, cfg.InstructionLabelFormat());
    }

    [Fact]
    public void ExplicitLabelFormat_WinsOverPreference()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        cfg.SetInteractiveInstructions(true);
        cfg.SetInstructionLabelFormat(InstructionLinkFormat.Pdf);
        Assert.Equal(InstructionLinkFormat.Pdf, cfg.InstructionLabelFormat());

        cfg.SetInteractiveInstructions(false);
        cfg.SetInstructionLabelFormat(InstructionLinkFormat.Interactive);
        Assert.Equal(InstructionLinkFormat.Interactive, cfg.InstructionLabelFormat());
    }

    [Fact]
    public void PreferenceTurnedOff_ReturnsPdf()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        cfg.SetInteractiveInstructions(true);
        cfg.SetInteractiveInstructions(false);
        Assert.Equal(InstructionLinkFormat.Pdf, cfg.InstructionLabelFormat());
    }
}
