using System;
using System.IO;
using System.Linq;
using System.Text;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

public class ParamTableTransferTests : IDisposable
{
    private readonly TempDb _temporaryDb = new();
    private readonly Database _db;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "params-transfer-" + Guid.NewGuid());

    public ParamTableTransferTests() => _db = new Database(_temporaryDb.Path);

    public void Dispose()
    {
        _db.Dispose();
        _temporaryDb.Dispose();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private int Table(string name = "Параметры ПЧ") =>
        _db.AddParamTable(new ParamTable { Name = name, Manufacturer = "Производитель" });

    private int Revision(int tableId, string value, int number, string date) =>
        _db.AddParamTableRevision(new ParamTableRevision
        {
            TableId = tableId, Number = number, CreatedAt = date,
            Rows = new() { new() { Code = "P0-02", Title = "Канал команд", Value = value } },
        });

    [Theory]
    [InlineData(ParamTableExportFormat.Csv)]
    [InlineData(ParamTableExportFormat.Txt)]
    public void Свободная_таблица_переносится_без_исходного_файла_и_не_меняет_базу(ParamTableExportFormat format)
    {
        var id = Table();
        var revisionId = Revision(id, "123", 1, "2026-12-01T10:00:00");
        var table = _db.GetParamTable(id)!;
        Assert.True(ParamTableExport.CanExport(table, _db.GetParamTableRevision(revisionId)));

        var path = ParamTableExport.WriteRevision(_folder, _db, id, revisionId, format);

        Assert.EndsWith(format == ParamTableExportFormat.Csv ? ".csv" : ".txt", path);
        Assert.Equal(new byte[] { 0xef, 0xbb, 0xbf }, File.ReadAllBytes(path).Take(3));
        var content = File.ReadAllText(path, Encoding.UTF8);
        Assert.Contains("Параметры ПЧ", content);
        Assert.Contains("Канал команд", content);
        Assert.Contains("123", content);
        Assert.Equal("", _db.GetParamTable(id)!.DiskPath);
        Assert.Equal("", _db.GetParamTable(id)!.Filename);
        Assert.Single(_db.GetParamTableRevisions(id));
    }

    [Theory]
    [InlineData(ParamTableExportFormat.Csv)]
    [InlineData(ParamTableExportFormat.Txt)]
    public void Export_UsesSelectedRevisionOrLatestLiveRevision(ParamTableExportFormat format)
    {
        var id = Table();
        var old = Revision(id, "старое значение", 99, "2026-12-01T10:00:00");
        Revision(id, "новое значение", 1, "2026-12-02T10:00:00");
        var removed = Revision(id, "снятая редакция", 100, "2026-12-03T10:00:00");
        _db.TombstoneParamTableRevision(removed);

        var oldPath = ParamTableExport.WriteRevision(_folder, _db, id, old, format);
        Assert.EndsWith(format == ParamTableExportFormat.Txt ? ".txt" : ".csv", oldPath);
        Assert.Contains("старое значение", File.ReadAllText(oldPath));
        var latestPath = ParamTableExport.WriteRevision(_folder, _db, id, format: format);
        Assert.Contains("новое значение", File.ReadAllText(latestPath));
        Assert.DoesNotContain("снятая редакция", File.ReadAllText(latestPath));
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public void Чужая_или_снятая_редакция_не_заменяет_готовый_протокол()
    {
        var id = Table();
        var live = Revision(id, "исправное значение", 1, "2026-12-01T10:00:00");
        var path = ParamTableExport.WriteRevision(_folder, _db, id, live);
        var before = File.ReadAllBytes(path);
        var foreign = Revision(Table("Другая таблица"), "чужое", 1, "2026-12-01T10:00:00");
        var deleted = Revision(id, "снятое", 2, "2026-12-02T10:00:00");
        _db.TombstoneParamTableRevision(deleted);

        foreach (var bad in new[] { foreign, deleted, int.MaxValue })
            Assert.Throws<InvalidOperationException>(() => ParamTableExport.WriteRevision(_folder, _db, id, bad));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(ParamTableExportFormat.Csv, ";")]
    [InlineData(ParamTableExportFormat.Txt, "  ")]
    public void Свои_столбцы_исторической_редакции_сохраняются_в_файле(ParamTableExportFormat format, string separator)
    {
        var id = Table();
        var columnId = _db.AddParamTableColumn(id, "Кем проверено", "checker");
        var revisionId = _db.AddParamTableRevision(new ParamTableRevision
        {
            TableId = id, Number = 1,
            Rows = new() { new() { Code = "P1", Value = "5", Extra = "{\"checker\":\"Илья\"}" } },
        });
        _db.TombstoneParamTableColumn(columnId);

        var path = ParamTableExport.WriteRevision(_folder, _db, id, revisionId, format);

        var content = File.ReadAllText(path);
        Assert.Contains(separator + "Кем проверено", content);
        Assert.Contains(separator + "Илья", content);
    }

    [Fact]
    public void Без_сохранённой_редакции_или_после_удаления_документа_выгрузки_нет()
    {
        var id = Table();
        Assert.False(ParamTableExport.CanExport(_db.GetParamTable(id), null));
        Assert.Throws<InvalidOperationException>(() => ParamTableExport.WriteRevision(_folder, _db, id));
        Revision(id, "5", 1, "2026-12-01T10:00:00");
        _db.TombstoneParamTable(id);
        Assert.Throws<InvalidOperationException>(() => ParamTableExport.WriteRevision(_folder, _db, id));
        Assert.False(Directory.Exists(_folder));
    }
}
