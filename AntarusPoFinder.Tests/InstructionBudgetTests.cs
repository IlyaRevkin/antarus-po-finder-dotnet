using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

public class InstructionBudgetTests
{
    [Fact]
    public void Короткий_документ_ничего_не_теряет()
    {
        var plan = InstructionBudget.For(pages: 10, wantedPerPage: 300_000, wantedWidth: 1600,
            maxBytes: InstructionBudget.DefaultMaxBytes);

        Assert.Equal(300_000, plan.PerPageBytes);
        Assert.Equal(1600, plan.Width);
        Assert.False(plan.TooBig);
    }

    [Fact]
    public void Длинный_документ_ужимается_и_по_весу_и_по_ширине()
    {
        // Сто страниц по 300 КБ — это сорок мегабайт в готовом файле. Ужимать надо и вес, и
        // картинку: иначе кодировщик давит качество в кашу, сохраняя бессмысленно крупный размер.
        var plan = InstructionBudget.For(pages: 100, wantedPerPage: 300_000, wantedWidth: 1600,
            maxBytes: InstructionBudget.DefaultMaxBytes);

        Assert.True(plan.PerPageBytes < 300_000);
        Assert.True(plan.Width < 1600);
        Assert.True(plan.Width >= 900);
    }

    [Fact]
    public void Ниже_предела_читаемости_не_опускаемся_а_предупреждаем()
    {
        // Документ, который в потолок не лезет никак. Честный ответ — «вышло тяжелее, зато
        // читаемо», а не тихо выданное пятно вместо схемы.
        var plan = InstructionBudget.For(pages: 1000, wantedPerPage: 300_000, wantedWidth: 1600,
            maxBytes: 5L * 1024 * 1024);

        Assert.Equal(InstructionBudget.FloorPerPage, plan.PerPageBytes);
        Assert.True(plan.TooBig);
    }

    [Fact]
    public void Пустой_документ_не_делит_на_ноль()
    {
        var plan = InstructionBudget.For(pages: 0, wantedPerPage: 300_000, wantedWidth: 1600, maxBytes: 1024);

        Assert.Equal(300_000, plan.PerPageBytes);
        Assert.False(plan.TooBig);
    }

    [Theory]
    [InlineData(37, 25, true)]
    [InlineData(52, 25, true)]
    [InlineData(52, 8, false)]
    public void Прикидка_совпадает_с_настоящими_прогонами(int pages, int maxMb, bool fitsWithoutSqueezing)
    {
        // Настоящие цифры: ПЖ 37 страниц дал 11,2 МБ, КНС 52 страницы — 16,6 МБ. Оба влезают в
        // 25 МБ без ужимания; при потолке 8 МБ КНС ужался до 7,2 МБ.
        var plan = InstructionBudget.For(pages, 300_000, 1600, maxMb * 1024L * 1024);

        Assert.Equal(fitsWithoutSqueezing, plan.PerPageBytes == 300_000);
        Assert.False(plan.TooBig);
    }
}
