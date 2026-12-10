using System.Collections;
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
    public void PrepareList_SortsEntireSampleBeforeApplyingDisplayLimit()
    {
        var source = new[] { "Unrelated", "RoleZ", "RoleB", "RoleA" }
            .Select(name => new AdGroupInfo(name, null));

        var result = AdGroupDirectory.PrepareList(source, "role", 2);

        Assert.Equal(new[] { "RoleA", "RoleB" }, result.Groups.Select(g => g.Name));
        Assert.True(result.Truncated);
    }

    [Fact]
    public void PrepareList_DefaultLimitKeepsAlphabeticallyLastGroupBeyondOldLimit()
    {
        var source = Enumerable.Range(0, 1000).Select(i => new AdGroupInfo($"Group{i:D4}", null))
            .Append(new AdGroupInfo("Z_MyRole", "Моя группа"));

        var result = AdGroupDirectory.PrepareList(source, null);

        Assert.Equal(1001, result.Groups.Count);
        Assert.Equal("Z_MyRole", result.Groups[^1].Name);
        Assert.False(result.Truncated);
    }

    [Fact]
    public void PrepareList_StopsAfterHardCeilingPlusOneEvenWithSmallDisplayLimit()
    {
        var read = 0;
        IEnumerable<AdGroupInfo> Catalog()
        {
            for (var i = 0; i <= AdGroupDirectory.MaximumGroups; i++)
            {
                read++;
                yield return new AdGroupInfo($"Role{AdGroupDirectory.MaximumGroups - i:D4}", null);
            }
            throw new InvalidOperationException("Каталог после лимита читать нельзя");
        }

        var result = AdGroupDirectory.PrepareList(Catalog(), "role", 2);
        Assert.Equal(AdGroupDirectory.MaximumGroups + 1, read);
        Assert.Equal(new[] { "Role0001", "Role0002" }, result.Groups.Select(g => g.Name));
        Assert.True(result.Truncated);
    }

    [Theory]
    [InlineData(5000, false)]
    [InlineData(5001, true)]
    public void PrepareList_DefaultLimitReportsOnlyActualTruncation(int count, bool truncated)
    {
        var source = Enumerable.Range(0, count).Select(i => new AdGroupInfo($"Group{i:D4}", null));
        var result = AdGroupDirectory.PrepareList(source, null);

        Assert.Equal(5000, result.Groups.Count);
        Assert.Equal(truncated, result.Truncated);
    }

    [Fact]
    public void MergeGroups_PreservesDirectNestedAndPrimaryGroupsWithoutCaseDuplicates()
    {
        var direct = new[] { new AdGroupInfo("Direct", "Описание"), new AdGroupInfo("MailingList", null) };
        var authorization = new[]
        {
            new AdGroupInfo("DIRECT", null), new AdGroupInfo("NestedRole", null),
            new AdGroupInfo("Primary", null), new AdGroupInfo("nestedrole", null),
        };

        var result = AdGroupDirectory.MergeGroups(direct, authorization);

        Assert.Equal(new[] { "Direct", "MailingList", "NestedRole", "Primary" }, result.Groups.Select(g => g.Name));
        Assert.Equal("Описание", result.Groups[0].Description);
        Assert.False(result.Truncated);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void MergeGroups_SkipsBrokenEntryAndContinuesBothSources(bool failOnMoveNext, bool operationError)
    {
        Exception error = operationError ? new PrincipalOperationException("secret") : new NoMatchingPrincipalException("secret");
        var source = new FaultyGroups(error, failOnMoveNext);
        var skipped = 0;
        var result = AdGroupDirectory.MergeGroups(
            new[] { new AdGroupInfo("DIRECT", null) },
            AdGroupDirectory.ReadGroupEntries(source, group => group, () => skipped++));

        Assert.Equal(new[] { "DIRECT", "NestedRole" }, result.Groups.Select(g => g.Name));
        Assert.Equal(1, skipped);
        Assert.True(source.Disposed);
        Assert.Null(result.FatalError);
    }

    [Fact]
    public void ReadGroupEntries_SkipsPropertyReadFailure()
    {
        var skipped = 0;
        var groups = AdGroupDirectory.ReadGroupEntries(new[] { "Direct", "Broken", "Primary" },
            name => name == "Broken" ? throw new PrincipalOperationException("secret") : new AdGroupInfo(name, null),
            () => skipped++).ToList();

        Assert.Equal(new[] { "Direct", "Primary" }, groups.Select(g => g.Name));
        Assert.Equal(1, skipped);
    }

    [Fact]
    public void ReadGroupEntries_StopsWhenEnumeratorCannotAdvance()
    {
        var source = new FaultyGroups(new PrincipalOperationException("secret"), repeatError: true);
        var skipped = 0;
        var result = AdGroupDirectory.MergeGroups(
            AdGroupDirectory.ReadGroupEntries(source, group => group, () => skipped++),
            new[] { new AdGroupInfo("Primary", null) });

        Assert.Equal("Primary", Assert.Single(result.Groups).Name);
        Assert.InRange(skipped, 1, 10);
        Assert.True(source.Disposed);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(1326)]
    [InlineData(8250)]
    public void ReadGroupEntries_DoesNotHideDirectoryFailures(int code)
    {
        var error = new PrincipalOperationException("secret", null, code);
        var source = new FaultyGroups(error);
        var groups = AdGroupDirectory.ReadGroupEntries(source, group => group,
            () => throw new InvalidOperationException("Ошибка каталога не должна пропускаться"));

        Assert.Same(error, Assert.Throws<PrincipalOperationException>(() => groups.ToList()));
        Assert.True(source.Disposed);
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
        // У распознанных причин техническому тексту делать нечего: выше уже сказано, что делать.
        Assert.DoesNotContain("Подробности", AdGroupDirectory.DescribeError(new AuthenticationException("ldap"), "Elita"));
        // А нераспознанная причина без своей сути не диагностируется вовсе — её показываем.
        var unknown = AdGroupDirectory.DescribeError(new Exception("загадка"), "Elita");
        Assert.Contains("Elita", unknown);
        Assert.Contains("Подробности", unknown);
        Assert.Contains("загадка", unknown);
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

    [Fact]
    public void FindUser_TriesOriginalThenShortLoginThenUpnAndStopsAtFirstMatch()
    {
        var calls = new List<(IdentityType, string)>();
        var expected = new object();
        var result = AdGroupDirectory.FindUser("elita.local", @" Elita\ivanov ", (type, value) =>
        {
            calls.Add((type, value));
            return type == IdentityType.UserPrincipalName && value == "ivanov@elita.local" ? expected : null;
        });

        Assert.Same(expected, result);
        Assert.Equal(new[]
        {
            (IdentityType.SamAccountName, @"Elita\ivanov"),
            (IdentityType.UserPrincipalName, @"Elita\ivanov"),
            (IdentityType.Name, @"Elita\ivanov"),
            (IdentityType.SamAccountName, "ivanov"),
            (IdentityType.UserPrincipalName, "ivanov"),
            (IdentityType.Name, "ivanov"),
            (IdentityType.UserPrincipalName, "ivanov@elita.local"),
        }, calls);
    }

    [Theory]
    [InlineData("ivanov", IdentityType.SamAccountName)]
    [InlineData("ivanov@alternate.local", IdentityType.UserPrincipalName)]
    public void FindUser_UsesOriginalIdentityFirst(string login, IdentityType expectedType)
    {
        var expected = new object();
        var calls = 0;
        var result = AdGroupDirectory.FindUser("elita.local", login, (type, value) =>
        {
            calls++;
            Assert.Equal(expectedType, type);
            Assert.Equal(login, value);
            return expected;
        });

        Assert.Same(expected, result);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(IdentityType.SamAccountName)]
    [InlineData(IdentityType.Name)]
    public void FindUser_CanResolveShortLoginWithExplicitIdentityType(IdentityType matchingType)
    {
        var expected = new object();
        var result = AdGroupDirectory.FindUser("elita.local", @"Elita\ivanov", (type, value) =>
            type == matchingType && value == "ivanov" ? expected : null);

        Assert.Same(expected, result);
    }

    [Fact]
    public void FindUser_WhenAllIdentitiesMissReturnsNullAndListsAttemptedNames()
    {
        var calls = new List<string>();
        var result = AdGroupDirectory.FindUser<object>("elita.local", @"Elita\ivanov", (_, value) =>
        {
            calls.Add(value);
            return null;
        });
        var message = AdGroupDirectory.UserNotFound("elita.local", @"Elita\ivanov");

        Assert.Null(result);
        foreach (var name in calls.Distinct()) Assert.Contains($"«{name}»", message);
        Assert.Contains("не найден", message);
        Assert.Contains("Проверьте домен и логин", message);
    }

    [Fact]
    public void PickerStatus_DistinguishesUserWithoutGroupsFromEmptySearch()
    {
        var empty = new AdGroupList([], false, null);

        var mine = AdGroupPickerDialog.BuildStatus(empty, true, @"Elita\ivanov");
        var search = AdGroupPickerDialog.BuildStatus(empty, false, @"Elita\ivanov");

        Assert.Contains(@"Пользователь «Elita\ivanov» найден, но групп у него нет", mine);
        Assert.Contains("администратором домена", mine);
        Assert.StartsWith("Группы не найдены", search);
    }

    [Fact]
    public void PickerStatus_ShowsFailureOrIncompleteResultInsteadOfClaimingNoMembership()
    {
        var failure = AdGroupDirectory.UserNotFound("elita.local", "ivanov");
        Assert.Equal(failure, AdGroupPickerDialog.BuildStatus(new AdGroupList([], false, failure), true, "ivanov"));

        var incomplete = AdGroupPickerDialog.BuildStatus(
            new AdGroupList([], false, null, "Обратитесь к администратору домена."), true, "ivanov");
        Assert.Contains("получить полностью не удалось", incomplete);
        Assert.Contains("Обратитесь к администратору домена", incomplete);
        Assert.DoesNotContain("групп у него нет", incomplete);
    }

    [Fact]
    public void PickerStatus_TruncationSuggestsNameSearch()
    {
        var result = new AdGroupList([new AdGroupInfo("Group", null)], true, null);
        var status = AdGroupPickerDialog.BuildStatus(result, true, "ivanov");

        Assert.Contains("Достигнут предел списка", status);
        Assert.Contains("Уточните поиск по имени кнопкой «Искать»", status);
    }

    private sealed class FaultyGroups(Exception error, bool failOnMoveNext = false, bool repeatError = false)
        : IEnumerable<AdGroupInfo>
    {
        public bool Disposed { get; private set; }

        public IEnumerator<AdGroupInfo> GetEnumerator() => new Enumerator(this);
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private sealed class Enumerator(FaultyGroups owner) : IEnumerator<AdGroupInfo>
        {
            private int _position = -1;

            public bool MoveNext()
            {
                if (owner.RepeatError) throw owner.Error;
                _position++;
                if (_position == 1 && owner.FailOnMoveNext) throw owner.Error;
                return _position < 3;
            }

            public AdGroupInfo Current => _position switch
            {
                0 => new AdGroupInfo("Direct", null),
                1 => throw owner.Error,
                2 => new AdGroupInfo("NestedRole", null),
                _ => throw new InvalidOperationException(),
            };

            object IEnumerator.Current => Current;
            public void Reset() => throw new NotSupportedException();
            public void Dispose() => owner.Disposed = true;
        }

        private Exception Error => error;
        private bool FailOnMoveNext => failOnMoveNext;
        private bool RepeatError => repeatError;
    }
}
