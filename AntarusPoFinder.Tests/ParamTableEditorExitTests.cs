using System;
using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

public class ParamTableEditorExitTests
{
    [Fact]
    public void Ответ_сохранить_возвращает_успех_владельцу_редактора()
    {
        var saves = 0;
        var outcome = ParamTableEditorExit.Resolve(true, () => ParamTableEditorExit.Choice.Save, () =>
        {
            saves++;
            return true;
        });

        Assert.Equal(ParamTableEditorExit.Outcome.Saved, outcome);
        Assert.Equal(1, saves);
    }

    [Theory]
    [InlineData(ParamTableEditorExit.Choice.Discard, ParamTableEditorExit.Outcome.Discarded)]
    [InlineData(ParamTableEditorExit.Choice.Cancel, ParamTableEditorExit.Outcome.Stay)]
    public void Отказ_и_возврат_в_редактор_не_сохраняют(ParamTableEditorExit.Choice choice, ParamTableEditorExit.Outcome expected)
    {
        Assert.Equal(expected, ParamTableEditorExit.Resolve(true, () => choice,
            () => throw new InvalidOperationException("Не должно сохраняться")));
    }

    [Fact]
    public void Без_изменений_не_спрашиваем_и_не_сохраняем()
    {
        Assert.Equal(ParamTableEditorExit.Outcome.Discarded, ParamTableEditorExit.Resolve(false,
            () => throw new InvalidOperationException("Лишний вопрос"),
            () => throw new InvalidOperationException("Лишняя ревизия")));
    }

    [Fact]
    public void Неудачная_проверка_сохранения_оставляет_редактор_открытым()
    {
        Assert.Equal(ParamTableEditorExit.Outcome.Stay,
            ParamTableEditorExit.Resolve(true, () => ParamTableEditorExit.Choice.Save, () => false));
    }
}
