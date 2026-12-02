using System;
using System.Linq;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>Регистр кириллицы: SQLite и .NET обязаны отвечать одинаково.
///
/// У SQLite COLLATE NOCASE сворачивает ТОЛЬКО латиницу. Поэтому «ПИ» и «пи» для базы — две разные
/// строки, а для кода, который сравнивает имена через OrdinalIgnoreCase, — одно и то же имя. Пока
/// ответы расходились, выходило так: проверка занятости имени пропускала двойника, а потом словарь,
/// построенный по именам из базы с игнором регистра, на этом двойнике падал. С удалением то же
/// самое — уносилось только точное написание, второе оставалось жить и продолжало работать
/// (слово поиска, например, так и пряталo прошивки, хотя в списке его «уже не было»).
///
/// Проверяется именно кириллица: на латинице всё это проходило и со старым кодом, поэтому дефект
/// годами не было видно.</summary>
public class CyrillicCaseTests
{
    [Fact]
    public void Имя_типа_занято_независимо_от_регистра_кириллицы()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);

        var id = db.UpsertEquipmentGroup(new EquipmentGroup { Name = "Пожарные насосы", Prefix = 7 });

        Assert.True(db.GroupNameTaken("ПОЖАРНЫЕ НАСОСЫ"));
        Assert.True(db.GroupNameTaken("пожарные насосы"));
        // Себя же исключаем, иначе переименование «в своё написание» считалось бы занятым.
        Assert.False(db.GroupNameTaken("ПОЖАРНЫЕ НАСОСЫ", excludeGroupId: id));
    }

    [Fact]
    public void Имя_подтипа_занято_независимо_от_регистра_кириллицы()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);

        var groupId = db.UpsertEquipmentGroup(new EquipmentGroup { Name = "Насосная станция", Prefix = 8 });
        var subId = db.UpsertEquipmentSubtype(new EquipmentSubType
        {
            GroupId = groupId,
            Name = "Шкаф управления",
            Prefix = 1,
            FolderName = "Шкаф управления",
        });

        Assert.True(db.SubtypeNameTakenInGroup(groupId, "ШКАФ УПРАВЛЕНИЯ"));
        Assert.False(db.SubtypeNameTakenInGroup(groupId, "ШКАФ УПРАВЛЕНИЯ", excludeSubtypeId: subId));
    }

    [Fact]
    public void Удаление_тега_уносит_оба_написания()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);

        db.AddTag("ПИ");
        db.AddTag("пи");

        db.DeleteTag("ПИ");

        Assert.DoesNotContain(db.GetAllTags(),
            t => string.Equals(t, "пи", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Удаление_слова_поиска_уносит_оба_написания()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);

        db.AddOnDemandWord("Х2");
        db.AddOnDemandWord("х2");

        db.DeleteOnDemandWord("Х2");

        Assert.DoesNotContain(db.GetOnDemandWords(),
            w => string.Equals(w, "х2", StringComparison.OrdinalIgnoreCase));
    }
}
