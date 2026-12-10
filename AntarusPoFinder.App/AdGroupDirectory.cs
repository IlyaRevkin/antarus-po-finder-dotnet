using System.ComponentModel;
using System.DirectoryServices;
using System.DirectoryServices.AccountManagement;
using System.DirectoryServices.Protocols;
using System.Security.Authentication;

namespace AntarusPoFinder.App;

public record AdGroupInfo(string Name, string? Description);

public record AdGroupList(List<AdGroupInfo> Groups, bool Truncated, string? FatalError,
    string? Warning = null)
{
    // Время чтения отделено от времени сохранения: UI может быть занят другим диалогом.
    internal string ObservedAt { get; init; } = "";
}

public static class AdGroupDirectory
{
    internal const int MaximumGroups = 5000;

    public static AdGroupList Search(string domain, string? login, string? password,
        string? nameFilter, int limit = MaximumGroups)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        if (string.IsNullOrWhiteSpace(domain)) return Failure("Укажите домен.");
        try
        {
            using var ctx = CreateContext(domain, login, password);
            var filter = nameFilter?.Trim();
            using var template = new GroupPrincipal(ctx)
            {
                Name = string.IsNullOrWhiteSpace(filter) ? "*" : "*" + filter + "*",
            };
            using var searcher = new PrincipalSearcher(template);
            // Лимит показа не должен ограничивать выборку до сортировки. Дополнительная
            // запись отличает достижение жёсткого потолка от действительно полного списка.
            var ldap = (DirectorySearcher)searcher.GetUnderlyingSearcher();
            ldap.SizeLimit = MaximumGroups + 1;
            ldap.PageSize = 1000;
            using var results = searcher.FindAll();
            return PrepareList(ReadGroups(results), null, limit);
        }
        catch (Exception ex)
        {
            return Failure(DescribeError(ex, domain));
        }
    }

    public static AdGroupList GroupsOfUser(string domain, string? login, string? password, string ofLogin)
    {
        if (string.IsNullOrWhiteSpace(domain)) return Failure("Укажите домен.");
        if (string.IsNullOrWhiteSpace(ofLogin)) return Failure("Укажите доменный логин, чтобы найти его группы.");
        try
        {
            using var ctx = CreateContext(domain, login, password);
            using var user = FindUser(domain, ofLogin,
                (type, identity) => UserPrincipal.FindByIdentity(ctx, type, identity), out var lookupError);
            if (user is null)
                return Failure(lookupError is null
                    ? UserNotFound(domain, ofLogin)
                    : DescribeError(lookupError, domain));
            return ReadUserGroups(user);
        }
        catch (Exception ex)
        {
            return Failure(DescribeError(ex, domain));
        }
    }

    /// <summary>Использует уже найденную учётную запись: при входе новое соединение не нужно.
    /// Владение principal и контекстом остаётся у вызывающего кода.</summary>
    public static AdGroupList GroupsOfUser(UserPrincipal user)
    {
        try { return ReadUserGroups(user); }
        catch
        {
            // Для попутного сбора не выводим технические сообщения: они могут содержать
            // реквизиты запроса, а вход должен продолжаться независимо от ответа каталога.
            return Failure("Сведения о группах не снялись: каталог не отдал список.");
        }
    }

    private static AdGroupList ReadUserGroups(UserPrincipal user)
    {
        using var groups = user.GetGroups();
        var skipped = false;
        // Прямые группы сохраняют в том числе рассылки, а авторизационные добавляют
        // вложенное членство и основную группу, через которые часто выдают роли.
        var direct = ReadGroupEntries(groups, ReadGroup, () => skipped = true).ToList();
        // Авторизационные группы каталог отдаёт не всем и не всегда: запрос требует
        // больше прав и чаще падает. Его отказ не должен отнимать у человека прямые
        // группы, которые уже прочитаны, — иначе починка вложенности сломала бы
        // работавший случай. Поэтому неудача здесь понижается до предупреждения.
        List<AdGroupInfo> nested;
        try
        {
            using var authorizationGroups = user.GetAuthorizationGroups();
            nested = ReadGroupEntries(authorizationGroups, ReadGroup, () => skipped = true).ToList();
        }
        catch (Exception ex) when (ex is PrincipalOperationException or NoMatchingPrincipalException
                                      or UnauthorizedAccessException)
        {
            nested = new List<AdGroupInfo>();
            skipped = true;
        }
        var result = MergeGroups(direct, nested);
        return result with { Warning = skipped
            ? "Часть сведений о членстве каталог не отдал, список может быть неполным. Если нужной группы нет — найдите её кнопкой «Искать» по имени."
            : null };
    }

    private static PrincipalContext CreateContext(string domain, string? login, string? password) =>
        string.IsNullOrWhiteSpace(login)
            ? new PrincipalContext(ContextType.Domain, domain.Trim())
            : new PrincipalContext(ContextType.Domain, domain.Trim(), login.Trim(), password);

    internal static string UserIdentity(string login) => login.Trim()[(login.Trim().LastIndexOf('\\') + 1)..];

    internal static IEnumerable<(IdentityType Type, string Value)> UserIdentities(string domain, string login)
    {
        var shortLogin = UserIdentity(login);
        var upn = shortLogin.Contains('@') ? shortLogin : $"{shortLogin}@{domain.Trim()}";
        // UPN может отличаться от sAMAccountName, поэтому исходное имя проверяем раньше
        // производных вариантов, а тип задаём явно, чтобы исключить неоднозначное угадывание.
        foreach (var value in new[] { login.Trim(), shortLogin, upn }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            yield return (value.Contains('@') ? IdentityType.UserPrincipalName : IdentityType.SamAccountName, value);
            yield return (value.Contains('@') ? IdentityType.SamAccountName : IdentityType.UserPrincipalName, value);
            yield return (IdentityType.Name, value);
        }
    }

    /// <summary>Перебирает варианты имени. Неудача ОДНОЙ попытки не должна прекращать перебор:
    /// каталог отвечает отказом на неподходящий тип имени (а по отображаемому имени может
    /// найти сразу несколько объектов), и раньше такая попытка хоронила весь запрос, хотя
    /// следующий вариант имени нашёл бы человека. Накопленную ошибку отдаём наружу только
    /// тогда, когда не сработал ни один вариант.</summary>
    internal static T? FindUser<T>(string domain, string login, Func<IdentityType, string, T?> find,
        out Exception? lastError) where T : class
    {
        lastError = null;
        foreach (var (type, value) in UserIdentities(domain, login))
        {
            try
            {
                var user = find(type, value);
                if (user is not null) return user;
            }
            catch (Exception ex) when (ex is MultipleMatchesException or ArgumentException
                                          or PrincipalOperationException or NoMatchingPrincipalException)
            {
                lastError ??= ex;
            }
        }
        return null;
    }

    internal static T? FindUser<T>(string domain, string login, Func<IdentityType, string, T?> find) where T : class =>
        FindUser(domain, login, find, out _);

    internal static string UserNotFound(string domain, string login)
    {
        var names = UserIdentities(domain, login).Select(i => i.Value).Distinct(StringComparer.OrdinalIgnoreCase);
        return $"Пользователь в домене «{domain.Trim()}» не найден. Проверены имена: {string.Join(", ", names.Select(n => $"«{n}»"))}. Проверьте домен и логин; попробуйте полный UPN (логин@домен).";
    }

    private static AdGroupInfo? ReadGroup(Principal principal)
    {
        using (principal)
        {
            if (principal is not GroupPrincipal group || string.IsNullOrWhiteSpace(group.Name)) return null;
            // Состав группы для выбора имени не нужен, а GetMembers даже без рекурсии
            // обошёл бы тысячи записей и задержал диалог.
            return new AdGroupInfo(group.Name, group.Description);
        }
    }

    private static IEnumerable<AdGroupInfo> ReadGroups(IEnumerable<Principal> principals)
    {
        foreach (var principal in principals)
        {
            var group = ReadGroup(principal);
            if (group is not null) yield return group;
        }
    }

    internal static IEnumerable<AdGroupInfo> ReadGroupEntries<T>(IEnumerable<T> source,
        Func<T, AdGroupInfo?> read, Action onSkipped)
    {
        using var entries = source.GetEnumerator();
        var consecutiveErrors = 0;
        while (true)
        {
            AdGroupInfo? group;
            try
            {
                if (!entries.MoveNext()) yield break;
                group = read(entries.Current);
                consecutiveErrors = 0;
            }
            catch (Exception ex) when (IsGroupEntryError(ex))
            {
                // AccountManagement разрешает SID лениво, поэтому ошибка возможна и в
                // MoveNext/Current. foreach с внешним catch потерял бы остаток перечисления.
                onSkipped();
                // Повреждённый перечислитель может не продвигаться после ошибки.
                // Не держим диалог в бесконечном цикле, но даём пропустить отдельные записи.
                if (++consecutiveErrors >= 10) yield break;
                continue;
            }
            if (group is not null) yield return group;
        }
    }

    internal static AdGroupList MergeGroups(IEnumerable<AdGroupInfo> direct, IEnumerable<AdGroupInfo> authorization) =>
        PrepareList(direct.Concat(authorization).DistinctBy(g => g.Name, StringComparer.OrdinalIgnoreCase), null);

    internal static AdGroupList PrepareList(IEnumerable<AdGroupInfo> source, string? nameFilter, int limit = MaximumGroups)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var filter = nameFilter?.Trim() ?? "";
        var groups = new List<AdGroupInfo>();
        var truncated = false;
        // Каталог не обещает алфавитный порядок: ранняя обрезка теряла группы даже
        // в обычном домене. Читаем до общего потолка, затем сортируем перед лимитом показа.
        var read = 0;
        foreach (var group in source)
        {
            if (++read > MaximumGroups)
            {
                truncated = true;
                break;
            }
            if (string.IsNullOrWhiteSpace(group.Name) ||
                !group.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            groups.Add(group);
        }
        truncated |= groups.Count > limit;
        return new AdGroupList(groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Name, StringComparer.Ordinal).Take(limit).ToList(), truncated, null);
    }

    private static int Code(Exception ex) => (ex switch
    {
        PrincipalOperationException principal => principal.ErrorCode,
        LdapException ldap => ldap.ErrorCode,
        Win32Exception win32 => win32.NativeErrorCode,
        _ => ex.HResult,
    }) & 0xffff;

    private static bool IsGroupEntryError(Exception error)
    {
        if (error is not (PrincipalOperationException or NoMatchingPrincipalException)) return false;
        // Потерю связи и отказ в доступе нельзя выдавать за отдельную битую запись:
        // они должны попасть в DescribeError и подсказать пользователю следующее действие.
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException or UnauthorizedAccessException or PrincipalServerDownException ||
                Code(current) is 1326 or 86 or 49 or 0x030c or 5 or 8344 or 8453 or 50 or
                    1311 or 1355 or 1722 or 1726 or 8250 or 81 or 91) return false;
        }
        return true;
    }

    internal static string DescribeError(Exception error, string domain)
    {
        var chain = new List<Exception>();
        for (Exception? current = error; current is not null; current = current.InnerException)
            chain.Add(current);

        // AccountManagement оборачивает ошибки входа в ошибки доступности сервера.
        // Сначала проверяем вложенную причину, иначе неверный пароль выглядит как обрыв сети.
        if (chain.Any(ex => ex is AuthenticationException || Code(ex) is 1326 or 86 or 49 or 0x030c))
            return "Неверный доменный логин или пароль. Проверьте реквизиты и повторите поиск.";
        if (chain.Any(ex => ex is UnauthorizedAccessException || Code(ex) is 5 or 8344 or 8453 or 50))
            return "Недостаточно прав на чтение групп домена. Используйте другую доменную учётную запись.";
        if (chain.Any(ex => ex is PrincipalServerDownException || Code(ex) is 1311 or 1355 or 1722 or 1726 or 8250 or 81 or 91))
            return $"Домен «{domain}» не ответил — проверьте сеть, VPN и имя домена.";
        // Технический текст исключения может содержать реквизиты запроса и ничего не
        // объясняет пользователю. Не выводим его вместо понятного следующего действия.
        // Для РАСПОЗНАННЫХ причин технический текст не нужен — выше уже сказано, что делать.
        // Здесь же причина неизвестна, и без её сути ни пользователь, ни мы не сдвинемся:
        // печатаем тип и первую строку сообщения, укоротив до читаемого размера.
        return $"Не удалось прочитать группы домена «{domain}». Проверьте домен, логин и доступ к сети и повторите поиск. " +
               $"Подробности: {TechnicalSummary(error)}";
    }

    internal static string TechnicalSummary(Exception error)
    {
        var deepest = error;
        while (deepest.InnerException is not null) deepest = deepest.InnerException;
        var text = (deepest.Message ?? "").Split('\n')[0].Trim();
        if (text.Length > 200) text = text[..200] + "…";
        return $"{deepest.GetType().Name}: {text}";
    }

    private static AdGroupList Failure(string message) => new(new List<AdGroupInfo>(), false, message);
}
