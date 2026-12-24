using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

/// <summary>Подбор исходного имени прошивки по содержимому (см. SourceNameMatcher).</summary>
public class SourceNameMatcherTests
{
    // Подставная «сверка содержимого»: имя файла и есть его хеш. Настоящий SHA-256 здесь не нужен —
    // проверяется решающая логика, а не криптография.
    private static Func<string, string> HashBy(Dictionary<string, string> contents) =>
        path => contents.TryGetValue(path, out var value) ? value : "";

    [Fact]
    public void SingleCandidateWithSameContent_RestoresName()
    {
        var m = new SourceNameMatcher();
        m.Add(new SourceFile(@"C:\Software\1. ПЖ\ВЗУ_SMH4_v11.6.3.psl", "ВЗУ_SMH4_v11.6.3.psl", 7581894));
        var result = m.Match(@"C:\Software\Antarus Finder\ПО\ВЗУ\4.0.0004.0001.psl", 7581894,
            HashBy(new()
            {
                [@"C:\Software\1. ПЖ\ВЗУ_SMH4_v11.6.3.psl"] = "AA",
                [@"C:\Software\Antarus Finder\ПО\ВЗУ\4.0.0004.0001.psl"] = "AA",
            }));

        Assert.Equal(MatchKind.Matched, result.Kind);
        Assert.Equal("ВЗУ_SMH4_v11.6.3.psl", result.Name);
        // Путь нужен не меньше имени: по одному названию исходник пришлось бы искать по сетевой
        // папке руками, а по пути карточка открывает его одним переходом.
        Assert.Equal(@"C:\Software\1. ПЖ\ВЗУ_SMH4_v11.6.3.psl", result.Path);
    }

    [Fact]
    public void NoMatch_HasNoPath()
    {
        var m = new SourceNameMatcher();
        m.Add(new SourceFile(@"C:\Software\1. ПЖ\чужая.psl", "чужая.psl", 9000));
        var result = m.Match(@"C:\Software\Antarus Finder\ПО\ПЖ\1.0.0004.0001.psl", 9000,
            HashBy(new()
            {
                [@"C:\Software\1. ПЖ\чужая.psl"] = "AA",
                [@"C:\Software\Antarus Finder\ПО\ПЖ\1.0.0004.0001.psl"] = "BB",
            }));

        Assert.Equal(MatchKind.ContentMismatch, result.Kind);
        Assert.Equal("", result.Path);
    }

    [Fact]
    public void SameLengthDifferentContent_DoesNotGuess()
    {
        // Длина у двух сборок одной линейки совпадает нередко. Без сверки содержимого в карточку
        // уехало бы чужое имя — ровно та ошибка, которую поле source_name и должно предотвращать.
        var m = new SourceNameMatcher();
        m.Add(new SourceFile(@"C:\Software\1. ПЖ\чужая.psl", "чужая.psl", 9000));
        var result = m.Match(@"C:\Software\Antarus Finder\ПО\ПЖ\1.0.0004.0001.psl", 9000,
            HashBy(new()
            {
                [@"C:\Software\1. ПЖ\чужая.psl"] = "AA",
                [@"C:\Software\Antarus Finder\ПО\ПЖ\1.0.0004.0001.psl"] = "BB",
            }));

        Assert.Equal(MatchKind.ContentMismatch, result.Kind);
        Assert.Equal("", result.Name);
    }

    [Fact]
    public void SeveralDifferentNames_LeavesDecisionToHuman()
    {
        var m = new SourceNameMatcher();
        m.Add(new SourceFile(@"C:\Software\1. ПЖ\первая.psl", "первая.psl", 9000));
        m.Add(new SourceFile(@"C:\Software\3. ТГР\вторая.psl", "вторая.psl", 9000));
        var result = m.Match(@"C:\Software\Antarus Finder\ПО\ПЖ\1.0.0004.0001.psl", 9000,
            _ => throw new InvalidOperationException("содержимое читать не должны — кандидатов несколько"));

        Assert.Equal(MatchKind.Ambiguous, result.Kind);
        Assert.Equal(new[] { "вторая.psl", "первая.psl" }, result.Candidates);
    }

    [Fact]
    public void SameNameInTwoPlaces_IsNotAmbiguous()
    {
        // Одна и та же сборка лежит в двух папках старой раскладки — выбирать не из чего, имя одно.
        var m = new SourceNameMatcher();
        m.Add(new SourceFile(@"C:\Software\1. ПЖ\ПЖ_v4.31.11.psl", "ПЖ_v4.31.11.psl", 9000));
        m.Add(new SourceFile(@"C:\Software\1. ПЖ\Архив\ПЖ_v4.31.11.psl", "ПЖ_v4.31.11.psl", 9000));
        var result = m.Match(@"C:\Software\Antarus Finder\ПО\ПЖ\1.0.0004.0001.psl", 9000,
            HashBy(new()
            {
                [@"C:\Software\1. ПЖ\Архив\ПЖ_v4.31.11.psl"] = "AA",
                [@"C:\Software\Antarus Finder\ПО\ПЖ\1.0.0004.0001.psl"] = "AA",
            }));

        Assert.Equal(MatchKind.Matched, result.Kind);
        Assert.Equal("ПЖ_v4.31.11.psl", result.Name);
        // Из двух одноимённых путь ведёт к тому, чьё содержимое совпало, а не к первому попавшемуся.
        Assert.Equal(@"C:\Software\1. ПЖ\Архив\ПЖ_v4.31.11.psl", result.Path);
    }

