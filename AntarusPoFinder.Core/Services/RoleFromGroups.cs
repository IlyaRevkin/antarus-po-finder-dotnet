using System.Collections.Generic;
using System.Linq;

namespace AntarusPoFinder.Core.Services;

/// <summary>Роль приложения по списку групп пользователя, пришедшему из токена корпоративного входа
/// (<see cref="OidcIdentityProvider"/>). Настройки те же самые, что у AD-входа — ad_group_superadmin / ad_group_administrator
/// / ad_group_programmer / ad_group_naladchik: заводить второй набор полей ради того же вопроса «какая
/// группа означает какую роль» смысла нет, а с федерацией AD в Keycloak это буквально те же группы.
///
/// Отличие от <c>WindowsGroupAuth.DetectRoleForUser</c> ровно одно: там членство спрашивают у самого
/// домена, здесь оно уже пришло claim'ом — поэтому проверка чистая, без похода в сеть, и потому
/// вынесена в Core и покрыта тестами.
///
/// Два правила, из-за которых это не однострочник:
/// 1. **Сначала самая привилегированная роль** — как и у AD: человек в группе админов и в группе
///    наладчиков должен получить админа, а не наоборот.
/// 2. **Keycloak отдаёт группы путём** («/Antarus/ПО Finder/Администраторы»), а в настройке записано
///    имя группы. Поэтому сравниваем и полное значение, и последний сегмент пути.
///
/// Никто не совпал (или группы не настроены) — null: вызывающая сторона откатывается на ростер
/// приложения, где новый человек получает МИНИМАЛЬНУЮ роль. Так и решили: без совпадения — минимум,
/// а не «пусть будет программист».</summary>
public static class RoleFromGroups
{
    // Эта корпоративная группа объединяет разработку и наладку и не удостоверяет роль Finder.
    // В прежней конфигурации она была ошибочно указана только для superadmin.
    public const string SharedCorporateGroup = "ANT Антарус разработка и наладка АСУТП";
    /// <summary>Роли от самой привилегированной к самой обычной — порядок разбора.</summary>
    public static readonly string[] RolesHighestFirst = { "superadmin", "administrator", "programmer", "naladchik" };

    public static string? Detect(ConfigService cfg, IEnumerable<string>? groups)
    {
        if (groups is null) return null;
        var claimed = groups.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).ToList();
        if (claimed.Count == 0) return null;

        foreach (var role in RolesHighestFirst)
        {
            var configured = cfg.Get($"ad_group_{role}").Trim();
            if (configured.Length == 0 || IsSharedGroup(cfg, role)) continue;
            if (claimed.Any(g => Matches(g, configured))) return role;
        }
        return null;
    }

    /// <summary>Одна группа для нескольких ролей не определяет, какая из них принадлежит человеку.</summary>
    public static bool IsSharedGroup(ConfigService cfg, string role)
    {
        var group = cfg.Get($"ad_group_{role}").Trim();
        return group.Length > 0 && (GroupNamesMatch(group, SharedCorporateGroup) || RolesHighestFirst.Any(other => other != role &&
            !string.IsNullOrWhiteSpace(cfg.Get($"ad_group_{other}")) &&
            Matches(group, cfg.Get($"ad_group_{other}").Trim())));
    }

    public static bool HasSharedMembership(ConfigService cfg, IEnumerable<string>? groups) =>
        groups is not null && groups.Where(g => !string.IsNullOrWhiteSpace(g)).Any(g =>
            RolesHighestFirst.Any(role => IsSharedGroup(cfg, role) && Matches(g.Trim(), cfg.Get($"ad_group_{role}").Trim())));

    private static bool Matches(string claimed, string configured) =>
        string.Equals(claimed, configured, StringComparison.OrdinalIgnoreCase)
        || (!(IsDn(claimed) && IsDn(configured)) &&
            string.Equals(LastSegment(claimed), LastSegment(configured), StringComparison.OrdinalIgnoreCase));

    private static bool IsDn(string value) => value.TrimStart().StartsWith("CN=", StringComparison.OrdinalIgnoreCase) && value.Contains(',');

    public static bool GroupNamesMatch(string a, string b) => Matches(a.Trim(), b.Trim());

    private static string LastSegment(string value)
    {
        var trimmed = value.Trim().Trim('/');
        var slash = trimmed.LastIndexOf('/');
        var segment = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        if (!segment.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)) return segment;
        var chars = new System.Text.StringBuilder();
        var escaped = false;
        foreach (var ch in segment.AsSpan(3))
        {
            if (escaped) { chars.Append(ch); escaped = false; continue; }
            if (ch == '\\') { escaped = true; continue; }
            if (ch == ',') break;
            chars.Append(ch);
        }
        return chars.ToString().Trim();
    }
}
