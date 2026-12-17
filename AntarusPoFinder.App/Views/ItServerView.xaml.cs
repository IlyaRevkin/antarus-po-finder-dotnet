using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Hosting;
using Microsoft.Win32;

namespace AntarusPoFinder.App.Views;

public partial class ItServerView : UserControl
{
    private readonly AppServices _services;
    private readonly IAppHost _host;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private FinderMobileServer Mobile => _services.MobileServer;
    private bool IsAdmin => AppSessions.IsAdmin(_services.Cfg.CurrentRole());

    public ItServerView(AppServices services, IAppHost host)
    {
        InitializeComponent();
        _services = services;
        _host = host;
        Loaded += (_, _) => Load();
        Unloaded += (_, _) => _timer.Stop();
        _timer.Tick += (_, _) => UpdateState();
        Port.TextChanged += (_, _) => UpdateWarning();
    }

    private void Load()
    {
        IsEnabled = IsAdmin;
        if (!IsEnabled) return;
        ApplyButton.IsEnabled = false;
        Feedback.Text = "";
        try
        {
            Autostart.IsChecked = AutostartService.IsEnabled();
            FirmwareLabel.Text = $"Диск прошивок · в Finder  {_services.Cfg.RootPath()}";
            SchematicsLabel.Text = $"Схемы · в Finder  {_services.Cfg.SecondDiskPath()}";
            ReadFile(ServerSettings.ResolvePath(_services.Cfg.Get(FinderMobileServer.PathKey)));
            EnableServer.IsChecked = Mobile.Managed;
            var addresses = ServerSettings.AddressChoices("", ServerSettings.ActiveAddresses());
            Addresses.ItemsSource = new[] { "Выбрать IPv4" }.Concat(addresses);
            Addresses.SelectedIndex = 0;
            Addresses.Visibility = addresses.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) { Feedback.Text = ex.Message; }
        RefreshStatus();
        _timer.Start();
    }

    private void ReadFile(string path)
    {
        // Просмотр не должен создавать файл в ProgramData или менять закладки.
        ApplyButton.IsEnabled = false;
        SettingsPath.Text = path;
        var settings = ServerSettings.Read(path);
        Addresses.SelectedIndex = Addresses.Items.Count > 0 ? 0 : -1;
        DisplayAddress.Text = settings.DisplayAddress;
        ListenAddress.Text = settings.ListenAddress;
        Port.Text = settings.Port.ToString();
        FirmwareRoot.Text = settings.FirmwareRoot;
        SchematicsRoot.Text = settings.SchematicsRoot;
        ApplyButton.IsEnabled = !FinderMobileServer.Sandbox;
    }

    private void Address_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (Addresses.SelectedIndex > 0 && Addresses.SelectedItem is string ip)
        {
            DisplayAddress.Text = ip;
            Addresses.SelectedIndex = 0;
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Выберите существующий или новый файл настроек сервера",
            FileName = "connections.json", Filter = "Настройки сервера (*.json)|*.json",
            OverwritePrompt = false
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            ReadFile(dialog.FileName);
            Feedback.Text = "Проверьте настройки и нажмите «Применить».";
        }
        catch (Exception ex) { Feedback.Text = ex.Message; }
    }

    private static string Root(string value)
    {
        value = value.Trim();
        if (value.Length > 0 && !Path.IsPathFullyQualified(value))
            throw new ArgumentException("Для папок укажите полный путь или UNC.");
        return value;
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!IsAdmin || FinderMobileServer.Sandbox) return;
        try
        {
            var path = SettingsPath.Text;
            // Токен и источник общего каталога могли поменять в отдельном окне сервера.
            var settings = ServerSettings.Read(path);
            settings.FinderEnabled = EnableServer.IsChecked == true;
            settings.DisplayAddress = DisplayAddress.Text.Trim();
            settings.ListenAddress = ListenAddress.Text.Trim();
            settings.Port = int.TryParse(Port.Text, out var port) ? port : 0;
            settings.FirmwareRoot = Root(FirmwareRoot.Text);
            settings.SchematicsRoot = Root(SchematicsRoot.Text);
            FinderMobileServer.Validate(settings);
            settings.Save(path);
            _services.Cfg.Set(FinderMobileServer.PathKey, path);
            Mobile.Apply(_services, settings);
            RefreshStatus();
            Feedback.Text = Mobile.Error ?? "Настройки сохранены.";
            if (Autostart.IsChecked != AutostartService.IsEnabled())
                AutostartService.SetEnabled(Autostart.IsChecked == true);
        }
        catch (Exception ex) { Feedback.Text = ex.Message; }
    }

    private void RefreshStatus()
    {
        UpdateState();
        UpdateWarning();
        var url = Mobile.Session?.Server.Url;
        QrImage.Visibility = LinkPanel.Visibility = url == null ? Visibility.Collapsed : Visibility.Visible;
        UrlBox.Text = url ?? "";
        QrImage.Source = url == null ? null : MobileQr.Create(url);
    }

    private void UpdateState()
    {
        State.Text = Mobile.Session is { } session
            ? $"{(Mobile.Managed ? "Работает" : "Временный доступ")} с {session.Started:g} · запросов {session.Server.Served}"
            : Mobile.Error == null ? "Остановлен" : $"Остановлен · {Mobile.Error}";
    }

    private void UpdateWarning()
    {
        Warning.Text = $"Откройте TCP {Mobile.Session?.Server.Port.ToString() ?? Port.Text} в брандмауэре только для сети телефонов. " +
            "По HTTP ссылка даёт доступ без пароля. Не публикуйте порт в интернете.";
    }

    private void Copy_Click(object sender, RoutedEventArgs e) =>
        ClipboardSafe.TrySetTextWithNote(UrlBox.Text, this, _host, "Адрес скопирован");
}
