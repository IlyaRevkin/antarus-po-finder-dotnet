using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>ИМЯ ИСХОДНИКА БЕРЁТСЯ ИЗ СОБСТВЕННОЙ ПОМЕТКИ ИМПОРТА.
///
/// Подбор по содержимому не находит сотни прошивок не потому, что плохо ищет, а потому, что на
/// старом диске их нет россыпью: они лежат записями внутри архивов, а в библиотеке хранится
/// распакованный файл. При этом импорт записал ответ в описание версии ещё при заведении. Здесь
/// проверяется, что ответ оттуда достаётся точно и что ссылка на соседнюю версию библиотеки за
/// исходное имя НЕ выдаётся.</summary>
public class SourceNameNoteTests
{
    [Fact]
    public void Берёт_запись_внутри_архива()
    {
        var note = SourceNameNote.Parse(
            "Исходная версия: ПЖ 2.0 v4.31.18 • 2026-07-09 16:33\n" +
            @"Источник: 1. ПЖ\1.1. Антарус 2.0\SMH4\v4.31.18\пж_smh4_v4.31.18.pass.zip → пж_smh4_v4.31.18.pass.psl");

        Assert.NotNull(note);
        Assert.Equal("пж_smh4_v4.31.18.pass.psl", note!.Name);
        Assert.Equal(@"1. ПЖ\1.1. Антарус 2.0\SMH4\v4.31.18\пж_smh4_v4.31.18.pass.zip", note.RelativePath);
    }

    [Fact]
    public void Берёт_файл_россыпью_без_стрелки()
    {
        var note = SourceNameNote.Parse(@"Источник: 3. ТГР\1.1. Fortus SMH\2026\Fortus_v5.7.7.lfs");

        Assert.NotNull(note);
        Assert.Equal("Fortus_v5.7.7.lfs", note!.Name);
    }

    /// <summary>Главный отказ: прошивку завели копией соседней версии библиотеки. Исходного имени у
    /// неё нет и не было, а «1.0.0004.0002» — это папка версии. Path.GetExtension принял бы «.0002»
    /// за расширение, и в карточке появилось бы имя файла, которого не существует.</summary>
    [Fact]
    public void Ссылку_на_соседнюю_версию_за_исходное_имя_не_выдаёт()
    {
        Assert.Null(SourceNameNote.Parse(@"Источник: Antarus Finder\ПО\ПЖ\2.0\SMH4\1.0.0004.0002"));
    }

    [Fact]
    public void Пустое_описание_и_описание_без_пометки_дают_ничего()
    {
        Assert.Null(SourceNameNote.Parse(null));
        Assert.Null(SourceNameNote.Parse(""));
        Assert.Null(SourceNameNote.Parse("Просто текст про замену модуля"));
        Assert.Null(SourceNameNote.Parse("Источник:"));
    }

    [Fact]
    public void Если_в_описании_нет_смотрит_в_журнал_изменений()
    {
        var note = SourceNameNote.Parse("без пометки", @"Источник: 4. КНС\архив.rar → KNS_v1.2.psl");

        Assert.NotNull(note);
        Assert.Equal("KNS_v1.2.psl", note!.Name);
    }

    [Fact]
    public void Стрелку_набранную_руками_понимает_так_же()
    {
        var note = SourceNameNote.Parse(@"Источник: 2. КПЧ\архив.zip -> kpch.psl");

        Assert.NotNull(note);
        Assert.Equal("kpch.psl", note!.Name);
        Assert.Equal(@"2. КПЧ\архив.zip", note.RelativePath);
    }
}
