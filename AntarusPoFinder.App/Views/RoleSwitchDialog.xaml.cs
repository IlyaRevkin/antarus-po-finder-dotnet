using System.Windows;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

public record RoleOption(string RoleId, string Label);

public partial class RoleSwitchDialog : Window
{
    private readonly AppServices _services;
    private readonly ConfigService _cfg;
    private readonly Database _db;
    private readonly IAdCredentialValidator _adValidator;

    public string? SelectedRole { get; private set; }

    /// <summary>adValidator defaults to whatever Настройки → Общие → «Способ проверки» currently
    /// selects (see AdCredentialValidatorFactory — LDAP, HTTP or both) — tests pass a fake instead,
    /// since the app has no access to a real AD domain/web server in a sandbox (see
    /// AppUserAuthServiceTests in AntarusPoFinder.Tests for the login-logic coverage this enables;
    /// this dialog itself is only exercised live, with the default validator, against a real or
    /// unreachable domain/server).</summary>
    public RoleSwitchDialog(AppServices services, string currentRole, IAdCredentialValidator? adValidator = null)
    {
        InitializeComponent();
        _services = services;
        _cfg = services.Cfg;
        _db = services.Db;
        _adValidator = adValidator ?? AdCredentialValidatorFactory.Create(_cfg);

        foreach (var (roleId, label) in RolesConfig.Roles)
            RoleCombo.Items.Add(new RoleOption(roleId, label));
        RoleCombo.SelectedValue = currentRole;

        var configuredDomain = _cfg.Get("ad_domain");
        AdDomainInput.Text = Services.MachineDomainProbe.Suggest(configuredDomain);
        DetectedDomainText.Text = MachineDomain.Hint(Services.MachineDomainProbe.Current(), configuredDomain);

        RememberCombo.ItemsSource = RememberOptions.All(_cfg.AdRequireLoginDefaultDays());
        RememberCombo.SelectedValuePath = "Key";
        RememberCombo.SelectedValue = RememberOptions.DefaultKey;
    }

    /// <summary>Best-effort personalization, not a security check: if this login already chose a
    /// "remember me" duration on this machine before, pre-select it instead of always defaulting
    /// back to "как задано администратором" — see RecordRememberChoice for where it's saved.</summary>
    private void AdLoginInput_LostFocus(object sender, RoutedEventArgs e)
    {
        var login = AdLoginInput.Text.Trim();
        if (login.Length == 0) return;

        var session = _db.GetAdLoginSession(AppUserAuthService.NormalizeAdLogin(login));
        RememberCombo.SelectedValue = session?.Mode switch
        {
            AntarusPoFinder.Core.Services.AdSessionMode.Always => RememberOptions.AlwaysKey,
            AntarusPoFinder.Core.Services.AdSessionMode.Custom => session.CustomDays.ToString(),
            _ => RememberOptions.DefaultKey,
        };
    }

    private void RememberCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        RememberAlwaysWarning.Visibility = (string?)RememberCombo.SelectedValue == RememberOptions.AlwaysKey
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Persists whatever the "Запомнить вход" combo is currently set to for this login on
    /// this machine — called right after a successful AD auth, both from the AD-group branch and the
    /// app-roster branch of <see cref="AdAuth_Click"/>, and also mirrored in AdStartupLoginDialog for
    /// the mandatory-gate path (see AdSessionService for the shared expiry logic).</summary>
    private void RecordRememberChoice(string normalizedLogin)
    {
        var key = (string?)RememberCombo.SelectedValue ?? RememberOptions.DefaultKey;
        var mode = key switch
        {
            RememberOptions.AlwaysKey => AntarusPoFinder.Core.Services.AdSessionMode.Always,
            RememberOptions.DefaultKey => AntarusPoFinder.Core.Services.AdSessionMode.Default,
            _ => AntarusPoFinder.Core.Services.AdSessionMode.Custom,
        };
        var customDays = mode == AntarusPoFinder.Core.Services.AdSessionMode.Custom && int.TryParse(key, out var d) ? d : 0;
        AntarusPoFinder.Core.Services.AdSessionService.RecordLogin(
            _db, normalizedLogin, mode, customDays, _cfg.AdRequireLoginDefaultDays(), System.DateTime.Now);
        _cfg.SetAdLastLogin(normalizedLogin);
    }

