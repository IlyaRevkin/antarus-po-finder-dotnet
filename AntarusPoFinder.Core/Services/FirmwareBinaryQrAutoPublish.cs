using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

/// <summary>Только для изолированного тестового экземпляра: не публикует данные в обычный S3.</summary>
public static class FirmwareBinaryQrAutoPublish
{
    public sealed record Outcome(string Message, bool Published);

    public static async Task<Outcome> RunAsync(S3Settings settings, FwVersionRecord version, string testPo,
        bool sandbox, FirmwareBinaryQr.IStore store, FirmwareBinaryQrLedger? ledger = null, CancellationToken ct = default)
    {
        if (!sandbox) return new("Публикация файлов разрешена только в тестовом экземпляре.", false);
        // ID, выведенный лишь из пути, не является подтверждённым постоянным ID версии.
        // Такой QR не публикуется: после подтверждения сопоставления адрес может измениться.
        try
        {
            var provisional = FirmwareBinaryQr.SandboxId(testPo, version.DiskPath, version.IsOpc, version.Execution, version.ConfigName);
            if (Guid.TryParse(version.SyncId, out var actual) && Guid.TryParse(provisional, out var candidate) && actual == candidate)
                return new("Тестовый идентификатор не подтверждён; публикация отключена.", false);
        }
        catch (ArgumentException) { return new("Не удалось подтвердить путь тестовой версии.", false); }
        var address = FirmwareBinaryQr.ForVersion(settings, version.SyncId);
        if (!S3Client.SandboxWriteAllowed(settings, address.Key, true))
            return new("Тестовый префикс S3 не подтверждён.", false);
        var current = await store.ReadAsync(address.Key, ct).ConfigureAwait(false);
        if (current is null)
        {
            var created = await FirmwareBinaryQr.EnsurePlaceholderAsync(store, address, ct).ConfigureAwait(false);
            if (created is not FirmwareBinaryQr.Result.Created and not FirmwareBinaryQr.Result.AlreadyExists)
                return new("Заглушку создать не удалось.", false);
            current = await store.ReadAsync(address.Key, ct).ConfigureAwait(false);
        }
        if (current is null) return new("Объект недоступен.", false);

        FirmwareBinaryQrPayload? prepared;
        try
        {
            prepared = string.Equals(version.Status, FwStatus.Active, StringComparison.OrdinalIgnoreCase) && version.Released
                ? await FirmwareBinaryQrPayload.PrepareAsync(version, testPo, ct).ConfigureAwait(false) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Если новый файл нельзя собрать, старый нельзя оставлять как актуальный. Заменяем
            // исключительно подтверждённый своим журналом объект; чужой сохраняем без изменений.
            if (!current.IsPlaceholder && ledger is not null && ledger.Owns(address.Key, current.Revision))
            {
                var revoked = await store.ReplaceIfRevisionAsync(address.Key, current.Revision,
                    FirmwareBinaryQr.Placeholder, "text/plain", ct).ConfigureAwait(false);
                if (revoked) ledger.Forget(address.Key);
            }
            return new("Не удалось подготовить файл для S3: " + ex.Message, false);
        }
        using var payload = prepared;

        if (!current.IsPlaceholder && (ledger is null || !ledger.Owns(address.Key, current.Revision)))
            return new("Существующий объект не принадлежит этому профилю; он не изменён.", false);
        if (payload is null)
        {
            if (current.IsPlaceholder) return new("Файл недоступен или версия выключена; сохранена заглушка.", false);
            var revoked = await store.ReplaceIfRevisionAsync(address.Key, current.Revision, FirmwareBinaryQr.Placeholder, "text/plain", ct).ConfigureAwait(false);
            if (revoked) ledger!.Forget(address.Key);
            return new(revoked ? "Файл снят, восстановлена заглушка." : "Объект изменился; отзыв не выполнен.", false);
        }
        if (!current.IsPlaceholder && current.Revision.Trim('"').Equals(payload.Md5, StringComparison.OrdinalIgnoreCase))
            return new("Файл уже актуален.", true);
        if (store is not FirmwareBinaryQr.IFileStore streamStore)
            return new("Потоковая загрузка хранилищем не поддерживается.", false);
        var replaced = await streamStore.ReplaceFileIfRevisionAsync(address.Key, current.Revision, payload.PathName,
            payload.Sha256, payload.DownloadName, payload.ContentType, ct).ConfigureAwait(false);
        if (!replaced) return new("Условная замена не выполнена; объект изменился.", false);
        // Сохраняем право дальнейшего обновления только если ETag после записи подтверждает точные
        // байты одночастного PUT. Иначе последующая перезапись/отзыв останется заблокирована.
        if (ledger is not null)
        {
            var saved = await store.ReadAsync(address.Key, ct).ConfigureAwait(false);
            if (saved is not null && saved.Revision.Trim('"').Equals(payload.Md5, StringComparison.OrdinalIgnoreCase))
                ledger.Remember(address.Key, saved.Revision);
        }
        return new("Файл опубликован по постоянной ссылке.", true);
    }
}
