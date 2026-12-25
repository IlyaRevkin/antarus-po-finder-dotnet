using System.Linq;

namespace AntarusPoFinder.App.ViewModels;

public static class RolesConfig
{
    /// <summary>Пункты бокового меню и блок, в котором каждый живёт (см. <see cref="NavSection"/>).
    /// Порядок — порядок кнопок внутри своего блока.
    ///
    /// РАСКЛАДКА 2.2 — ОНА ЖЕ ЕДИНСТВЕННАЯ. Замечания Ильи 16.10.2026: «все ещё висит пункт
    /// дополнительно который нужно было перенести», «для программиста перенеси загрузку прошивок
    /// а для наладчика вкладку осмотр». «Дополнительно» исчезло как секция, её пункты разошлись
    /// туда, где им место — «Хранилище» и «Тикеты» стали вкладками настроек (это сервисное, а не
    /// работа). «Загрузка ПО» ушла к программисту, «Осмотр» — к наладчику.
    ///
    /// До 2.2 здесь лежали ДВЕ раскладки — старая рабочая и бета-раскладка, выбираемые по
    /// AppIdentity.IsBeta: перестройка меню обкатывалась в бете, чтобы обычный релиз не принёс её
    /// всем недоделанной. Обкатка кончилась, раскладка выпущена, второго массива больше нет.</summary>
    private static readonly (string PageId, string Label, NavSection Section)[] AllNavItems =
    [
        ("search", "Поиск", NavSection.Main),
        // «База знаний» — общая вики предприятия. В главном блоке и у всех ролей: знать, где брать
        // прошивки и что делать при аварии, нужно и наладчику у шкафа, и программисту.
        ("knowledge", "База знаний", NavSection.Main),
        // ДЛЯ НАЛАДЧИКА
        ("inspection", "Осмотр", NavSection.Setup),
        ("params", "Параметры ПЧ/УПП", NavSection.Setup),
        ("newversions", "Модерация прошивок", NavSection.Setup),
        // Мобильный доступ — у наладчика, потому что с телефоном у шкафа стоит он.
        ("mobile", "Мобильный доступ", NavSection.Setup),
        // «ИТ» в главном списке не держим (Илья 17.12.2026: «вкладку ИТ не под поиском»): наверху
        // живёт то, ради чего программу открывают каждый день, а сервер разворачивают один раз.
        ("itServer", "ИТ", NavSection.Setup),
        // ДЛЯ ПРОГРАММИСТА
        ("upload", "Загрузка ПО", NavSection.Dev),
        ("instructions", "Инструкции", NavSection.Dev),
        ("fwbugs", "Баги прошивок", NavSection.Dev),
        // «Тикеты» и «Хранилище» в боковом меню НЕ значатся: это сервисное, а не работа. Илья
        // 16.10.2026: «хранилище не должно быть у программиста», «тикеты это сервисное это убрать
        // надо в настройки». Обе страницы живут вкладками настроек (SettingsView), открываются
        // оттуда и по-прежнему доступны тем же ролям — см. RoleAccess ниже.
    ];

    public static (string PageId, string Label, NavSection Section)[] NavItems => NavItemsFor(Core.Domain.AppIdentity.IsBeta);

    /// <summary>Раскладка меню для конкретной сборки. Отличие у неё осталось ровно одно —
    /// «Мобильный доступ»: эта страница поднимает на машине слушателя локальной сети, живьём на
    /// объекте не проверена (docs/mobile-access-plan.md) и остаётся бета-функцией. В рабочей
    /// программе пункта нет, а значит нет и единственного входа на страницу.
    ///
    /// Вместе с ним придержан и раздел «ИТ»: он делает эту машину постоянным сервером того же
    /// мобильного доступа. Выпускать пульт от функции, которой в рабочей программе нет, — значит
    /// обещать то, чего она не умеет. Уедут в рабочий канал вдвоём, после проверки на объекте.
    ///
    /// Параметр, а не чтение AppIdentity внутри: обе раскладки надо проверять независимо от того,
    /// в какой конфигурации собраны сами тесты.</summary>
    public static (string PageId, string Label, NavSection Section)[] NavItemsFor(bool beta) =>
        beta ? AllNavItems : AllNavItems.Where(n => n.PageId is not ("mobile" or "itServer")).ToArray();

