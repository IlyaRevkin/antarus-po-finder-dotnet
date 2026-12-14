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
            ? (matches[0].SyncId, FwBugLabel.Build($"{matches[0].SubtypeName} {matches[0].CtrlName}".Trim(), matches[0].VersionRaw, matches[0].Execution))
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
            if (services.Cfg.AdRequireLogin())
                throw new InvalidOperationException("В обычном Finder требуется вход AD. Откройте обычный Finder, войдите и создайте там тикет.");
            if (!string.IsNullOrWhiteSpace(request.TicketId))
            {
                // Тестовая база изолирована; перед открытием запрашиваем события именно
                // обычного профиля, чтобы не показывать устаревшее состояние удалённого доступа.
                var root = services.Cfg.RootPath();
                if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
                {
                    try { TicketSyncService.FlushOutbox(services, root); TicketSyncService.PullNewEvents(services, root); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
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
            var canGrant = services.Cfg.CurrentRole() == TicketVisibility.Naladchik;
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
        var grant = new Button { Content = "Дать доступ через RustDesk", Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 5, 10, 5) };
        var revoke = new Button { Content = "Закрыть доступ", Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 5, 10, 5) };
        var connect = new Button { Content = "Подключиться через RustDesk", Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 5, 10, 5) };
        var request = new Button { Content = "Запросить подключение", Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 5, 10, 5) };
        buttons.Children.Add(grant); buttons.Children.Add(revoke); buttons.Children.Add(connect); buttons.Children.Add(request);
        void Refresh()
        {
            ticket = services.Db.GetTickets().FirstOrDefault(t => t.Id == ticket.Id) ?? ticket;
            var role = services.Cfg.CurrentRole(); var hosting = services.RemoteAccess.IsHosting(ticket.Id);
            state.Text = TicketRemoteAccess.DescribeAvailability(ticket, role, false, hosting);
            // Этот мост не меняет общий сервис RustDesk. Для доступа с подтверждением
            // достаточно помеченного запроса; открытие автоматического доступа остаётся
            // только в обычном Finder под контролем его владельца.
            grant.IsEnabled = false;
            grant.ToolTip = "В этом окне используется запрос с подтверждением в RustDesk; настройки сервиса не изменяются.";
            revoke.IsEnabled = hosting;
            connect.IsEnabled = (role == TicketVisibility.Programmer || AppSessions.IsAdmin(role)) && TicketRemoteAccess.IsOpen(ticket);
            request.IsEnabled = (role == TicketVisibility.Programmer || AppSessions.IsAdmin(role)) && TicketRemoteAccess.CanRequestManualApproval(ticket) && !TicketRemoteAccess.IsOpen(ticket);
        }
        services.RemoteAccess.Changed += Refresh;
        grant.Click += async (_, _) => { try { await services.RemoteAccess.OpenAsync(ticket); } catch (Exception ex) { AppMessageBox.Show(ex.Message, "RustDesk", MessageBoxButton.OK, MessageBoxImage.Warning); } Refresh(); };
        revoke.Click += async (_, _) => { try { await services.RemoteAccess.CloseAsync(); } catch (Exception ex) { AppMessageBox.Show(ex.Message, "RustDesk", MessageBoxButton.OK, MessageBoxImage.Warning); } Refresh(); };
        connect.Click += (_, _) =>
        {
            try
            {
                var exe = RustDeskService.ResolveExe(null) ?? throw new InvalidOperationException("RustDesk на этом компьютере не найден.");
                if (!RustDeskClientCheck.Confirm(services.Cfg)) return;
                Process.Start(new ProcessStartInfo(exe, TicketRemoteAccess.BuildConnectArguments(ticket)) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            { AppMessageBox.Show(ex.Message, "RustDesk", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        request.Click += (_, _) =>
        {
            try
            {
                if (!TicketRemoteAccess.CanRequestManualApproval(ticket)) throw new InvalidOperationException("Запрос удалённой помощи истёк.");
                var exe = RustDeskService.ResolveExe(null) ?? throw new InvalidOperationException("RustDesk на этом компьютере не найден.");
                if (!RustDeskClientCheck.Confirm(services.Cfg)) return;
                AppMessageBox.Show("Наладчик должен подтвердить подключение в RustDesk на своём компьютере.", "Запрос подключения", MessageBoxButton.OK, MessageBoxImage.Information);
                Process.Start(new ProcessStartInfo(exe, RustDeskService.BuildConnectArguments(ticket.RustDeskId)) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            { AppMessageBox.Show(ex.Message, "RustDesk", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        window.Closed += async (_, _) =>
        {
            services.RemoteAccess.Changed -= Refresh;
            if (services.RemoteAccess.IsHosting(ticket.Id)) { try { await services.RemoteAccess.CloseAsync(); } catch { } }
            Application.Current.Shutdown();
        };
        window.Content = panel; Refresh(); window.Show();
    }
}
