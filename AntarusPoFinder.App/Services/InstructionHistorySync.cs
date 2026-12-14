using System;
using System.Threading.Tasks;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Services;

/// <summary>База читается и обновляется на вызывающем потоке, файлы общего диска — в фоне.</summary>
public static class InstructionHistorySync
{
    public static async Task<string?> SyncAsync(AppServices services, string root)
    {
        try
        {
            services.Db.ImportKnownInstructionQrLinks();
            var local = services.Db.GetAllInstructionSnapshots();
            var bindings = services.Db.GetInstructionBindings();
            var result = await Task.Run(() => InstructionHistoryExchange.Sync(root, local, bindings));
            foreach (var e in result.Events)
            {
                if (e.Evidence == "binding" && DateTimeOffset.TryParse(e.ObservedAt, out var recorded))
                    services.Db.RecordInstructionBinding(e.VersionSyncId, e.Url, e.CabinetId, recorded);
                else services.Db.MergeInstructionSnapshot(new Database.InstructionSnapshot(e.VersionSyncId, e.Url, "", e.ObservedAt, e.Evidence));
            }
            return result.WriteErrors == 0 ? null : $"Не отправлено записей истории: {result.WriteErrors}. Повторим при следующей проверке.";
        }
        catch (Exception ex) { return "История инструкций не синхронизирована: " + ex.Message; }
    }
}