    /// <summary>Все три роли работают с одним и тем же общим диском, поэтому пути и интервал
    /// синхронизации (страница "network") доступны всем — не только администратору, который раньше
    /// был единственным, кто мог их настроить через полноценные Настройки. "tickets" (баг-репорты/
    /// предложения) точно так же доступна всем ролям — что именно каждая роль видит/может там
    /// делать решается внутри TicketsView (CreatedBy-фильтр для наладчика/программиста, полный
    /// доступ и смена статуса для администратора), не через видимость самого пункта меню.
    /// "settings" тоже теперь доступна наладчику/программисту — что именно из неё видно каждой роли
    /// решается внутри SettingsView (ApplyRoleVisibility: урезанный набор вкладок + урезанное
    /// "Общие"), не через видимость самого пункта меню, тем же способом что и "tickets".
    ///
    /// Страницы "cleanup" здесь больше нет: «Чистка диска» стала вкладкой Настроек. Она
    /// переименовывает, переносит и безвозвратно удаляет файлы на общем диске, то есть чужую работу,
    /// поэтому осталась строго администраторской — теперь это видимость вкладки
    /// (SettingsView.ApplyRoleVisibility), а не строка в этом справочнике.</summary>
    public static readonly Dictionary<string, HashSet<string>> RoleAccess = new()
    {
        // «hosting» — состояние выкладки на хостинг. Наладчику там делать нечего: он инструкции не
        // выкладывает, а читает их по QR. Программист выкладывает и обязан видеть, доехало ли.
        // «fwbugs» — страница багов прошивок. Наладчик заводит их жучком на карточке и видит на
        // общей странице «Тикеты», отдельный пункт ему не нужен; правит их программист.
        // «mobile» в списках у наладчика и администратора, но пунктом меню существует только в
        // бета-раскладке выше — в рабочей программе эта строка ни на что не влияет.
        // МОДЕРАЦИИ У НАЛАДЧИКА НЕТ. Решение Ильи от 21.12.2026: «у наладчика не должно быть
        // доступа к модерации прошивок, только у админов». Там решается, какая версия пойдёт
        // людям, и решают это не те, кто её заливает и ставит, — а заодно оттуда теперь можно
        // выключить, откатить и удалить прошивку (см. FirmwareLifecycleActions), то есть цена
        // ошибки выросла. Баги прошивок наладчик по-прежнему заводит жучком на карточке.
        ["naladchik"] = ["search", "knowledge", "inspection", "params", "settings", "network", "tickets", "mobile"],
        ["programmer"] = ["search", "knowledge", "upload", "instructions", "params", "settings", "network", "hosting", "tickets", "fwbugs"],
        ["administrator"] = ["search", "knowledge", "inspection", "newversions", "upload", "instructions", "params", "settings", "network", "hosting", "tickets", "fwbugs", "mobile", "itServer"],
        ["superadmin"] = ["search", "knowledge", "inspection", "newversions", "upload", "instructions", "params", "settings", "network", "hosting", "tickets", "fwbugs", "mobile", "it", "itServer"],
        // РОЛЬ ИТ — тот, кто разворачивает программу на сервере. Решение Ильи от 21.12.2026:
        // ПОКА ЧТО она такая же, как у супер-администратора. Прежний урезанный набор (сервер,
        // мобильный доступ, сеть, настройки, поиск) оказался на практике недостаточным: разворот
        // упирается то в прошивки, то в хостинг, и айтишник каждый раз шёл просить чужую учётку.
        // Когда станет видно, чего ему реально не хватает, набор можно будет сузить обратно —
        // см. AppSessions.ItAdminRole, там же приравнивание к супер-администратору по правам.
        ["itadmin"] = ["search", "knowledge", "inspection", "newversions", "upload", "instructions", "params", "settings", "network", "hosting", "tickets", "fwbugs", "mobile", "it", "itServer"],
    };

    public static readonly (string RoleId, string Label)[] Roles =
    [
        ("naladchik", "Наладчик"),
        ("programmer", "Программист"),
        ("itadmin", "ИТ"),
        ("administrator", "Администратор"),
        ("superadmin", "Супер-администратор"),
    ];

    /// <summary>Только левая навигация эксперимента. Доступ к страницам и подвкладкам настроек
    /// остаётся в RoleAccess. Без эксперимента сохраняется прежняя видимость.</summary>
    public static bool ShowSidebarPage(string role, string pageId, bool redesigned) =>
        RoleAccess.TryGetValue(role, out var pages) && pages.Contains(pageId) &&
        !(redesigned && role == "programmer" &&
          AllNavItems.Any(item => item.PageId == pageId && item.Section == NavSection.Setup));

    public static bool ShowSidebarTools(string role, bool redesigned) => !redesigned || role != "programmer";

    /// <summary>Роли раздаёт ТОЛЬКО супер-администратор (решение Ильи от 10.12.2026).
    /// Прежде это мог любой администратор, и вместе с правом менять источник доверия
    /// (AuthenticationPolicy) это давало обычному администратору способ поднять себя до высшей
    /// роли. Одно без другого не закрывается: кто раздаёт роли — тот и определяет, кто главный.
    /// Остальное управление пользователями администратору по-прежнему доступно.</summary>
    public static bool CanManageUser(string? actorRole, string userRole) =>
        Core.Services.AppSessions.IsSuperAdmin(actorRole);

    public static bool CanAccessIt(string? role) => Core.Services.ItSettingsService.CanAccess(role) &&
        role is not null && RoleAccess.TryGetValue(role, out var pages) && pages.Contains("it");

    public static bool CanAssignUserRole(string? actorRole, string currentRole, string newRole) =>
        CanManageUser(actorRole, currentRole) && CanManageUser(actorRole, newRole);

    public static string RoleLabel(string roleId)
    {
        foreach (var (id, label) in Roles)
            if (id == roleId) return label;
        return roleId;
    }
}
