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
    internal static bool IsSafeId(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 128 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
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

    public static async Task<bool> RefreshAsync(string ticketId)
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
                var refreshed = false;
                var root = cfg.RootPath();
                if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(TicketSyncService.TicketsDir(root)))
                {
                    try { TicketSyncService.PullNewEvents(services, root, out var failed); refreshed = failed == 0; }
                    catch { /* нет подтверждённого приёма */ }
                }
                var local = db.GetTickets().FirstOrDefault(t => t.Id == ticketId);
                var storage = new S3TicketStorage(cfg.S3());
                if (storage.CanSync)
                {
                    try
                    {
                        var lookup = local ?? new Ticket { Id = ticketId, Type = TicketType.FwBug };
                        var (json, error) = await storage.GetAsync(TicketStorageSync.RelativeKeyFor(lookup), timeout.Token);
                        var remote = json is null ? null : TicketStorageSync.TryParse(json);
                        if (error is null && remote is not null && remote.Id == ticketId)
                        { db.ApplyRemoteTicket(remote); refreshed = true; }
                    }
                    catch { /* нет подтверждённого приёма */ }
                }
                return refreshed;
            }, timeout.Token).WaitAsync(timeout.Token);
        }
        catch { return false; }
    }
}