    [Fact]
    public void DifferentExtension_IsNotACandidate()
    {
        var m = new SourceNameMatcher();
        m.Add(new SourceFile(@"C:\Software\1. ПЖ\сборка.lfs", "сборка.lfs", 9000));
        var result = m.Match(@"C:\Software\Antarus Finder\ПО\ПЖ\1.0.0004.0001.psl", 9000,
            _ => throw new InvalidOperationException("содержимое читать не должны — кандидатов нет"));

        Assert.Equal(MatchKind.NoCandidate, result.Kind);
    }

    [Fact]
    public void TinyFiles_AreNotIndexed()
    {
        // У мелочи длины совпадают слишком часто, и дешёвый отбор перестаёт быть отбором.
        var m = new SourceNameMatcher();
        m.Add(new SourceFile(@"C:\Software\1. ПЖ\заметка.txt", "заметка.txt", 10));
        Assert.Equal(0, m.Indexed);
        Assert.Equal(MatchKind.NoCandidate,
            m.Match(@"C:\Software\Antarus Finder\ПО\ПЖ\readme.txt", 10, _ => "AA").Kind);
    }

    [Fact]
    public void UnreadableCandidate_IsNotTreatedAsMismatch()
    {
        // Сетевая папка отвечает через раз. «Не смогли прочитать» не должно превращаться в
        // «не совпало» — иначе одна неудачная попытка навсегда закрыла бы верный подбор.
        var m = new SourceNameMatcher();
        m.Add(new SourceFile(@"C:\Software\1. ПЖ\недоступна.psl", "недоступна.psl", 9000));
        m.Add(new SourceFile(@"C:\Software\3. ТГР\она же.psl", "недоступна.psl", 9000));
        var result = m.Match(@"C:\Software\Antarus Finder\ПО\ПЖ\1.0.0004.0001.psl", 9000,
            HashBy(new()
            {
                // первый кандидат не читается — его хеш пуст
                [@"C:\Software\3. ТГР\она же.psl"] = "AA",
                [@"C:\Software\Antarus Finder\ПО\ПЖ\1.0.0004.0001.psl"] = "AA",
            }));

        Assert.Equal(MatchKind.Matched, result.Kind);
        Assert.Equal("недоступна.psl", result.Name);
    }

    /// <summary>ОДНА ПРОШИВКА НА ДВА ШКАФА. На старом диске она лежит отдельным файлом под каждый
    /// заказ: содержимое байт в байт одно, имена разные. Сверка по содержимому честно говорит
    /// «кандидатов несколько», но выбор однозначен — папка версии названа номером заказа и шкафа,
    /// и те же числа стоят в имени исходника.</summary>
    [Fact]
    public void Кандидаты_разводятся_номером_заказа_из_имени_папки()
    {
        var candidates = new[]
        {
            "Fortus_constructor_v5.7.7_23265_Ш260733295_20260709_235814.lfs",
            "Fortus_constructor_v5.7.7_33216_Ш260733808.lfs",
        };

        Assert.Equal(candidates[0],
            SourceNameMatcher.PreferByOrderNumbers("23265_SN260733295_2026-20260709-235814", candidates));
        Assert.Equal(candidates[1],
            SourceNameMatcher.PreferByOrderNumbers("33216_SN260733808_2026-20260708-234539", candidates));
    }

    /// <summary>Если номер подходит обоим или никому — остаёмся при «несколько». Цена ошибки тут
    /// чужой номер шкафа в карточке, и угадывать нельзя.</summary>
    [Fact]
    public void Когда_номер_не_разводит_выбор_не_делается()
    {
        var sameOrder = new[] { "61223_ОПЦ-Мд_PLC_20260929.zap18", "61223_ОПЦ1-Мд_PLC_20260929.zap18" };
        Assert.Null(SourceNameMatcher.PreferByOrderNumbers("61223_SN261035378_2026-20260929-134600", sameOrder));

        Assert.Null(SourceNameMatcher.PreferByOrderNumbers("без цифр", sameOrder));
        Assert.Null(SourceNameMatcher.PreferByOrderNumbers("23265_SN260733295",
            new[] { "совсем_другое.lfs", "и_это_тоже.lfs" }));
    }

    /// <summary>Год за номер заказа не выдаём. «2026» стоит чуть ли не в каждом имени, и если
    /// считать его номером, кандидаты развелись бы наугад — а это чужой номер шкафа в карточке.</summary>
    [Fact]
    public void Год_не_считается_номером_заказа()
    {
        Assert.Null(SourceNameMatcher.PreferByOrderNumbers("v1_2026",
            new[] { "один_2026.psl", "два_777.psl" }));
    }
}
