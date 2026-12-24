using System;
using System.IO;
using System.Threading.Tasks;
using AntarusPoFinder.Core.Loader;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>ЧТО ИМЕННО УЕХАЛО В КОНТРОЛЛЕР.
///
/// Владелец разрешил наладчикам собирать LFS у себя на машине. Значит штатно возможно: два
/// наладчика собрали из одного .psl разные .lfs и залили в разные шкафы — имя файла и версия при
/// этом совпадают. Единственный способ потом разобраться, почему шкафы ведут себя по-разному, —
/// хеш того, что ушло. Здесь проверяется, что хеш действительно различает содержимое, что отказ
/// подсчёта не превращается в исключение посреди заливки и что в журнал не уезжает путь (в нём
/// имя учётной записи Windows, а журнал уходит в хранилище и в тикеты).</summary>
public class DeployFingerprintTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "antarus_fp_" + Guid.NewGuid().ToString("N"));

    public DeployFingerprintTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (Exception) { /* временная папка */ }
    }

    private string Write(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task Одинаковое_содержимое_даёт_одинаковый_хеш()
    {
        var a = Write("a.lfs", "один и тот же проект");
        var b = Write("b.lfs", "один и тот же проект");

        var first = await DeployFingerprint.ComputeAsync(a);
        var second = await DeployFingerprint.ComputeAsync(b);

        Assert.True(first.Ok);
        Assert.Equal(first.Sha256, second.Sha256);
    }

    /// <summary>Ради этого всё и заводилось: два .lfs, собранные разными людьми, обязаны
    /// отличаться в журнале, даже если называются одинаково.</summary>
    [Fact]
    public async Task Разное_содержимое_под_одним_именем_различается()
    {
        var mine = Write("firmware.lfs", "собрал наладчик А");
        var theirs = Path.Combine(_dir, "sub", "firmware.lfs");
        Directory.CreateDirectory(Path.GetDirectoryName(theirs)!);
        File.WriteAllText(theirs, "собрал наладчик Б");

        var first = await DeployFingerprint.ComputeAsync(mine);
        var second = await DeployFingerprint.ComputeAsync(theirs);

        Assert.NotEqual(first.Sha256, second.Sha256);
        Assert.Equal(first.FileName, second.FileName);
    }

    [Fact]
    public async Task Хеш_совпадает_с_известным_значением()
    {
        var path = Write("abc.lfs", "abc");

        var fingerprint = await DeployFingerprint.ComputeAsync(path);

        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", fingerprint.Sha256);
        Assert.Equal(3, fingerprint.Length);
    }

    /// <summary>Файла нет (диск отвалился, файл занят) — это НАБЛЮДЕНИЕ не получилось, а не отказ
    /// в заливке. Исключение здесь сорвало бы работу наладчика у шкафа.</summary>
    [Fact]
    public async Task Недоступный_файл_не_бросает_исключение()
    {
        var missing = Path.Combine(_dir, "нет-такого.lfs");

        var fingerprint = await DeployFingerprint.ComputeAsync(missing);

        Assert.False(fingerprint.Ok);
        Assert.Null(fingerprint.Sha256);
        Assert.Contains("не удалось", fingerprint.LogLine);
        Assert.Contains("нет-такого.lfs", fingerprint.LogLine);
    }

    [Fact]
    public async Task Пустой_путь_тоже_не_бросает()
    {
        var fingerprint = await DeployFingerprint.ComputeAsync(null);

        Assert.False(fingerprint.Ok);
        Assert.Contains("не удалось", fingerprint.LogLine);
    }

    [Fact]
    public async Task В_строке_журнала_есть_имя_длина_и_хеш()
    {
        var path = Write("p.lfs", "abc");

        var line = (await DeployFingerprint.ComputeAsync(path)).LogLine;

        Assert.Contains("p.lfs", line);
        Assert.Contains("3 байт", line);
        Assert.Contains("SHA-256 ba7816bf", line);
    }

    /// <summary>Журнал уезжает в хранилище и попадает в тикеты: полного пути в нём быть не должно
    /// ни при успехе, ни при отказе — в пути стоит имя учётной записи Windows.</summary>
    [Fact]
    public async Task В_строке_журнала_нет_полного_пути()
    {
        var ok = Write("p.lfs", "abc");
        var missing = Path.Combine(_dir, "sub-dir", "нет.lfs");

        var okLine = (await DeployFingerprint.ComputeAsync(ok)).LogLine;
        var failLine = (await DeployFingerprint.ComputeAsync(missing)).LogLine;

        Assert.DoesNotContain(_dir, okLine, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_dir, failLine, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(missing, failLine, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>ИЗ PSL СОБИРАЕТСЯ LFS, И В ПЛК УХОДИТ ИМЕННО LFS. Поэтому в журнале должны стоять
    /// две разные подписи с разными хешами: подпись одна на оба файла означала бы, что разбор
    /// «почему два шкафа ведут себя по-разному» опять не на что опереть — .psl у двух наладчиков
    /// один и тот же, а собранные ими .lfs могут отличаться.</summary>
    [Fact]
    public async Task Подпись_отличает_исходник_от_ушедшего_в_плк()
    {
        var psl = Write("p.psl", "проект");
        var lfs = Write("p.lfs", "собранная прошивка");

        var source = await DeployFingerprint.ComputeAsync(psl);
        var sent = await DeployFingerprint.ComputeAsync(lfs);

        Assert.StartsWith("Исходник: p.psl", source.Describe("Исходник"));
        Assert.StartsWith("Ушло в ПЛК: p.lfs", sent.Describe("Ушло в ПЛК"));
        Assert.NotEqual(source.Sha256, sent.Sha256);
    }

    /// <summary>Поле машинной записи не бывает пустым: пустое в разборе неотличимо от «запись
    /// сделала старая версия программы, которая хеш не считала».</summary>
    [Fact]
    public async Task Короткое_поле_заполнено_и_при_отказе()
    {
        var fingerprint = await DeployFingerprint.ComputeAsync(Path.Combine(_dir, "нет.lfs"));

        Assert.False(string.IsNullOrWhiteSpace(fingerprint.Short));
        Assert.Contains("не посчитан", fingerprint.Short);
    }
}
