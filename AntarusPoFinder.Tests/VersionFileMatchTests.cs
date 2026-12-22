using System.IO;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

/// <summary>Чей файл лежит в общей папке. Разбор живого случая 21.12.2026: у шкафа 70102/SNШ261235936
/// в одной папке ОПЦ оказались две сборки — «…20261221_0822» и «…20261221_1359», — и на сборку семь
/// раз подряд уходил файл первой, хотя выбрана была вторая.</summary>
public class VersionFileMatchTests
{
    private const string V1359 = "2.1.0004.0004.20261221_1359";
    private const string V0822 = "2.1.0004.0004.20261221_0822";

    [Theory]
    [InlineData("2.1.0004.0004.20261221_1359.psl", true)]
    [InlineData("2.1.0004.0004.20261221_1359_(70102)_SNШ261235936.psl", true)]
    [InlineData("2.1.0004.0004.20261221_0822_(70102)_SNШ261235936.psl", false)]
    [InlineData("пж_smh5_4.36.psl", false)]
    public void TheFileNameSaysWhichVersionItIs(string file, bool mine)
        => Assert.Equal(mine, VersionFileMatch.BelongsTo(file, V1359));

    /// <summary>«1.0.0005.0001» не должен совпадать с «1.0.0005.00011»: хвост обязан начинаться
    /// с подчёркивания.</summary>
    [Fact]
    public void ALongerNumberIsNotTheSameVersion()
        => Assert.False(VersionFileMatch.BelongsTo("1.0.0005.00011.psl", "1.0.0005.0001"));

    [Fact]
    public void AForeignBuildIsRecognizedAsForeign()
    {
        var neighbours = new[] { V1359, V0822 };
        Assert.True(VersionFileMatch.BelongsToAnotherVersion(
            "2.1.0004.0004.20261221_0822_(70102)_SNШ261235936.psl", V1359, neighbours));
        Assert.False(VersionFileMatch.BelongsToAnotherVersion(
            "2.1.0004.0004.20261221_1359_(70102)_SNШ261235936.psl", V1359, neighbours));
        // Файл, не названный ни по одной из версий, чужим не объявляется: решать по нему нечего.
        Assert.False(VersionFileMatch.BelongsToAnotherVersion("прошивка.psl", V1359, neighbours));
    }

    [Fact]
    public void TwoFilesOfTheSameVersion_LeaveTheChoiceToTheCaller()
    {
        var files = new[] { $"{V1359}.psl", $"{V1359}_(70102).psl" };
        Assert.Null(VersionFileMatch.Pick(files, V1359));
    }

    /// <summary>Главное: заливка и сборка берут файл ВЫБРАННОЙ версии, а не первый по алфавиту.
    /// Без правила здесь ушёл бы «…_0822…», потому что он стоит в папке раньше.</summary>
    [Fact]
    public void TheDeploymentPicksTheChosenBuildFromASharedOpcFolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "antarus-opc-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        try
        {
            var older = Path.Combine(dir, $"{V0822}_(70102)_SNШ261235936.psl");
            var newer = Path.Combine(dir, $"{V1359}_(70102)_SNШ261235936.psl");
            File.WriteAllText(older, "old");
            File.WriteAllText(newer, "new");

            var files = LoaderFiles.FindDeploymentFiles(new[] { dir }, null, null, V1359);
            Assert.Equal(newer, files.PslPath);

            var olderPick = LoaderFiles.FindDeploymentFiles(new[] { dir }, null, null, V0822);
            Assert.Equal(older, olderPick.PslPath);

            // Версия не названа — прежнее поведение, первый найденный.
            Assert.NotNull(LoaderFiles.FindDeploymentFiles(new[] { dir }).PslPath);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>Подсказка оператора из модерации остаётся главнее номера версии: её задали руками.</summary>
    [Fact]
    public void TheOperatorsChoiceStillWins()
    {
        var dir = Path.Combine(Path.GetTempPath(), "antarus-opc-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        try
        {
            var older = Path.Combine(dir, $"{V0822}_(70102).psl");
            var newer = Path.Combine(dir, $"{V1359}_(70102).psl");
            File.WriteAllText(older, "old");
            File.WriteAllText(newer, "new");

            var files = LoaderFiles.FindDeploymentFiles(new[] { dir }, Path.GetFileName(older), null, V1359);
            Assert.Equal(older, files.PslPath);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
