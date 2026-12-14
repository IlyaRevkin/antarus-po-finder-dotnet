using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Services;

/// <summary>Ограниченный приём состояния одного тикета перед удалённым подключением.
/// Никаких записей в сетевую папку или S3 не выполняет.</summary>
public static class TicketRemoteSync
{
    internal static bool CanLaunch(System.Windows.FrameworkElement source)
    {
        var window = source as System.Windows.Window ?? System.Windows.Window.GetWindow(source);
        return source.IsLoaded && window?.IsVisible == true;
    }
    internal static bool IsSafeId(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 128 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    // Включённый S3 — общий авторитетный канал; отсутствие домашнего Z: не блокирует его.
    internal static bool ChannelsConfirmed(bool lanConfigured, bool lanOk, bool cloudConfigured, bool cloudOk) =>
        cloudConfigured ? cloudOk : lanConfigured && lanOk;
    internal static bool DeliveryConfirmed(bool lanOk, bool cloudConfigured, bool cloudOk) =>
        cloudConfigured ? cloudOk : lanOk;
    // Сохранённые реквизиты не включают отключённый канал. Если S3 включён, но реквизиты
    // неполны, CloudMayBeInUse=true и отсутствие подтверждения блокирует подключение.
    internal static bool CloudMayBeInUse(S3Settings s) => s.Enabled;
    /// <summary>Отправка отзыва после явного действия пользователя; при неудаче событие
    /// остаётся в локальной очереди и интерфейс не объявляет его доставленным.</summary>
    public static async Task<bool> PushAsync()
    {
        if (FirmwareSandboxGuard.Active) return false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return await Task.Run(async () =>
            {
                using var db = new Database(ConfigService.DbPath);
                var cfg = new ConfigService(db);
                var storage = new S3TicketStorage(cfg.S3());
                if (!storage.CanSync) return false;
                var result = await TicketStorageSync.RunAsync(db, storage, timeout.Token);
                return result.Ok && result.Failed == 0;
            }, timeout.Token).WaitAsync(timeout.Token);
        }
        catch { return false; }
    }

    public static async Task<bool> RefreshAsync(string ticketId, bool manualRequest = false, bool requireUnrevoked = true)
    {
        if (FirmwareSandboxGuard.Active || !IsSafeId(ticketId)) return false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return await Task.Run(async () =>
            {
                using var db = new Database(ConfigService.DbPath);
                var cfg = new ConfigService(db);
                var services = new AppServices(db, cfg, new HierarchyService(db));
                var root = cfg.RootPath();
                var lanConfigured = !string.IsNullOrWhiteSpace(root);
                var lanOk = false;
                if (lanConfigured && Directory.Exists(TicketSyncService.TicketsDir(root)))
                {
                    try
                    {
                        TicketSyncService.PullNewEvents(services, root, out var failed);
                        // Наличие каталога само по себе не доказывает, что в нём есть этот тикет.
                        var found = Directory.EnumerateFiles(TicketSyncService.TicketsDir(root), "*.json")
                            .Any(path => System.Text.Json.JsonSerializer.Deserialize<TicketEvent>(File.ReadAllText(path))?.TicketId == ticketId);
                        lanOk = failed == 0 && found;
                    }
                    catch { /* нет подтверждённого приёма */ }
                }
                var local = db.GetTickets().FirstOrDefault(t => t.Id == ticketId);
                var s3 = cfg.S3();
                var storage = new S3TicketStorage(s3);
                var cloudOk = false;
                if (storage.CanSync)
                {
                    try
                    {
                        var lookup = local ?? new Ticket { Id = ticketId, Type = TicketType.FwBug };
                        var (json, error) = await storage.GetAsync(TicketStorageSync.RelativeKeyFor(lookup), timeout.Token);
                        var remote = json is null ? null : TicketStorageSync.TryParse(json);
                        if (error is null && remote is not null && remote.Id == ticketId)
                        {
                            var reconciled = await TicketStorageSync.ReconcileManualIssueAsync(storage, remote, timeout.Token);
                            remote = reconciled.Ticket;
                            db.ApplyRemoteTicket(remote);
                            if (reconciled.Unrevoked is not null)
                                db.ApplyManualIssueReconciliation(remote.Id, remote.RemoteAccessUpdatedAt,
                                    remote.ManualRequestId, remote.RemoteAccessExpiresAt);
                            var candidate = db.GetTickets().FirstOrDefault(t => t.Id == ticketId);
                            if (candidate is null) return false;
                            cloudOk = !requireUnrevoked || (manualRequest
                                ? reconciled.Unrevoked ?? await TicketStorageSync.IsManualRequestUnrevokedAsync(storage, candidate, timeout.Token)
                                : await TicketStorageSync.IsGrantUnrevokedAsync(storage, candidate, timeout.Token));
                        }
                    }
                    catch { /* нет подтверждённого приёма */ }
                }
                return ChannelsConfirmed(lanConfigured, lanOk, CloudMayBeInUse(s3), cloudOk);
            }, timeout.Token).WaitAsync(timeout.Token);
        }
        catch { return false; }
    }
}
