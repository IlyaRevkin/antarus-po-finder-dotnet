using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services.RemoteAssist;

namespace AntarusPoFinder.App.Services;

/// <summary>One active local grant, independent of the currently displayed page.</summary>
public sealed class TicketRemoteAccessController(AppServices services)
{
    private Process? _guard;
    private string? _ticketId;
    private DispatcherTimer? _timer;
    private bool _closing;
    private Task? _observer;
    public event Action? Changed;
    public bool IsHosting(string id) => _ticketId == id;
    public bool IsHostingAny => _ticketId is not null;
    public bool IsBusy { get; private set; }

    public async Task OpenAsync(Ticket ticket)
    {
        if (IsBusy) throw new InvalidOperationException("Дождитесь открытия доступа.");
        IsBusy = true;
        try { await OpenCoreAsync(ticket); }
        finally { IsBusy = false; Changed?.Invoke(); }
    }

    private async Task OpenCoreAsync(Ticket ticket)
    {
        // Текущий общий ключ шифрования доступен в исходниках. Пока приватность S3 не доказана,
        // пароль нельзя публиковать; ручной запрос с подтверждением остаётся доступен.
        EnsureSeamlessStorageSafe(false);
        EnsureCanOpen(FirmwareSandboxGuard.Active, _guard is not null);
        if (!TicketRemoteAccess.CanGrant(ticket, services.Cfg.CurrentRole(), services.CurrentUserName, Environment.MachineName))
            throw new InvalidOperationException("Открыть доступ можно только для своего баг-тикета на компьютере, где он создан.");
        if (RustDeskService.ResolveExe(null) is null)
            throw new InvalidOperationException("В комплекте Finder не найден rustdesk/RustDesk.exe. Восстановите папку rustdesk из дистрибутива Finder.");
        if (!services.Cfg.HasRustDeskSettings())
            throw new InvalidOperationException("Не настроен кастом-сервер RustDesk. Импортируйте настройки удалённого доступа.");
        LastError = null;
        var start = new ProcessStartInfo(Environment.ProcessPath!, "--rustdesk-access-guard")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        var guard = Process.Start(start) ?? throw new IOException("Не удалось запустить защиту временного доступа.");
        _guard = guard;
        _ticketId = ticket.Id;
        var publicationStarted = false;
        try
        {
            var bootstrap = new RustDeskAccessGuard.Bootstrap
            {
                Rendezvous = services.Cfg.RustDeskRendezvousServer(),
                Relay = services.Cfg.RustDeskRelayServer(), Key = services.Cfg.RustDeskKey()
            };
            await guard.StandardInput.WriteLineAsync(TicketRemoteAccess.Encrypt(JsonSerializer.Serialize(bootstrap)));
            await guard.StandardInput.FlushAsync();
            var ready = await guard.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
            var grant = JsonSerializer.Deserialize<RustDeskAccessGuard.Grant>(TicketRemoteAccess.Decrypt(ready));
            if (grant is null || TicketRemoteAccess.ValidCiphertext(grant.Password).Length == 0)
                throw new IOException();
            var fresh = services.Db.GetTickets().First(t => t.Id == ticket.Id);
            if (!TicketRemoteAccess.CanGrant(fresh, services.Cfg.CurrentRole(), services.CurrentUserName, Environment.MachineName))
                throw new IOException();
            ticket.RustDeskId = grant.Id;
            ticket.RemoteAccessPassword = grant.Password;
            ticket.RemoteAccessExpiresAt = grant.ExpiresAt;
            // Если Save начался и затем упал, секрет мог уже попасть в БД: rollback обязателен.
            // До начала Save удалённый доступ не публиковался, событие отзыва создавать нельзя:
            // оно ошибочно отменит свежий запрос ручного подтверждения.
            publicationStarted = true;
            Save(ticket);
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += async (_, _) =>
            {
                var current = services.Db.GetTickets().FirstOrDefault(t => t.Id == _ticketId);
                if (!_closing && (current is null || current.Status == TicketStatus.Closed ||
                    !DateTimeOffset.TryParse(current.RemoteAccessExpiresAt, out var end) || end <= DateTimeOffset.UtcNow))
                {
                    try { await CloseAsync(); } catch { Changed?.Invoke(); }
                }
            };
            _timer.Start();
            _observer = ObserveAsync(guard);
        }
        catch
        {
            guard.StandardInput.Close(); // EOF causes rollback in the independent guard.
            try { await guard.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); } catch { }
            HandleFailedPublication(publicationStarted, () => ClearCredential(finished: true));
            _guard = null; _ticketId = null;
            guard.Dispose();
            throw new IOException("RustDesk не подтвердил временный доступ. Проверьте комплект RustDesk и совместимость локального IPC; доступ не опубликован.");
        }
    }

    internal static void EnsureSeamlessStorageSafe(bool storageProvenPrivate)
    {
        if (!storageProvenPrivate) throw new InvalidOperationException("Автоматическая выдача пароля временно недоступна: конфиденциальность хранилища не подтверждена. Используйте запрос подключения с подтверждением в RustDesk.");
    }

    // Зашифрованный старый пароль мог храниться в публичном S3 под общим ключом исходников.
    // До внедрения независимого секрета нельзя использовать и ранее полученные пароли.
    public static bool CanUseSeamless => false;

    internal static void HandleFailedPublication(bool publicationStarted, Action revokePublished)
    {
        if (publicationStarted) revokePublished();
    }

    internal static void EnsureCanOpen(bool sandbox, bool alreadyHosting)
    {
        if (sandbox) throw new InvalidOperationException("В тестовой копии доступ RustDesk отключён: используется общий процесс установленного RustDesk.");
        if (alreadyHosting) throw new InvalidOperationException("Уже открыт другой доступ. Закройте его в соответствующем тикете перед открытием нового.");
    }

    private void Save(Ticket ticket)
    {
        var current = services.Db.GetTickets().First(t => t.Id == ticket.Id);
        var at = DateTime.Now;
        if (DateTime.TryParse(current.RemoteAccessUpdatedAt, out var previous) && previous >= at)
            at = previous.AddMilliseconds(1);
        ticket.RemoteAccessUpdatedAt = at.ToString("yyyy-MM-ddTHH:mm:ss.fff");
        services.Db.ApplyTicketRemoteAccess(ticket.Id, ticket.RustDeskId, ticket.RemoteAccessPassword,
            ticket.RemoteAccessExpiresAt, ticket.RemoteAccessUpdatedAt, ticket.ManualRequestId);
        var ev = TicketSyncService.BuildRemoteAccessEvent(ticket);
        services.Db.EnqueueTicketOutbox(ev.Filename, ev.Payload);
        Changed?.Invoke();
    }

    /// <summary>Отдельное разрешение на ручной запрос по существующему тикету; пароли и настройки RustDesk не меняются.</summary>
    public bool IssueManualRequest(Ticket ticket)
    {
        if (FirmwareSandboxGuard.Active) throw new InvalidOperationException("Выдача доступна только в обычном профиле.");
        var current = services.Db.GetTickets().FirstOrDefault(t => t.Id == ticket.Id)
            ?? throw new InvalidOperationException("Тикет не найден.");
        if (!TicketRemoteAccess.CanIssueManualRequest(current, services.Cfg.CurrentRole(), services.CurrentUserName, Environment.MachineName))
            throw new InvalidOperationException("Выдать запрос может только автор открытого тикета на своём компьютере.");
        if (IsHostingAny) throw new InvalidOperationException("Сначала закройте действующий автоматический доступ.");
        var rustDeskId = RustDeskService.ReadLocalId() ?? current.RustDeskId;
        if (string.IsNullOrWhiteSpace(rustDeskId) || rustDeskId.Length < 6 || !rustDeskId.All(char.IsAsciiDigit))
            throw new InvalidOperationException("Не удалось определить ID RustDesk на этом компьютере.");
        current.RustDeskId = rustDeskId;
        current.RemoteAccessPassword = "";
        current.RemoteAccessExpiresAt = DateTimeOffset.UtcNow.Add(TicketRemoteAccess.Lifetime).ToString("O");
        current.ManualRequestId = Guid.NewGuid().ToString("N");
        Save(current);
        var root = services.Cfg.RootPath();
        if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
            try { var sent = TicketSyncService.FlushOutbox(services, root, out var failed); return sent > 0 && failed == 0; }
            catch { }
        return false;
    }

    public bool RevokeManualRequest(Ticket ticket)
    {
        if (FirmwareSandboxGuard.Active) throw new InvalidOperationException("Отзыв настоящего запроса доступен только в обычном профиле.");
        var current = services.Db.GetTickets().FirstOrDefault(t => t.Id == ticket.Id)
            ?? throw new InvalidOperationException("Тикет не найден.");
        if (!TicketRemoteAccess.CanRevokeManualRequest(current, services.Cfg.CurrentRole(), services.CurrentUserName, Environment.MachineName))
            throw new InvalidOperationException("Запрос уже отозван, истёк или принадлежит другому пользователю.");
        current.RemoteAccessPassword = "";
        current.RemoteAccessExpiresAt = "";
        current.ManualRequestId = "";
        Save(current);
        var root = services.Cfg.RootPath();
        if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
            try { var sent = TicketSyncService.FlushOutbox(services, root, out var failed); return sent > 0 && failed == 0; }
            catch { /* событие остаётся в очереди */ }
        return false;
    }

    private void ClearCredential(bool finished)
    {
        if (_ticketId is null) return;
        var ticket = services.Db.GetTickets().FirstOrDefault(t => t.Id == _ticketId);
        if (ticket is null) return;
        ticket.RemoteAccessPassword = "";
        if (finished) ticket.RemoteAccessExpiresAt = "";
        Save(ticket);
    }

    private async Task ObserveAsync(Process guard)
    {
        var confirmedClosed = false;
        try
        {
            while (await guard.StandardOutput.ReadLineAsync() is { } state)
            {
                if (state == "consumed") ClearCredential(finished: false);
                if (state == "closed")
                {
                    confirmedClosed = true;
                    LastError = null;
                    ClearCredential(finished: true);
                    break;
                }
                if (state == "revoke-error")
                {
                    if (LastError is null)
                    {
                        LastError = "RustDesk не подтвердил отзыв доступа. Защита повторяет отзыв; проверьте RustDesk на этом компьютере.";
                        Changed?.Invoke();
                    }
                }
            }
            await guard.WaitForExitAsync();
            if (!confirmedClosed) LastError = "Защита доступа завершилась без подтверждения отзыва. Проверьте, что RustDesk остановлен.";
        }
        catch { LastError = "Связь с защитой доступа потеряна. Проверьте, что RustDesk остановлен."; }
        finally
        {
            ClearCredential(finished: true);
            _timer?.Stop();
            _guard = null; _ticketId = null;
            guard.Dispose();
            Changed?.Invoke();
        }
    }

    public string? LastError { get; private set; }

    public async Task CloseAsync()
    {
        if (_guard is null || _closing) return;
        _closing = true;
        LastError = null;
        try
        {
            _guard.StandardInput.Close();
            if (_observer is not null) await _observer.WaitAsync(TimeSpan.FromSeconds(20));
            if (LastError is not null) throw new IOException(LastError);
        }
        finally { _closing = false; }
    }
}
