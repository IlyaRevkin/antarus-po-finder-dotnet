using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Services;

internal static class ForcedSessionExit
{
    private static Timer? _exitDeadline;

    public static void Start(AppSession session)
    {
        // Даём прочитать причину 3 секунды, но не ждём согласия целевой машины. Таймер пула
        // завершает сам процесс даже при модальном окне, занятом Dispatcher или обработчике
        // Closing, который отменяет выход. Application.Shutdown этих гарантий не даёт.
        _exitDeadline = new Timer(_ => Environment.Exit(0), null, TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
        AppLog.Info(AppLog.AreaSync, $"сеанс принудительно завершён ({session.EndedBy}) — выход без ожидания операций");
        var application = Application.Current;
        if (application is null) return;
        foreach (Window window in application.Windows) window.IsEnabled = false;

        var text = new TextBlock
        {
            Text = AppSessions.TerminationNotice(session), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(24), MaxWidth = 480, FontSize = 16,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var notice = new Window
        {
            Title = "Сеанс завершён принудительно", Content = text,
            SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true,
            Icon = new BitmapImage(new Uri("pack://application:,,,/AntarusPoFinder.App;component/Assets/icon.ico", UriKind.Absolute)),
        };
        notice.SetResourceReference(Window.BackgroundProperty, "BgBrush");
        notice.Show();
        notice.Activate();
    }
}
