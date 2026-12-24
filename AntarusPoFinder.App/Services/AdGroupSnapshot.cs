using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Services;

internal static class AdGroupSnapshot
{
    internal const string Failed = "Сведения о группах не снялись: каталог не отдал список.";

    // Подсказки вычисляем без WPF: для чтения сохранённых сведений окно и каталог не нужны.
    internal static List<AdGroupInfo> ObservedGroups(IEnumerable<AppUser> users, string domain, string filter) =>
        users.Where(u => u.AdGroupsCapturedAt.Length > 0 &&
                         string.Equals(u.AdGroupsDomain, domain.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(u => u.AdGroupsCapturedAt, StringComparer.Ordinal)
            .SelectMany(u => Database.NormalizeAdGroups(u.AdGroups)
                .Where(g => g.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(g => new AdGroupInfo(g, $"{u.AdLogin}; снимок {u.AdGroupsCapturedAt}")))
            .DistinctBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public static Task SaveAfterLoginAsync(AppServices services, string login, string domain,
        Task<AdGroupList> collection) => SaveAsync(services.Db, login, domain, collection,
        () => ConfigSyncService.TryPushAppUsers(services, services.Cfg.RootPath(), login, login));

    internal static async Task SaveAsync(Database db, string login, string domain,
        Task<AdGroupList> collection, Action publish)
    {
        // Обработчик входа не ждёт каталог; сохранение отдаём очереди UI. Продолжение остаётся
        // в UI-контексте: общая SQLite-связь приложения не предназначена для параллельной записи.
        await Task.Yield();
        try
        {
            AdGroupList result;
            try { result = await collection; }
            catch { result = new AdGroupList(new(), false, Failed); }

            var status = result.FatalError is not null ? Failed
                : result.Truncated ? "Список групп неполный: достигнут предел чтения каталога."
                : result.Warning is not null ? "Список групп может быть неполным: часть сведений каталог не отдал."
                : "";
            if (status.Length > 0) AppLog.Warn(AppLog.AreaApp, $"Группы пользователя {login}: {status}");
            db.RecordAppUserGroups(login, result.FatalError is null ? result.Groups.Select(g => g.Name) : null,
                domain, result.ObservedAt.Length > 0 ? result.ObservedAt : DateTime.UtcNow.ToString("O"), status);
            // Снимок часто готов уже после первоначальной отправки ростера. Повторяем именно
            // узкий обмен, иначе неадминистратор не сможет доставить его на другие машины.
            publish();
        }
        catch
        {
            // Закрытие приложения или недоступная общая папка не должны срывать вход.
            // Сохранённый локально снимок уедет при следующем обмене.
        }
    }
}
