using System.Globalization;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

public class SettingsSearchIndexTests
{
    [Theory]
    [InlineData("настройка", "строй")]
    [InlineData("Подключение", "КЛЮЧ")]
    [InlineData("Параметры Loader", "oAd")]
    [InlineData("Удалённый доступ", "УДАЛЕННЫЙ")]
    [InlineData("Сохраненные пароли", "СОХРАНЁННЫЕ")]
    public void Search_MatchesSubstringIgnoringCaseAndYo(string caption, string query)
    {
        var entry = new SettingsSearchEntry("setting", "general", "Общие", caption);
        Assert.Equal(new[] { entry }, new SettingsSearchIndex(new[] { entry }).Search(query, _ => true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\r\n ")]
    public void Search_EmptyQueryReturnsNothing(string? query)
    {
        var index = new SettingsSearchIndex(new[] { new SettingsSearchEntry("a", "general", "Общие", "Тема") });
        Assert.Empty(index.Search(query, _ => throw new InvalidOperationException("No access check needed")));
    }

    [Theory]
    [InlineData("naladchik", 1)]
    [InlineData("administrator", 1)]
    [InlineData("superadmin", 3)]
    public void Search_FiltersTabsUsingCurrentAccessPolicy(string role, int count)
    {
        var index = new SettingsSearchIndex(new[]
        {
            new SettingsSearchEntry("a", "general", "Общие", "Настройка темы"),
            new SettingsSearchEntry("b", "it", "ИТ", "Настройка моста"),
            new SettingsSearchEntry("c", "remote", "Удалённый доступ", "Настройка пароля"),
        });
        Assert.Equal(count, index.Search("настройка", tab => tab switch
        {
            "it" => ItSettingsService.CanAccess(role),
            "remote" => AppSessions.IsSuperAdmin(role),
            _ => true,
        }).Count);
        // The same index must not retain elevated access from a previous query.
        Assert.Single(index.Search("настройка", tab => tab == "general"));
        Assert.Empty(index.Search("настройка", _ => false));
    }

    [Fact]
    public void Search_SortsExactFirstThenOrdinalTitlesAndCaptionsRegardlessOfInputOrCulture()
    {
        var entries = new[]
        {
            new SettingsSearchEntry("z", "b", "Б", "Тема окна"),
            new SettingsSearchEntry("b", "a", "А", "Тема фона"),
            new SettingsSearchEntry("a", "a", "А", "Тема окна"),
            new SettingsSearchEntry("exact", "z", "Я", "Тема"),
            new SettingsSearchEntry("title", "title", "Тема", "Оформление"),
        };
        var expected = new[] { "exact", "a", "b", "z", "title" };
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            Assert.Equal(expected, new SettingsSearchIndex(entries).Search("тема", _ => true).Select(x => x.Id));
            Assert.Equal(expected, new SettingsSearchIndex(entries.Reverse()).Search("ТЕМА", _ => true).Select(x => x.Id));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void Search_UnknownQueryReturnsNothing()
    {
        Assert.Empty(new SettingsSearchIndex(new[] { new SettingsSearchEntry("a", "general", "Общие", "Тема") })
            .Search("нет такого", _ => true));
    }
}
