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
}
