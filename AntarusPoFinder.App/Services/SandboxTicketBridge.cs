using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Core.Services.RemoteAssist;

namespace AntarusPoFinder.App.Services;

/// <summary>Открывает форму настоящего тикета вне изолированной копии. Тестовая база и IPC
/// RustDesk не используются: данные вводятся заново пользователем в обычном профиле.</summary>
public static class SandboxTicketBridge
{
    public const string Switch = "--sandbox-real-ticket";
    public sealed record Request(string Label, string SyncId, string TicketId);

    internal static (string Id, string Label) ResolveTarget(Request request, System.Collections.Generic.IEnumerable<FwVersionRecord> realVersions)
    {
        var matches = string.IsNullOrWhiteSpace(request.SyncId) ? Array.Empty<FwVersionRecord>() :
            realVersions.Where(v => string.Equals(v.SyncId, request.SyncId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1
            ? (matches[0].SyncId, FwBugLabel.Build($"{matches[0].SubtypeName} {matches[0].CtrlName}".Trim(), matches[0].DisplayVersion, matches[0].Execution))
            : ("", "[Тестовая копия, версия не подтверждена] " + (request.Label ?? ""));
    }

    internal static ProcessStartInfo StartInfo(string executable)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardInput = true };
        start.ArgumentList.Add(Switch);
        foreach (var key in new[] { "ANTARUS_TEST_APPDATA", "ANTARUS_TEST_INSTANCE_ID", "ANTARUS_FIRMWARE_TEST_SANDBOX", "ANTARUS_FIRMWARE_TEST_SOURCE" })
            start.Environment.Remove(key);
        return start;
    }

    public static void Launch(string label, string syncId = "", string ticketId = "")
    {
        if (!FirmwareSandboxGuard.Active) throw new InvalidOperationException("Переход доступен только из тестовой копии.");
        var executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable) || !Path.GetFileName(executable).StartsWith("AntarusPoFinder", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Не удалось определить исполняемый файл Finder.");
        var process = Process.Start(StartInfo(executable)) ?? throw new IOException("Не удалось открыть форму настоящего тикета.");
        using (process)
        {
            process.StandardInput.WriteLine(JsonSerializer.Serialize(new Request(label ?? "", syncId ?? "", ticketId ?? "")));
            process.StandardInput.Close();
        }
    }

