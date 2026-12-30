using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AntarusPoFinder.App;

/// <summary>Drop-in themed replacement for <see cref="MessageBox"/>.Show — same signature, same
/// call sites, but renders as a normal (dark/light-themed) WPF window instead of the native Win32
/// message box, which always paints white/OS-light chrome regardless of the app's theme. Native
/// MessageBox popups fire on nearly every action in this app (validation, confirmations, results),
/// so leaving them un-themed made almost every window in the app flash white against the dark UI.</summary>
public static class AppMessageBox
{
    public static MessageBoxResult Show(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        => Show(messageBoxText, caption, button, icon, MessageBoxResult.None);

    public static MessageBoxResult Show(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon, MessageBoxResult defaultResult)
        => ShowCore(messageBoxText, caption, button, icon, defaultResult, scrollMessage: false);

    /// <summary>Полный план операции с прокруткой: даже длинный список доступен до подтверждения.
    /// Enter и закрытие окна по умолчанию отказывают в выполнении.</summary>
    public static MessageBoxResult ShowPlan(string planText, string caption)
        => ShowCore(planText, caption, MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No, scrollMessage: true);

    private static MessageBoxResult ShowCore(string messageBoxText, string caption, MessageBoxButton button,
        MessageBoxImage icon, MessageBoxResult defaultResult, bool scrollMessage)
    {
        var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                    ?? Application.Current.MainWindow;

        var (glyph, brushKey) = icon switch
        {
            MessageBoxImage.Warning => ("⚠", "WarningBrush"),
            MessageBoxImage.Error => ("✕", "ErrorBrush"),
            MessageBoxImage.Question => ("?", "AccentBrush"),
            _ => ("ℹ", "AccentBrush"),
        };

        var result = MessageBoxResult.None;
        var win = new Window
        {
            Icon = new System.Windows.Media.Imaging.BitmapImage(new System.Uri(
                "pack://application:,,,/AntarusPoFinder.App;component/Assets/icon.ico", System.UriKind.Absolute)),
            Title = caption,
            SizeToContent = SizeToContent.WidthAndHeight,
            MinWidth = 320,
            MaxWidth = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
        };
        if (owner is not null && owner != win)
        {
            win.Owner = owner;
        }
        win.SetResourceReference(Window.BackgroundProperty, "BgBrush");
        win.SetResourceReference(Window.ForegroundProperty, "TextBrush");

        var root = new Grid { Margin = new Thickness(20) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var messageRow = new Grid();
        messageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        messageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconText = new TextBlock
        {
            Text = glyph,
            FontSize = 26,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 16, 0),
            VerticalAlignment = VerticalAlignment.Top,
        };
        iconText.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        Grid.SetColumn(iconText, 0);

        var messageText = new TextBlock
        {
            Text = messageBoxText,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 420,
        };
        messageText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        FrameworkElement messageContent = messageText;
        if (scrollMessage)
            messageContent = new ScrollViewer
            {
                Content = messageText,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = SystemParameters.WorkArea.Height * 0.6,
            };
        Grid.SetColumn(messageContent, 1);

        messageRow.Children.Add(iconText);
        messageRow.Children.Add(messageContent);
        Grid.SetRow(messageRow, 0);

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 20, 0, 0),
        };
        Grid.SetRow(buttonPanel, 1);

        void AddButton(string content, MessageBoxResult r, bool isDefault, bool isCancel, bool primary)
        {
            var btn = new Button
            {
                Content = content,
                Width = 90,
                Height = 34,
                Margin = new Thickness(8, 0, 0, 0),
                IsDefault = isDefault,
                IsCancel = isCancel,
            };
            if (!primary)
                btn.SetResourceReference(Button.StyleProperty, "SecondaryButton");
            btn.Click += (_, _) => { result = r; win.Close(); };
            buttonPanel.Children.Add(btn);
        }

        // ПОРЯДОК КНОПОК: согласие слева, отказ справа. Просьба Павлова Н. от 30.12.2026 — «кнопка
        // ДА всегда слева, кнопка НЕТ всегда справа, так привычнее». Это единственное место, где
        // кнопки вопросов вообще собираются, поэтому порядок меняется разом во всей программе и
        // разойтись между окнами не может.
        //
        // ⚠️ Переставлены только места на экране. Какая кнопка нажимается по Enter, какая по Esc и
        // что означает крестик — решают по-прежнему defaultResult и isCancel, а не положение: у
        // опасных вопросов умолчание остаётся «Нет», и закрытие окна по-прежнему равно отказу.
        // Привязать это к позиции значило бы превратить косметическую правку в тихое изменение
        // того, что происходит при случайном Enter над вопросом об удалении.
        switch (button)
        {
            case MessageBoxButton.YesNo:
                AddButton("Да", MessageBoxResult.Yes, defaultResult == MessageBoxResult.Yes, false, defaultResult != MessageBoxResult.No);
                AddButton("Нет", MessageBoxResult.No, defaultResult == MessageBoxResult.No, true, defaultResult == MessageBoxResult.No);
                break;
            case MessageBoxButton.OKCancel:
                AddButton("ОК", MessageBoxResult.OK, true, false, true);
                AddButton("Отмена", MessageBoxResult.Cancel, false, true, false);
                break;
            default:
                AddButton("ОК", MessageBoxResult.OK, true, true, true);
                break;
        }

        root.Children.Add(messageRow);
        root.Children.Add(buttonPanel);
        win.Content = root;

        // Closing via the title-bar X (rather than a button) should behave like declining a
        // destructive confirmation, never like accepting one.
        win.Closing += (_, _) =>
        {
            if (result == MessageBoxResult.None)
                result = button == MessageBoxButton.YesNo ? MessageBoxResult.No : MessageBoxResult.Cancel;
        };
        win.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) win.Close();
        };

        win.ShowDialog();
        return result;
    }
}
