using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.App.Views;

/// <summary>Full-text read view for one ticket, opened by double-clicking a row in TicketsView —
/// the grid itself only shows a single trimmed line per ticket (a very long report otherwise
/// dominated/overflowed the row, see TicketsGrid's ElementStyle), this is where the whole text is
/// actually readable, plus any attached files.</summary>
public partial class TicketDetailDialog : Window
{
    private readonly string? _attachmentsDir;
    private readonly AppServices? _services;
    private readonly Ticket _ticket;

    /// <summary>Одна реплика так, как её видно в окне. Отдельный тип, а не привязка к доменной
    /// TicketComment: в шапке склеиваются автор, роль и время, и собирать эту строку в разметке
    /// значило бы разложить её по трём привязкам с конвертерами.</summary>
    private sealed record CommentRow(string Head, string Body);

    public TicketDetailDialog(Ticket ticket, string? root, AppServices? services = null,
        object? remoteRow = null, RoutedEventHandler? grantRemote = null,
        RoutedEventHandler? revokeRemote = null, RoutedEventHandler? connectRemote = null,
        RoutedEventHandler? requestRemote = null)
    {
        InitializeComponent();
        _ticket = ticket;
        _services = services;

        if (ticket.Type == TicketType.FwBug && remoteRow is not null && services is not null)
        {
            RemoteActionsPanel.DataContext = remoteRow;
            RemoteActionsPanel.Visibility = Visibility.Visible;
            OpenRealTicketButton.Visibility = FirmwareSandboxGuard.Active ? Visibility.Visible : Visibility.Collapsed;
            if (grantRemote is not null) GrantRemoteButton.Click += grantRemote;
            if (revokeRemote is not null) RevokeRemoteButton.Click += revokeRemote;
            if (connectRemote is not null) ConnectRemoteButton.Click += connectRemote;
            if (requestRemote is not null) RequestRemoteButton.Click += requestRemote;
            void RefreshRemote() => Dispatcher.BeginInvoke(() =>
            {
                RemoteActionsPanel.DataContext = null;
                RemoteActionsPanel.DataContext = remoteRow;
            });
            services.RemoteAccess.Changed += RefreshRemote;
            Closed += (_, _) => services.RemoteAccess.Changed -= RefreshRemote;
            // Доступ может открыться на другом ПК, пока это окно уже открыто. Обновляем
            // свойства строки из локальной базы после штатной синхронизации, а не держим
            // снимок на момент открытия до закрытия диалога.
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += (_, _) =>
            {
                try
                {
                    var fresh = services.Db.GetTickets().FirstOrDefault(t => t.Id == _ticket.Id);
                    if (fresh is null) return;
                    _ticket.Status = fresh.Status;
                    _ticket.RustDeskId = fresh.RustDeskId;
                    _ticket.RemoteAccessPassword = fresh.RemoteAccessPassword;
                    _ticket.RemoteAccessExpiresAt = fresh.RemoteAccessExpiresAt;
                    _ticket.RemoteAccessUpdatedAt = fresh.RemoteAccessUpdatedAt;
                    _ticket.ManualRequestId = fresh.ManualRequestId;
                    RefreshRemote();
                }
                catch { /* синхронизация может временно обновлять базу; повторим */ }
            };
            timer.Start();
            Closed += (_, _) => timer.Stop();
        }

        // Критичность в самом заголовке, а не отдельной строчкой ниже: человек, открывший тикет, должен
        // понять степень беды раньше, чем дочитает описание до конца.
        var severity = FwBugSeverity.Label(ticket.Severity);
        HeaderText.Text = severity.Length > 0
            ? $"{TicketType.Label(ticket.Type)} ({severity.ToLowerInvariant()}) — {TicketStatus.Label(ticket.Status)}"
            : $"{TicketType.Label(ticket.Type)} — {TicketStatus.Label(ticket.Status)}";
        var created = DateTime.TryParse(ticket.CreatedAt, out var dt) ? dt.ToString("dd.MM.yyyy HH:mm") : ticket.CreatedAt;
        MetaText.Text = $"Автор: {ticket.CreatedBy} ({RolesConfig.RoleLabel(ticket.CreatedByRole)}) · Создан: {created}";
        MetaText.Text += "\n" + $"Машина: {(string.IsNullOrWhiteSpace(ticket.MachineName) ? "неизвестна" : ticket.MachineName)}" +
            $" (RustDesk ID: {(string.IsNullOrWhiteSpace(ticket.RustDeskId) ? "не указан" : ticket.RustDeskId)})";
        // Подпись прошивки — слепок на момент жалобы (см. FwBugLabel), поэтому показывается как есть,
        // а не пересобирается по текущему состоянию базы. Прошивки может на этой машине и не быть.
        if (!string.IsNullOrWhiteSpace(ticket.FwLabel))
            MetaText.Text += "\n" + $"Прошивка: {ticket.FwLabel}";
        BodyText.Text = ticket.Text;

        var shareAvailable = !string.IsNullOrEmpty(root) && Directory.Exists(root);
        var files = new List<string?>();
        if (shareAvailable)
        {
            _attachmentsDir = TicketSyncService.AttachmentsDir(root!, ticket.Id);
            if (Directory.Exists(_attachmentsDir))
                files = Directory.GetFiles(_attachmentsDir).Select(Path.GetFileName).ToList();
        }
        ApplyAttachmentsState(TicketAttachmentsPanelState.For(shareAvailable, files.Count), files);

        // Без доступа к базе переписку ни показать, ни написать — окно тогда открывается как
        // раньше, только для чтения. Так бывает у вызовов, которым база не нужна вовсе.
        if (_services is null)
        {
            CommentsPanelEnabled(false);
        }
        else
        {
            ReloadComments();
        }

        // Фокус в текст сразу при открытии: колесо мыши работает и без этого, но PageUp/PageDown,
        // стрелки и Ctrl+End — только у контрола с фокусом, а длинный тикет чаще всего листают
        // именно клавиатурой. Каретка ставится в начало, чтобы окно открывалось на первой строке.
        Loaded += (_, _) =>
        {
            BodyText.Focus();
            BodyText.CaretIndex = 0;
        };
    }