    /// <summary>Способ 1 (Часть 1) — AD-группа, если настроена и логин в неё входит, побеждает: это
    /// то, что видит и поддерживает IT, если вообще поддерживает. Способ 2 (Часть 2) — собственный
    /// ростер приложения — подхватывает всех остальных, включая самый первый вход этого логина, без
    /// участия IT и без блокировки/ожидания одобрения администратора. Оба способа используют один и
    /// тот же ввод (домен/логин/пароль) и одну и ту же проверку пароля — отличается только то,
    /// откуда берётся роль после успешной проверки.</summary>
    private void AdAuth_Click(object sender, RoutedEventArgs e)
    {
        // Домен берём из доверенной политики, а не из доступного до входа элемента GUI.
        var domain = Services.MachineDomainProbe.Suggest(_cfg.Get("ad_domain"));
        var login = AdLoginInput.Text.Trim();
        var password = AdPasswordInput.Password;

        if (string.IsNullOrEmpty(domain) || string.IsNullOrEmpty(login))
        {
            ErrorText.Text = "Укажите домен и логин.";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        if (!_adValidator.Validate(domain, login, password, out var authError))
        {
            ErrorText.Text = authError ?? "Не удалось войти — проверьте логин и пароль.";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        var normalized = AppUserAuthService.NormalizeAdLogin(login);

        var groupRole = WindowsGroupAuth.DetectRoleForUser(_cfg, domain, login, password, out var groupSnapshot, out var sharedMembership);
        if (groupRole is not null)
        {
            RecordRememberChoice(normalized);
            _services.CurrentAdLogin = normalized;
            // Та же причина, что и в окне входа: роль из группы обязана доехать до ростера, иначе
            // «Настройки → Пользователи» показывают прошлогоднюю правду.
            RememberGroupRole(_services, _cfg, normalized, groupRole, login, domain);
            _ = AdGroupSnapshot.SaveAfterLoginAsync(_services, normalized, domain, groupSnapshot);
            SelectedRole = groupRole;
            DialogResult = true;
            return;
        }

        var isNewUser = _db.FindAppUserByLogin(normalized) is null;
        if (isNewUser && sharedMembership)
        {
            ErrorText.Text = "Общая AD-группа не определяет роль. Попросите администратора назначить её в списке пользователей.";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        var user = _db.TouchOrCreateAppUser(normalized);
        // Тот же факт, что и в окне входа: из какого домена человек вошёл (см. AppUser.LogonDomain).
        if (user.Id is not null) _db.RecordAppUserLogonDomain(user.Id.Value, domain);
        _ = AdGroupSnapshot.SaveAfterLoginAsync(_services, normalized, domain, groupSnapshot);

        // Best-effort — see ConfigSyncService.PushAppUsersOnly: this machine may not be an
        // administrator (the only role with a full config push), so without this, a brand new AD
        // login here would sit in this machine's local roster forever and never reach any other
        // machine, including the administrator's own "Пользователи" list. Never blocks login on a
        // slow/unreachable share.
        try { ConfigSyncService.PushAppUsersOnly(_services, _cfg.RootPath(), $"{login} ({RolesConfig.RoleLabel(user.Role)})"); }
        catch { /* share unreachable — next successful login or manual retry will catch it up */ }

        if (isNewUser)
            AppMessageBox.Show(
                $"Первый вход «{login}» — назначена роль «{RolesConfig.RoleLabel(user.Role)}».\n" +
                "Администратор может изменить её в Настройки → Пользователи.",
                "Новый пользователь", MessageBoxButton.OK, MessageBoxImage.Information);

        RecordRememberChoice(normalized);
        _services.CurrentAdLogin = normalized;
        SelectedRole = user.Role;
        DialogResult = true;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (RoleCombo.SelectedItem is not RoleOption selected)
            return;

        var password = PasswordInput.Password;
        string? error = selected.RoleId switch
        {
            "superadmin" when !_cfg.VerifySuperAdminPassword(password) => "Неверный пароль супер-администратора.",
            "administrator" when !_cfg.VerifyAdminPassword(password) => "Неверный пароль администратора.",
            "programmer" when !_cfg.VerifyProgrammerPassword(password) => "Неверный пароль программиста.",
            _ => null,
        };

        if (error is not null)
        {
            ErrorText.Text = error;
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        SelectedRole = selected.RoleId;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>Записать в ростер того, чью роль дала AD-группа.
    ///
    /// <b>Баг, который это чинит.</b> Когда роль приходит из группы AD, вход проходил мимо ростера
    /// целиком: строку не заводили и роль в ней не трогали. Поэтому в «Настройки → Пользователи»
    /// администратор видел не то, что есть на самом деле: тех, кто всегда входит по группе, в
    /// списке не было вовсе, а у заведённых когда-то раньше висела СТАРАЯ сохранённая роль —
    /// «наладчик» у человека, который давно админ по группе. Жалоба Ильи дословно: «роли не
    /// релевантные, у меня и ещё 2 людей админ а отображается наладчик, ещё нескольких
    /// пользователей вообще не видно».
    ///
    /// Источник истины — группа: если она сказала «администратор», в ростере обязано стоять то же.
    /// Поэтому роль здесь перезаписывается, а не дополняется. Время правки проставляется заново,
    /// чтобы запись выиграла слияние на чужой машине (там сравнение идёт по role_updated_at).
    ///
    /// Всё best-effort: ростер — это отчёт для администратора, и он не имеет права не пустить
    /// человека в программу, если сеть или диск сейчас недоступны.</summary>
    private static void RememberGroupRole(AppServices services, ConfigService cfg, string normalizedLogin, string role, string shownLogin, string domain)
    {
        try
        {
            // Источник роли — «домен»: иначе эта же роль выглядела бы в таблице как решение
            // администратора, и сверка с доменом («Обновить из домена») не отличала бы
            // подтверждённую группой строку от выставленной руками.
            var user = services.Db.TouchOrCreateAppUser(normalizedLogin, roleSource: AppUserRoleSource.Domain);
            if (user.Id is not null && (!string.Equals(user.Role, role, StringComparison.Ordinal)
                                        || user.RoleSource != AppUserRoleSource.Domain))
                services.Db.SetAppUserRole(user.Id.Value, role, AppUserRoleSource.Domain);

            // Откуда он вошёл — отдельный факт от роли (см. AppUser.LogonDomain).
            if (user.Id is not null) services.Db.RecordAppUserLogonDomain(user.Id.Value, domain);

            try { ConfigSyncService.PushAppUsersOnly(services, cfg.RootPath(), $"{shownLogin} ({RolesConfig.RoleLabel(role)})"); }
            catch { /* диск недоступен — уедет со следующим входом или ручной отправкой */ }
        }
        catch (Exception)
        {
            // Ростер — отчёт, а не пропуск: его поломка не имеет права мешать человеку войти.
        }
    }
}
