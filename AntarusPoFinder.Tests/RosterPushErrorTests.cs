using AntarusPoFinder.App;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

/// <summary>Отправка своей строки в общий список пользователей. Жалоба Ильи 21.12.2026: наладчик
/// вошёл, а в списке у администратора его нет, и почему — непонятно. Отказ отправки больше не
/// пропадает молча: причина остаётся в настройках и показывается на вкладке «Пользователи».</summary>
public class RosterPushErrorTests
{
    [Fact]
    public void AFailedPushLeavesTheReasonBehind()
    {
        using var file = new TempDb();
        using var db = new Database(file.Path);
        var cfg = new ConfigService(db);
        var services = new AppServices(db, cfg, new HierarchyService(db));

        // Несуществующий путь — ровно то, что бывает с отвалившейся шарой.
        ConfigSyncService.TryPushAppUsers(services, @"Z:\нет такого диска\Конфиг", "larionov.v (Наладчик)");

        var reason = services.Cfg.Get(ConfigSyncService.RosterPushErrorKey);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }
}
