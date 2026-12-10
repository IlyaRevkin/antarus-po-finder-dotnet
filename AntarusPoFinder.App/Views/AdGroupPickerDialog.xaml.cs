using System.Windows;
using System.Windows.Controls;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.App.ViewModels;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.App.Views;

public partial class AdGroupPickerDialog : Window
{
    private bool _busy;
    private bool _closed;
    private readonly IReadOnlyList<AppUser> _observedUsers;

    public string? SelectedGroupName { get; private set; }
    public string Domain => DomainInput.Text.Trim();

    public AdGroupPickerDialog(string role, string domain, string suggestedLogin,
        IReadOnlyList<AppUser>? observedUsers = null)
    {
        _observedUsers = observedUsers ?? Array.Empty<AppUser>();
        InitializeComponent();
        Title = BuildTitle(role);
        DomainInput.Text = MachineDomainProbe.Suggest(domain);
        LoginInput.Text = suggestedLogin;
        ShowObservedGroups();
    }

    private void ObservedGroups_Click(object sender, RoutedEventArgs e) => ShowObservedGroups();

    private void ShowObservedGroups()
    {
        if (_busy) return;
        var groups = AdGroupSnapshot.ObservedGroups(_observedUsers, Domain, NameFilterInput.Text);
        GroupsGrid.ItemsSource = groups;
        StatusText.Text = $"Из снимков входа в домен «{Domain}»: {groups.Count} групп. " +
            "Каталог не запрашивается, пароль не нужен. Снимки могут устареть или быть неполными. " +
            "Выбор сохраняет только имя группы для последующей проверки роли при входе.";
    }

    internal static string BuildTitle(string role) => $"Группа для роли «{RolesConfig.RoleLabel(role)}»";

    internal static string? ValidateCredentials(string domain, string login, string password)
    {
        if (string.IsNullOrWhiteSpace(domain)) return "Укажите домен.";
        // Локальная учётная запись Windows не имеет доступа к AD. Явные реквизиты
        // обязательны в диалоге, чтобы запрос не ушёл незаметно от другого пользователя.
        if (string.IsNullOrWhiteSpace(login)) return "Укажите доменный логин.";
        if (string.IsNullOrEmpty(password)) return "Введите пароль доменной учётной записи.";
        return null;
    }

    private async void Search_Click(object sender, RoutedEventArgs e) => await FindGroupsAsync(false);
    private async void MyGroups_Click(object sender, RoutedEventArgs e) => await FindGroupsAsync(true);

    internal static string BuildStatus(AdGroupList result, bool onlyMine, string login)
    {
        if (result.FatalError is not null) return result.FatalError;
        string status;
        if (result.Truncated)
            status = $"Достигнут предел списка: показано {result.Groups.Count} групп. Уточните поиск по имени кнопкой «Искать».";
        else if (result.Groups.Count > 0)
            status = $"Найдено групп: {result.Groups.Count}. Выберите группу в списке.";
        else if (result.Warning is not null)
            status = "Список групп получить полностью не удалось.";
        else if (onlyMine)
            status = $"Пользователь «{login.Trim()}» найден, но групп у него нет. Проверьте членство с администратором домена.";
        else
            status = "Группы не найдены. Уточните имя группы и повторите поиск.";
        return result.Warning is null ? status : $"{status} {result.Warning}";
    }

    private async Task FindGroupsAsync(bool onlyMine)
    {
        if (_busy) return;
        var domain = Domain;
        var login = LoginInput.Text.Trim();
        var password = PasswordInput.Password;
        var filter = NameFilterInput.Text.Trim();
        var error = ValidateCredentials(domain, login, password);
        if (error is not null)
        {
            StatusText.Text = error;
            return;
        }

        GroupsGrid.ItemsSource = null;
        SetBusy(true);
        StatusText.Text = "Спрашиваем домен о группах… Можно отменить и закрыть окно.";
        try
        {
            // Сеть остаётся в фоне; все поля прочитаны заранее, WPF-контролы туда не передаются.
            var result = await Task.Run(() => onlyMine
                ? AdGroupDirectory.GroupsOfUser(domain, login, password, login)
                : AdGroupDirectory.Search(domain, login, password, filter));
            // Отмена не прерывает синхронный LDAP-вызов, но его поздний ответ уже не меняет окно.
            if (_closed) return;
            GroupsGrid.ItemsSource = result.Groups;
            StatusText.Text = BuildStatus(result, onlyMine, login);
        }
        catch (Exception ex)
        {
            if (!_closed) StatusText.Text = AdGroupDirectory.DescribeError(ex, domain);
        }
        finally
        {
            if (!_closed) SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        CredentialsPanel.IsEnabled = !busy;
        SearchPanel.IsEnabled = !busy;
        GroupsGrid.IsEnabled = !busy;
        SelectButton.IsEnabled = !busy && GroupsGrid.SelectedItem is AdGroupInfo;
    }

    private void Groups_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectButton is not null)
            SelectButton.IsEnabled = !_busy && GroupsGrid.SelectedItem is AdGroupInfo;
    }

    private void Identity_Changed(object sender, TextChangedEventArgs e)
    {
        // Старую группу нельзя записать вместе с новым доменом. При смене реквизитов
        // результат сбрасывается, иначе одинаковое имя могло бы дать права другой группе.
        if (GroupsGrid is null || StatusText is null) return;
        GroupsGrid.ItemsSource = null;
        StatusText.Text = "Нажмите «Из входов» для сохранённых снимков или запросите каталог.";
    }

    private void Select_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || GroupsGrid.SelectedItem is not AdGroupInfo group) return;
        SelectedGroupName = group.Name;
        DialogResult = true;
    }

    private void Dialog_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        PasswordInput.Clear();
    }
}
