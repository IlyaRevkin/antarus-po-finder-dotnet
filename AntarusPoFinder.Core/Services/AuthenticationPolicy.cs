using System.Collections.Generic;

namespace AntarusPoFinder.Core.Services;

/// <summary>Источник личности и сопоставление её групп ролям — единая граница доверия.
/// Защиты одной группы недостаточно: подмена проверяющего сервера даёт тот же обход.</summary>
public static class AuthenticationPolicy
{
    public const string ReadOnlyNotice =
        "Домен, способ и адрес проверки, группы ролей, параметры OIDC и требование входа " +
        "определяют, кому программа доверяет проверку входа и выдачу ролей. " +
        "Изменять их может только супер-администратор. Для вас они доступны только для чтения. " +
        "Срок повторного входа можно менять отдельно.";

    public const string SaveDeniedMessage =
        "Изменить источник проверки входа и правила выдачи ролей может только супер-администратор. " +
        "Обратитесь к нему, чтобы изменить эти настройки.";

    public static bool CanEdit(string? role) => AppSessions.IsSuperAdmin(role);

    public static bool IsPolicyKey(string key) => key is
        "ad_domain" or "ad_auth_mode" or "ad_http_url" or
        "ad_group_superadmin" or "ad_group_administrator" or "ad_group_programmer" or "ad_group_naladchik" or
        "oidc_authority" or "oidc_client_id" or "oidc_groups_claim" or "ad_require_login";
}

public partial class ConfigService
{
    /// <summary>Проверка стоит на записи в Core, чтобы прямой вызов обработчика GUI не обходил
    /// запрет. Весь набор проверяется до первой записи — частичного сохранения при отказе нет.</summary>
    public bool TrySaveAuthenticationPolicy(string? actorRole, IReadOnlyDictionary<string, string> changes,
        out string message)
    {
        if (!AuthenticationPolicy.CanEdit(actorRole))
        {
            message = AuthenticationPolicy.SaveDeniedMessage;
            return false;
        }

        foreach (var key in changes.Keys)
            if (!AuthenticationPolicy.IsPolicyKey(key))
                throw new ArgumentException("Настройка не относится к политике входа.", nameof(changes));

        foreach (var (key, value) in changes)
            Set(key, value);

        message = "";
        return true;
    }
}
