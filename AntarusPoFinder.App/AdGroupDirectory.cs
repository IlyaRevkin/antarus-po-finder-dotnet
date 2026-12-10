using System.ComponentModel;
using System.DirectoryServices;
using System.DirectoryServices.AccountManagement;
using System.DirectoryServices.Protocols;
using System.Security.Authentication;

namespace AntarusPoFinder.App;

public record AdGroupInfo(string Name, string? Description);

public record AdGroupList(List<AdGroupInfo> Groups, bool Truncated, string? FatalError);

public static class AdGroupDirectory
{
    public static AdGroupList Search(string domain, string? login, string? password,
        string? nameFilter, int limit = 300)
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
            // Ограничиваем и ответ сервера, и наш обход: большой каталог нельзя целиком
            // загружать ради нескольких строк выбора. Одна лишняя строка выявляет усечение.
            var ldap = (DirectorySearcher)searcher.GetUnderlyingSearcher();
            ldap.SizeLimit = limit == int.MaxValue ? limit : limit + 1;
            ldap.PageSize = Math.Min(ldap.SizeLimit, 100);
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
            using var user = UserPrincipal.FindByIdentity(ctx, UserIdentity(ofLogin));
            if (user is null) return Failure($"Пользователь «{ofLogin.Trim()}» в домене «{domain}» не найден.");
            using var groups = user.GetGroups();
            return PrepareList(ReadGroups(groups), null, 300);
        }
        catch (Exception ex)
        {
            return Failure(DescribeError(ex, domain));
        }
    }

    private static PrincipalContext CreateContext(string domain, string? login, string? password) =>
        string.IsNullOrWhiteSpace(login)
            ? new PrincipalContext(ContextType.Domain, domain.Trim())
            : new PrincipalContext(ContextType.Domain, domain.Trim(), login.Trim(), password);

    // Контекст уже указывает домен. Для поиска по sAMAccountName нужен сам логин,
    // тогда как UPN (user@domain) AccountManagement умеет разрешать целиком.
    internal static string UserIdentity(string login) => login.Trim()[(login.Trim().LastIndexOf('\\') + 1)..];

    private static IEnumerable<AdGroupInfo> ReadGroups(IEnumerable<Principal> principals)
    {
        foreach (var principal in principals)
        {
            using (principal)
            {
                if (principal is not GroupPrincipal group || string.IsNullOrWhiteSpace(group.Name)) continue;
                // Состав группы для выбора имени не нужен, а GetMembers даже без рекурсии
                // обошёл бы тысячи записей и задержал диалог.
                yield return new AdGroupInfo(group.Name, group.Description);
            }
        }
    }

    // Сортируем только ограниченную выборку. Сортировка до ограничения заставила бы
    // перечислить весь домен; дополнительная строка нужна, чтобы не скрыть усечение.
    internal static AdGroupList PrepareList(IEnumerable<AdGroupInfo> source, string? nameFilter, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var filter = nameFilter?.Trim() ?? "";
        var groups = new List<AdGroupInfo>();
        var truncated = false;
        foreach (var group in source)
        {
            if (string.IsNullOrWhiteSpace(group.Name) ||
                !group.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            if (groups.Count == limit)
            {
                truncated = true;
                break;
            }
            groups.Add(group);
        }
        return new AdGroupList(groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Name, StringComparer.Ordinal).ToList(), truncated, null);
    }

    internal static string DescribeError(Exception error, string domain)
    {
        var chain = new List<Exception>();
        for (Exception? current = error; current is not null; current = current.InnerException)
            chain.Add(current);

        static int Code(Exception ex) => (ex switch
        {
            PrincipalOperationException principal => principal.ErrorCode,
            LdapException ldap => ldap.ErrorCode,
            Win32Exception win32 => win32.NativeErrorCode,
            _ => ex.HResult,
        }) & 0xffff;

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
        return $"Не удалось прочитать группы домена «{domain}». Проверьте домен, логин и доступ к сети и повторите поиск.";
    }

    private static AdGroupList Failure(string message) => new(new List<AdGroupInfo>(), false, message);
}