    public static async Task RunAsync()
    {
        try
        {
            if (FirmwareSandboxGuard.Active || Environment.GetEnvironmentVariable("ANTARUS_TEST_APPDATA") is { Length: > 0 })
                throw new InvalidOperationException("Нельзя открыть настоящий тикет из тестового профиля.");
            var line = await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (line is null || line.Length > 8192) throw new InvalidOperationException("Некорректный запрос тикета.");
            var request = JsonSerializer.Deserialize<Request>(line) ?? throw new InvalidOperationException("Некорректный запрос тикета.");
            if (!File.Exists(ConfigService.DbPath)) throw new InvalidOperationException("Обычный профиль бета-версии не найден. Откройте Finder и войдите в него.");
            var services = new AppServices();
            // Повторяем штатный вход обычного Finder, а не доверяем роли и имени из песочницы.
            var lastLogin = services.Cfg.AdLastLogin();
            var validSession = AdSessionService.IsValid(services.Db, lastLogin, DateTime.Now);
            if (AdSessionService.ShouldPromptAtStartup(services.Cfg.AdRequireLogin(), validSession))
            {
                var login = new AdStartupLoginDialog(services);
                if (login.ShowDialog() != true) { Application.Current.Shutdown(); return; }
            }
            else if (!string.IsNullOrWhiteSpace(lastLogin)) services.CurrentAdLogin = lastLogin;
            if (!string.IsNullOrWhiteSpace(request.TicketId))
            {
                // Тестовая база изолирована; подтверждаем приём состояния обычного тикета.
                var previous = services.Db.GetTickets().FirstOrDefault(t => t.Id == request.TicketId);
                // Просмотреть отозванный тикет можно: непрерывную проверку отзыва выполняем
                // отдельно непосредственно перед каждым запуском RustDesk.
                if (!await TicketRemoteSync.RefreshAsync(request.TicketId, IsManualRequest(previous), requireUnrevoked: false))
                    throw new InvalidOperationException("Не удалось обновить настоящий тикет. Проверьте синхронизацию и повторите.");
                var existing = services.Db.GetTickets().FirstOrDefault(t => t.Id == request.TicketId);
                if (existing is null || !TicketVisibility.Visible(new[] { existing }, services.Cfg.CurrentRole(), services.CurrentUserName).Any())
                    throw new InvalidOperationException("Этот тикет существует только в тестовой копии или недоступен. Создайте настоящий тикет через жучок на карточке.");
                ShowExisting(services, existing);
                return;
            }
            // Сведения из тестового процесса не являются доказательством реальной версии.
            // Принимаем ID только если он однозначно существует в обычной базе; иначе тикет
            // явно относится к тестовой копии и не привязывается к чужой прошивке.
            var (realId, realLabel) = ResolveTarget(request, services.Db.GetAllFwVersionsWithNames(includeArchived: true));
            var canGrant = services.Cfg.CurrentRole() == TicketVisibility.Naladchik || AppSessions.IsAdmin(services.Cfg.CurrentRole());
            var form = new FwBugDialog(realLabel, false, canGrant, manualApproval: true) { Title = "Настоящий баг-тикет — обычный Finder" };
            if (form.ShowDialog() != true) { Application.Current.Shutdown(); return; }
            var text = form.GrantRemoteAccess ? TicketRemoteAccess.ManualRequestMarker + " " + form.TicketText : form.TicketText;
            var ticket = TicketSyncService.CreateTicket(services, TicketType.FwBug, text, form.Severity,
                realId, realLabel);
            if (form.GrantRemoteAccess)
            {
                AppMessageBox.Show("Настоящий тикет создан. Программист сможет запросить подключение в течение 30 минут. Подтвердите его в RustDesk на этом компьютере; настройки RustDesk не изменяются.",
                    "RustDesk", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            ShowExisting(services, ticket);
            // Если сетевой диск недоступен, обычный канал S3 может доставить новый тикет.
            // Не запираем окно: при неудаче штатная очередь остаётся для следующей синхронизации.
            _ = TicketRemoteSync.PushAsync();
        }
        catch (Exception ex)
        {
            AppMessageBox.Show(ex.Message, "Настоящий тикет", MessageBoxButton.OK, MessageBoxImage.Warning);
            Application.Current.Shutdown();
        }
    }

    private static void ShowExisting(AppServices services, Ticket ticket)
    {
        var window = new Window { Title = "Настоящий тикет — обычный Finder", Width = 620, Height = 310,
            WindowStartupLocation = WindowStartupLocation.CenterScreen };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "Настоящий тикет сохраняется в обычном профиле и передаётся при синхронизации. Закрытие этого окна отзывает открытый здесь доступ.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        panel.Children.Add(new TextBlock { Text = ticket.FwLabel, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = ticket.Text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) });
        var state = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        panel.Children.Add(state);
        var buttons = new WrapPanel(); panel.Children.Add(buttons);
        var grant = new Button { Content = "Разрешить запрос через RustDesk", Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 5, 10, 5) };
        var revoke = new Button { Content = "Закрыть доступ", Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 5, 10, 5) };
        var connect = new Button { Content = "Подключиться через RustDesk", Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 5, 10, 5) };
        var request = new Button { Content = "Запросить подключение", Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 5, 10, 5) };
        buttons.Children.Add(grant); buttons.Children.Add(revoke); buttons.Children.Add(connect); buttons.Children.Add(request);
        void Refresh()
        {
            ticket = services.Db.GetTickets().FirstOrDefault(t => t.Id == ticket.Id) ?? ticket;
            var role = services.Cfg.CurrentRole(); var hosting = services.RemoteAccess.IsHosting(ticket.Id);
            state.Text = !TicketRemoteAccessController.CanUseSeamless && TicketRemoteAccess.IsOpen(ticket)
                ? "Старый доступ по паролю временно недоступен. Автору нужно разрешить новый запрос с подтверждением."
                : TicketRemoteAccess.DescribeAvailability(ticket, role, false, hosting);
            // Этот мост не меняет общий сервис RustDesk. Для доступа с подтверждением
            // достаточно помеченного запроса; открытие автоматического доступа остаётся
            // только в обычном Finder под контролем его владельца.
            grant.IsEnabled = TicketRemoteAccess.CanIssueManualRequest(ticket, role, services.CurrentUserName, Environment.MachineName) &&
                !TicketRemoteAccess.CanRequestManualApproval(ticket) && !services.RemoteAccess.IsHostingAny;
            grant.ToolTip = "Автор тикета разрешает запрос на 30 минут и подтверждает его в RustDesk.";
            var canRevokeManual = TicketRemoteAccess.CanRevokeManualRequest(ticket, role, services.CurrentUserName, Environment.MachineName);
            revoke.Content = hosting ? "Закрыть доступ" : "Отозвать запрос";
            revoke.IsEnabled = hosting || canRevokeManual;
            connect.IsEnabled = TicketRemoteAccessController.CanUseSeamless &&
                (role == TicketVisibility.Programmer || AppSessions.IsAdmin(role)) && TicketRemoteAccess.IsOpen(ticket);
            request.IsEnabled = TicketRemoteAccess.ProgrammerCanRequest(ticket, role);
        }
        services.RemoteAccess.Changed += Refresh;
        grant.Click += async (_, _) =>
        {
            try
            {
                var lan = services.RemoteAccess.IssueManualRequest(ticket);
                var cloud = await TicketRemoteSync.PushAsync();
                var sent = TicketRemoteSync.DeliveryConfirmed(lan, TicketRemoteSync.CloudMayBeInUse(services.Cfg.S3()), cloud);
                AppMessageBox.Show(sent ? "Запрос открыт на 30 минут. Подтвердите подключение в RustDesk." :
                    "Запрос сохранён на этом ПК и ожидает синхронизации.", "RustDesk", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { AppMessageBox.Show(ex.Message, "RustDesk", MessageBoxButton.OK, MessageBoxImage.Warning); }
            Refresh();
        };
        revoke.Click += async (_, _) =>
        {
            try
            {
                if (services.RemoteAccess.IsHosting(ticket.Id)) await services.RemoteAccess.CloseAsync();
                else
                {
                    var sent = services.RemoteAccess.RevokeManualRequest(ticket);
                    var cloud = await TicketRemoteSync.PushAsync();
                    AppMessageBox.Show(TicketRemoteSync.DeliveryConfirmed(sent, TicketRemoteSync.CloudMayBeInUse(services.Cfg.S3()), cloud)
                        ? "Запрос отозван. Уже пришедший запрос отклоните в RustDesk; активную сессию завершите в RustDesk."
                        : "Отзыв сохранён на этом ПК и ожидает синхронизации. Отклоняйте запросы в RustDesk до её завершения.", "RustDesk", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex) { AppMessageBox.Show(ex.Message, "RustDesk", MessageBoxButton.OK, MessageBoxImage.Warning); }
            Refresh();
        };
        connect.Click += async (_, _) =>
        {
            try
            {
                TicketRemoteAccessController.EnsureSeamlessStorageSafe(false);
                var exe = RustDeskService.ResolveExe(null) ?? throw new InvalidOperationException("RustDesk на этом компьютере не найден.");
                if (!RustDeskClientCheck.Confirm(services.Cfg)) return;
                if (!await TicketRemoteSync.RefreshAsync(ticket.Id))
                    throw new InvalidOperationException("Не удалось обновить состояние тикета. Проверьте синхронизацию и повторите подключение.");
                if (!TicketRemoteSync.CanLaunch(window)) return;
                var fresh = services.Db.GetTickets().FirstOrDefault(t => t.Id == ticket.Id);
                var role = services.Cfg.CurrentRole();
                if (fresh is null || (role != TicketVisibility.Programmer && !AppSessions.IsAdmin(role)) || !TicketRemoteAccess.IsOpen(fresh))
                    throw new InvalidOperationException("Доступ закрыт, истёк или больше недоступен для текущей роли.");
                Process.Start(new ProcessStartInfo(exe, TicketRemoteAccess.BuildConnectArguments(fresh)) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            { AppMessageBox.Show(ex.Message, "RustDesk", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        request.Click += async (_, _) =>
        {
            try
            {
                if (!TicketRemoteAccess.CanRequestManualApproval(ticket)) throw new InvalidOperationException("Запрос удалённой помощи истёк.");
                var exe = RustDeskService.ResolveExe(null) ?? throw new InvalidOperationException("RustDesk на этом компьютере не найден.");
                if (!RustDeskClientCheck.Confirm(services.Cfg)) return;
                AppMessageBox.Show("Наладчик должен подтвердить подключение в RustDesk на своём компьютере.", "Запрос подключения", MessageBoxButton.OK, MessageBoxImage.Information);
                if (!await TicketRemoteSync.RefreshAsync(ticket.Id, manualRequest: true))
                    throw new InvalidOperationException("Не удалось обновить состояние тикета. Проверьте синхронизацию и повторите запрос.");
                if (!TicketRemoteSync.CanLaunch(window)) return;
                var fresh = services.Db.GetTickets().FirstOrDefault(t => t.Id == ticket.Id);
                if (!TicketRemoteAccess.ProgrammerCanRequest(fresh, services.Cfg.CurrentRole()))
                    throw new InvalidOperationException("Запрос истёк, закрыт или больше недоступен для текущей роли.");
                Process.Start(new ProcessStartInfo(exe, RustDeskService.BuildConnectArguments(fresh!.RustDeskId)) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            { AppMessageBox.Show(ex.Message, "RustDesk", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        var syncTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        var syncing = false;
        syncTimer.Tick += async (_, _) =>
        {
            if (syncing) return;
            syncing = true;
            try { await TicketRemoteSync.RefreshAsync(ticket.Id, IsManualRequest(ticket), requireUnrevoked: false); if (window.IsVisible) Refresh(); }
            finally { syncing = false; }
        };
        syncTimer.Start();
        window.Closed += async (_, _) =>
        {
            syncTimer.Stop();
            services.RemoteAccess.Changed -= Refresh;
            if (services.RemoteAccess.IsHosting(ticket.Id)) { try { await services.RemoteAccess.CloseAsync(); } catch { } }
            Application.Current.Shutdown();
        };
        window.Content = panel; Refresh(); window.Show();
    }

    internal static bool IsManualRequest(Ticket? ticket) => TicketRemoteAccess.HasManualRequest(ticket);
}
