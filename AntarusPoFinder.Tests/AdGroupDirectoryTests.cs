using System.ComponentModel;
using System.DirectoryServices.AccountManagement;
using System.DirectoryServices.Protocols;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using AntarusPoFinder.App;
using AntarusPoFinder.App.Views;

namespace AntarusPoFinder.Tests;

public class AdGroupDirectoryTests
{
    [Fact]
    public void PrepareList_FiltersIgnoringCaseAndSortsNames()
    {
        var source = new[]
        {
            new AdGroupInfo("zAdmins", "Описание"),
            new AdGroupInfo("Other", null),
            new AdGroupInfo("aADMINS", null),
            new AdGroupInfo("", null),
        };
        var result = AdGroupDirectory.PrepareList(source, " admins ", 3);

        Assert.Equal(new[] { "aADMINS", "zAdmins" }, result.Groups.Select(g => g.Name));
        Assert.Equal("Описание", result.Groups[1].Description);
        Assert.False(result.Truncated);
        Assert.Null(result.FatalError);
    }

    [Theory]
    [InlineData(0, 3, false)]
    [InlineData(2, 3, false)]
    [InlineData(3, 3, false)]
    [InlineData(4, 3, true)]
    public void PrepareList_DetectsTruncationOnlyWhenThereIsAnotherGroup(int count, int limit, bool truncated)
    {
        var groups = Enumerable.Range(0, count).Select(i => new AdGroupInfo($"Group{i}", null));
        var result = AdGroupDirectory.PrepareList(groups, null, limit);
        Assert.Equal(Math.Min(count, limit), result.Groups.Count);
        Assert.Equal(truncated, result.Truncated);
    }

    [Fact]
    public void PrepareList_StopsAfterOneExtraMatchAndSortsOnlyTheBoundedSample()
    {
        var read = 0;
        IEnumerable<AdGroupInfo> Catalog()
        {
            foreach (var name in new[] { "Unrelated", "RoleZ", "RoleB", "RoleA" })
            {
                read++;
                yield return new AdGroupInfo(name, null);
            }
            throw new InvalidOperationException("Каталог после лимита читать нельзя");
        }

        var result = AdGroupDirectory.PrepareList(Catalog(), "role", 2);
        Assert.Equal(4, read);
        Assert.Equal(new[] { "RoleB", "RoleZ" }, result.Groups.Select(g => g.Name));
        Assert.True(result.Truncated);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void InvalidLimit_IsRejectedBeforeContactingDomain(int limit)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => AdGroupDirectory.PrepareList([], null, limit));
        Assert.Throws<ArgumentOutOfRangeException>(() => AdGroupDirectory.Search("Elita", "user", "secret", null, limit));
    }

    [Theory]
    [InlineData(unchecked((int)0x8007052e), "Неверный доменный логин или пароль")]
    [InlineData(unchecked((int)0x8009030c), "Неверный доменный логин или пароль")]
    [InlineData(unchecked((int)0x80070005), "Недостаточно прав")]
    [InlineData(unchecked((int)0x80072098), "Недостаточно прав")]
    [InlineData(unchecked((int)0x8007203a), "Домен «Elita» не ответил")]
    [InlineData(unchecked((int)0x8007054b), "Домен «Elita» не ответил")]
    [InlineData(unchecked((int)0x800706ba), "Домен «Elita» не ответил")]
    public void DescribeError_TranslatesComCodes(int code, string expected)
    {
        var text = AdGroupDirectory.DescribeError(new COMException("COMException secret", code), "Elita");
        Assert.StartsWith(expected, text);
        Assert.DoesNotContain("COMException", text);
        Assert.DoesNotContain("secret", text);
    }

    [Fact]
    public void DescribeError_PrefersNestedBadPasswordOverServerDown()
    {
        var error = new PrincipalServerDownException("server", new Win32Exception(1326));
        Assert.StartsWith("Неверный доменный логин или пароль", AdGroupDirectory.DescribeError(error, "Elita"));
    }

    [Fact]
    public void DescribeError_HandlesTypedAndUnknownExceptions()
    {
        Assert.StartsWith("Неверный", AdGroupDirectory.DescribeError(new AuthenticationException(), "Elita"));
        Assert.StartsWith("Недостаточно прав", AdGroupDirectory.DescribeError(new UnauthorizedAccessException(), "Elita"));
        Assert.Contains("VPN", AdGroupDirectory.DescribeError(new PrincipalServerDownException(), "Elita"));
        var unknown = AdGroupDirectory.DescribeError(new Exception("secret"), "Elita");
        Assert.Contains("Elita", unknown);
        Assert.DoesNotContain("secret", unknown);
    }

    [Fact]
    public void DescribeError_UsesPrincipalOperationErrorCode()
    {
        var error = new PrincipalOperationException("LDAP", null, 8344);
        Assert.StartsWith("Недостаточно прав", AdGroupDirectory.DescribeError(error, "Elita"));
    }

    [Theory]
    [InlineData(49, "Неверный")]
    [InlineData(50, "Недостаточно прав")]
    [InlineData(81, "Домен «Elita» не ответил")]
    public void DescribeError_UsesLdapErrorCode(int code, string expected) =>
        Assert.StartsWith(expected, AdGroupDirectory.DescribeError(new LdapException(code), "Elita"));

    [Theory]
    [InlineData("superadmin", "Супер-администратор")]
    [InlineData("administrator", "Администратор")]
    [InlineData("programmer", "Программист")]
    [InlineData("naladchik", "Наладчик")]
    public void PickerTitle_IdentifiesTheRole(string role, string label) =>
        Assert.Equal($"Группа для роли «{label}»", AdGroupPickerDialog.BuildTitle(role));

    [Theory]
    [InlineData("", "user", "secret", "Укажите домен.")]
    [InlineData("Elita", " ", "secret", "Укажите доменный логин.")]
    [InlineData("Elita", "user", "", "Введите пароль доменной учётной записи.")]
    [InlineData("Elita", "user", "secret", null)]
    public void PickerCredentials_RequireExplicitDomainIdentity(string domain, string login, string password, string? error) =>
        Assert.Equal(error, AdGroupPickerDialog.ValidateCredentials(domain, login, password));

    [Fact]
    public void MissingDomainOrUser_DoesNotContactAd()
    {
        Assert.NotNull(AdGroupDirectory.Search(" ", "user", "secret", null).FatalError);
        Assert.NotNull(AdGroupDirectory.GroupsOfUser("", "user", "secret", "user").FatalError);
        Assert.Contains("логин", AdGroupDirectory.GroupsOfUser("Elita", "user", "secret", " ").FatalError!);
    }

    [Theory]
    [InlineData(" user ", "user")]
    [InlineData(@" Elita\user ", "user")]
    [InlineData(" user@elita.local ", "user@elita.local")]
    public void UserIdentity_AcceptsPlainQualifiedAndUpnLogins(string login, string expected) =>
        Assert.Equal(expected, AdGroupDirectory.UserIdentity(login));
}
