using System;
using System.IO;
using System.Linq;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>Папка «Доп. материалы» остаётся на своём месте.
///
/// Разбор отчёта чистки по рабочему диску (23.12.2026): из 628 находок 292 предлагали утащить
/// «Доп. материалы» внутрь «Прошивка\», и ещё 38 — папку HMI, которая попадала под раздачу
/// заодно: присутствие «чужой» папки в корне означает «тут распакован проект», а при распакованном
/// проекте спорная HMI тоже считается его половиной (VersionLayout.IsProjectPartFolder).
///
/// Причина: «Доп. материалы» намеренно не входит в SlotFolderNames (её заводят по надобности, а не
/// у каждой версии), а в список своих папок версии её забыли добавить. То же правило использует
/// «Перестроить структуру диска» — она перенесла бы их все, ничего не спрашивая.</summary>
public class ExtrasFolderStayTests
{
    private static void Touch(string folder, string name)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name), "x");
    }

    private static string VersionDir(string root)
    {
        var dir = Path.Combine(root, "ПО", "ВЗУ", "ПИ", "SMH4", "4.1.0004.0001.20261130_1038");
        Touch(Path.Combine(dir, VersionLayout.FirmwareFolderName), "4.1.0004.0001.psl");
        return dir;
    }

    [Fact]
    public void TheExtrasFolderIsTheVersionsOwn()
    {
        Assert.True(VersionLayout.IsVersionOwnFolder(VersionLayout.ExtrasFolderName));
        Assert.True(VersionLayout.IsVersionOwnFolder(VersionLayout.ExtrasFolderName.ToUpperInvariant()));
    }

    [Fact]
    public void ExtrasAreNotDraggedIntoTheFirmwareFolder()
    {
        using var root = new TempRoot();
        var dir = VersionDir(root.Path);
        Touch(Path.Combine(dir, VersionLayout.ExtrasFolderName), "краткое руководство.pdf");

        Assert.Empty(VersionLayout.StrayProjectFolders(dir));
    }

    /// <summary>Главное следствие: из-за «Доп. материалов» версия выглядела как «в корне распакован
    /// проект», и за ними уезжала настоящая папка панели.</summary>
    [Fact]
    public void ExtrasDoNotMakeTheHmiFolderLookLikeHalfAProject()
    {
        using var root = new TempRoot();
        var dir = VersionDir(root.Path);
        Touch(Path.Combine(dir, VersionLayout.ExtrasFolderName), "специфика.docx");
        Touch(Path.Combine(dir, HierarchyFolders.Hmi), "panel.fsprj");

        Assert.Empty(VersionLayout.StrayProjectFolders(dir));
    }

    /// <summary>А настоящий распакованный проект по-прежнему разбирается: «Доп. материалы» рядом
    /// с ним ничего не отменяют.</summary>
    [Fact]
    public void ARealUnpackedProjectIsStillFound()
    {
        using var root = new TempRoot();
        var dir = VersionDir(root.Path);
        Touch(Path.Combine(dir, VersionLayout.ExtrasFolderName), "руководство.pdf");
        Touch(Path.Combine(dir, "plc"), "prog.kpj");

        Assert.Equal(new[] { "plc" }, VersionLayout.StrayProjectFolders(dir).Select(Path.GetFileName));
    }
}
