using System.Windows;
using System.Windows.Controls;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.App.Views;

/// <summary>Сообщение о баге В ПРОШИВКЕ — то, что открывается жучком на карточке выдачи.
///
/// Отдельное окно, а не общая форма тикета, ради двух вещей, которых у обычного тикета нет:
/// прошивка уже подставлена (её не надо называть словами, и её нельзя назвать неправильно) и
/// критичность выбирается явно. Критичность спрашивается именно здесь, у наладчика на объекте:
/// он единственный, кто видит, стоит ли шкаф. Программисту, читающему список через неделю,
/// восстановить это уже неоткуда.</summary>
public partial class FwBugDialog : Window
{
    private string _severity = FwBugSeverity.Major;

    public FwBugDialog(string fwLabel, bool remoteHelp = false, bool canGrantAccess = false, bool manualApproval = false)
    {
        InitializeComponent();
        FwLabelText.Text = string.IsNullOrWhiteSpace(fwLabel) ? "не указана" : fwLabel;
        RemoteHelpPanel.Visibility = Visibility.Visible;
        GrantRemoteCheck.Visibility = canGrantAccess ? Visibility.Visible : Visibility.Collapsed;
        if (manualApproval) GrantRemoteCheck.Content = "Запросить помощь с подтверждением через RustDesk";
        RemoteHelpHint.Text = canGrantAccess && manualApproval
            ? "При отправке с галочкой программист сможет запросить подключение в течение 30 минут. Подтвердите его в RustDesk на этом компьютере."
            : canGrantAccess
            ? "При отправке с галочкой RustDesk откроет временный доступ на 30 минут. Закрыть его можно в этом тикете."
            : "Доступ к этому компьютеру может открыть наладчик, создавший тикет, в окне тикета.";
        if (remoteHelp)
        {
            Title = "Помощь программиста";
            CreateTicketButton.Content = "Отправить запрос";
        }

        foreach (var (id, label) in FwBugSeverity.All)
        {
            var rb = new RadioButton
            {
                Content = label,
                Tag = id,
                Margin = new Thickness(0, 0, 16, 0),
                IsChecked = id == _severity,
            };
            rb.Checked += (s, _) => _severity = (string)((RadioButton)s).Tag;
            SeverityPanel.Children.Add(rb);
        }

        Loaded += (_, _) => BodyInput.Focus();
    }

    /// <summary>По умолчанию «Серьёзный», а не «Критичный»: предлагать самый громкий уровень значит
    /// получить его во всех тикетах подряд, и шкала перестанет что-либо означать.</summary>
    public string Severity => _severity;

    public string TicketText => BodyInput.Text.Trim();
    public bool GrantRemoteAccess => RemoteHelpPanel.Visibility == Visibility.Visible
        && GrantRemoteCheck.Visibility == Visibility.Visible && GrantRemoteCheck.IsChecked == true;

    private void Create_Click(object sender, RoutedEventArgs e)
    {
        if (TicketText.Length == 0)
        {
            AppMessageBox.Show("Опишите, что именно не так с прошивкой.", "Баг в прошивке",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