    private void OpenRealTicket_Click(object sender, RoutedEventArgs e)
    {
        try { SandboxTicketBridge.Launch(_ticket.FwLabel, ticketId: _ticket.Id); }
        catch (Exception ex) { AppMessageBox.Show(ex.Message, "Настоящий тикет", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    /// <summary>Раскладывает решение из <see cref="TicketAttachmentsPanelState"/> по элементам окна.
    /// Само решение живёт отдельно и проверяется тестами: случаев три («есть», «нет», «не видно»),
    /// и отличать последние два обязательно.</summary>
    private void ApplyAttachmentsState(TicketAttachmentsPanelState state, List<string?> files)
    {
        AttachmentsHeader.Visibility = state.ShowSection ? Visibility.Visible : Visibility.Collapsed;
        AttachmentsBlock.Visibility = state.ShowSection ? Visibility.Visible : Visibility.Collapsed;

        AttachmentsList.ItemsSource = files;
        AttachmentsList.Visibility = state.ShowList ? Visibility.Visible : Visibility.Collapsed;

        NoAttachmentsText.Text = state.Note;
        NoAttachmentsText.Visibility = state.Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var buttons = state.ShowButtons ? Visibility.Visible : Visibility.Collapsed;
        OpenAttachmentBtn.Visibility = buttons;
        OpenAttachmentsFolderBtn.Visibility = buttons;
    }

    private void OpenAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (AttachmentsList.SelectedItem is not string name || _attachmentsDir is null) return;
        var path = Path.Combine(_attachmentsDir, name);
        if (File.Exists(path))
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private void AttachmentsList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => OpenAttachment_Click(sender, e);

    private void OpenAttachmentsFolder_Click(object sender, RoutedEventArgs e)
    {
        // Кнопки при отсутствии вложений теперь нет вовсе (см. ApplyAttachmentsState), но папку
        // могли удалить, пока окно открыто, — тогда честнее сказать, чем промолчать.
        if (_attachmentsDir is null || !Directory.Exists(_attachmentsDir))
        {
            AppMessageBox.Show("Папки с вложениями больше нет.", "Вложения", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Process.Start(new ProcessStartInfo(_attachmentsDir) { UseShellExecute = true });
    }

    private void CommentsPanelEnabled(bool on)
    {
        NewCommentInput.IsEnabled = on;
        AddCommentBtn.IsEnabled = on;
        if (!on) NoCommentsText.Text = "Обсуждение недоступно";
    }

    private void ReloadComments()
    {
        if (_services is null) return;
        var rows = _services.Db.GetTicketComments(_ticket.Id)
            .Select(c => new CommentRow(
                $"{(string.IsNullOrWhiteSpace(c.Author) ? "—" : c.Author)}" +
                $" ({RolesConfig.RoleLabel(c.AuthorRole)})" +
                $" · {(DateTime.TryParse(c.CreatedAt, out var at) ? at.ToString("dd.MM.yyyy HH:mm") : c.CreatedAt)}",
                c.Text))
            .ToList();

        CommentsList.ItemsSource = rows;
        CommentsList.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NoCommentsText.Visibility = rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Ctrl+Enter отправляет, просто Enter переносит строку. Наоборот было бы нельзя:
    /// многострочную реплику иначе не написать, а она здесь обычное дело.</summary>
    private void NewCommentInput_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == 0) return;
        e.Handled = true;
        AddComment_Click(sender, new RoutedEventArgs());
    }

    private void AddComment_Click(object sender, RoutedEventArgs e)
    {
        if (_services is null) return;
        var text = NewCommentInput.Text.Trim();
        if (text.Length == 0) return;

        // Имя берём из CurrentUserName — тем же источником подписывается и сам тикет
        // (TicketSyncService). CurrentAdLogin у входа аварийным администратором пуст, и реплика
        // тогда подписывалась прочерком, хотя рядом в шапке стояло имя.
        _services.Db.AddTicketComment(_ticket.Id, _services.CurrentUserName, _services.Cfg.CurrentRole(), text);
        // Реплика уезжает тем же молчаливым каналом, что и сам тикет: обсуждение без ответа той
        // стороны — это половина разговора, и ради неё человек не должен вспоминать про выгрузку.
        TicketSyncService.NoteForAutoDrop(_services, _ticket, Core.Services.TicketAutoDrop.Event.Comment, text);
        NewCommentInput.Clear();
        ReloadComments();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
