using System.Collections.Generic;
using System.Linq;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>Две половины жалобы Ильи 28.12.2026: «пропала прошивка ПЖ 2.0, а ещё нет в фильтре
/// переключателя все прошивки, опц, стандарт».
///
/// Разбор на рабочей базе показал, что пропажи не было ни одной: 115 версий ПЖ/2.0 лежали на месте.
/// Прошивку закрыли две разные вещи, и обе молча.
///
/// Первая — ОПЦ. У ПЖ/2.0 их 48, и на запрос «ПЖ 2.0» выдача выглядит как три обычные версии и
/// сорок с лишним сборок под конкретные шкафы следом. Для человека это неотличимо от «нет моей».
///
/// Вторая — ручная отметка «текущая». На версии 1.0.0004.0002 она стояла с 6 ноября, и залитые
/// 18 декабря 0003…0007 из-за неё не показывались вовсе: отметка — законный способ придержать
/// выдачу, но действует она вечно и ничего о себе не сообщает.</summary>
public class OpcFilterAndManualCurrentTests
{
    private static int AddVersion(Database db, int sw, bool opc = false, bool manualCurrent = false)
    {
        var group = db.GetAllEquipmentGroups().First(g => g.Name == "ПЖ");
        var subtype = db.GetSubtypesForGroup(group.Id!.Value).First();
        var mod = db.GetAllModifications().First(m => m.ControllerName == "SMH4");
        var id = db.AddFwVersion(new FwVersionRecord
        {
            SubtypeId = subtype.Id!.Value,
            ControllerId = mod.ControllerId,
            EqPrefix = group.Prefix,
            SubPrefix = subtype.Prefix,
            HwVersion = mod.HwVersion,
            SwVersion = sw,
            DtStr = $"2026010{sw}_0000",
            VersionRaw = $"1.0.0004.000{sw}",
            Filename = "fw.psl",
            LaunchTypes = new List<string> { "ПЧ" },
            Status = "active",
            IsOpc = opc,
            RequestNum = opc ? "З-100" + sw : "",
            CabinetSn = opc ? "SN-" + sw : "",
        });

        if (manualCurrent) db.SetFwVersionManualCurrent(id);
        return id;
    }

    private static string Query(Database db) =>
        db.GetAllEquipmentGroups().First(g => g.Name == "ПЖ").Name;

    // ── Фильтр «Сборки под шкаф» ────────────────────────────────────────────

    [Fact]
    public void БезФильтра_ВидноИОбычные_ИПодШкаф()
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);

        var standard = AddVersion(db, sw: 1);
        var opc = AddVersion(db, sw: 2, opc: true);

        var ids = db.SearchFwVersions(new[] { Query(db) }).Select(f => f.Row.Id).ToList();

        Assert.Contains(standard, ids);
        Assert.Contains(opc, ids);
    }

    [Fact]
    public void ТолькоПодШкаф_УбираетОбычные()
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);

        var standard = AddVersion(db, sw: 1);
        var opc = AddVersion(db, sw: 2, opc: true);

        var ids = db.SearchFwVersions(new[] { Query(db) },
            filters: new FirmwareSearchFilters { Opc = true }).Select(f => f.Row.Id).ToList();

        Assert.Contains(opc, ids);
        Assert.DoesNotContain(standard, ids);
    }

    [Fact]
    public void БезНих_УбираетСборкиПодШкаф()
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);

        var standard = AddVersion(db, sw: 1);
        var opc = AddVersion(db, sw: 2, opc: true);

        var ids = db.SearchFwVersions(new[] { Query(db) },
            filters: new FirmwareSearchFilters { Opc = false }).Select(f => f.Row.Id).ToList();

        Assert.Contains(standard, ids);
        Assert.DoesNotContain(opc, ids);
    }

    [Fact]
    public void ФильтрПоСборкам_СчитаетсяЗаданным()
    {
        // От этого зависит точка на кнопке «Фильтры» и то, сработает ли пустой запрос с одним
        // фильтром: «покажи все ОПЦ» — осмысленная просьба, и выдачу она давать обязана.
        Assert.False(new FirmwareSearchFilters { Opc = true }.IsEmpty);
        Assert.False(new FirmwareSearchFilters { Opc = false }.IsEmpty);
        Assert.True(new FirmwareSearchFilters().IsEmpty);
    }

    [Fact]
    public void ПустойЗапрос_СФильтромПоСборкам_ВыдаётСписок()
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);

        AddVersion(db, sw: 1);
        var opc = AddVersion(db, sw: 2, opc: true);

        var found = db.SearchFwVersions(System.Array.Empty<string>(),
            filters: new FirmwareSearchFilters { Opc = true });

        Assert.Equal(new int?[] { opc }, found.Select(f => f.Row.Id).ToArray());
    }

    // ── Ручная отметка «текущая» ────────────────────────────────────────────

    [Fact]
    public void ОтметкаТекущая_ПрячетБолееСвежие()
    {
        // Это НЕ ошибка, а задуманное поведение: более новую забраковали, откатывать не стали.
        // Проверяем, чтобы следующий, кто будет чинить «пропажу», не «починил» заодно и это.
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);

        var marked = AddVersion(db, sw: 2, manualCurrent: true);
        var newer = AddVersion(db, sw: 7);

        var ids = db.SearchFwVersions(new[] { Query(db) }).Select(f => f.Row.Id).ToList();

        Assert.Contains(marked, ids);
        Assert.DoesNotContain(newer, ids);
    }

    [Fact]
    public void ОтметкаТекущая_НазываетСебяВТрассе()
    {
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);

        AddVersion(db, sw: 2, manualCurrent: true);
        AddVersion(db, sw: 7);

        db.SearchFwVersions(new[] { Query(db) });

        var trace = db.LastSearchTrace;
        Assert.NotNull(trace);
        // Номер, а не «да/нет»: человеку идти снимать отметку с конкретной строки.
        Assert.Contains("0002", trace!.ManualCurrentVersion);
        Assert.Contains(trace.Collapsed, r => r.Reason == SearchDropReasons.ManualCurrent);
        Assert.True(trace.AnythingHidden);
    }

    [Fact]
    public void БезОтметки_ПричинаОстаётсяПрежней()
    {
        // «Заменена более свежей» и «вручную выбрана другая» чинятся противоположным образом,
        // поэтому обычное схлопывание не должно переодеваться в новую причину.
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);

        AddVersion(db, sw: 2);
        AddVersion(db, sw: 7);

        db.SearchFwVersions(new[] { Query(db) });

        var trace = db.LastSearchTrace;
        Assert.NotNull(trace);
        Assert.Null(trace!.ManualCurrentVersion);
        Assert.DoesNotContain(trace.Collapsed, r => r.Reason == SearchDropReasons.ManualCurrent);
    }

    [Fact]
    public void ПоказатьВсеВерсии_ВозвращаетСпрятанноеОтметкой()
    {
        // Единственный способ увидеть спрятанное, не трогая отметку: снятие отметки — решение о
        // том, какую версию считает рабочей вся компания, а не настройка своего экрана.
        using var dbFile = new TempDb();
        using var db = new Database(dbFile.Path);

        AddVersion(db, sw: 2, manualCurrent: true);
        var newer = AddVersion(db, sw: 7);

        var ids = db.SearchFwVersions(new[] { Query(db) }, showAllVersions: true)
            .Select(f => f.Row.Id).ToList();

        Assert.Contains(newer, ids);
    }
}
