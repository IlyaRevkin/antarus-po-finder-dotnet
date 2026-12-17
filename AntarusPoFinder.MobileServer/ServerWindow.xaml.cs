using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Hosting;
using Microsoft.Win32;

namespace AntarusPoFinder.MobileServer;

public partial class ServerWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMinutes(10) };
    private MobileAccessServer? _server;
    private MobileCatalog? _catalog;
    private ServerSettings? _settings;
    private string? _loadedPath;
    private bool _busy;
    private bool _dark;

    public ServerWindow()
    {
        InitializeComponent();
        _timer.Tick += async (_, _) => await UpdateAsync(true);
    }

    public void OpenSettings(string? path)
    {
        SettingsPath.Text = path ?? "";
        try
        {
            var full = ServerSettings.ResolvePath(path);
            var settings = ServerSettings.Load(full);
            SettingsPath.Text = _loadedPath = full;
            _settings = settings;
            Listen.Text = settings.ListenAddress;
            Display.Text = settings.DisplayAddress;
            Port.Text = settings.Port.ToString();
            Shared.Text = settings.SharedConfig;
            RootPath.Text = settings.FirmwareRoot;
            Schematics.Text = settings.SchematicsRoot;
            Stats.Text = "Каталог ещё не загружен";
            Report("Настройки сохранятся при запуске. Для доступа с телефона оставьте окно открытым.");
        }
        catch (Exception ex)
        {
            _settings = null;
            Report("Не удалось открыть настройки. " + ex.Message, true);
        }
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "JSON|*.json", FileName = "connections.json", OverwritePrompt = false,
            Title = "Открыть настройки или создать новый файл" };
        if (dialog.ShowDialog(this) == true) OpenSettings(dialog.FileName);
    }

    private void Shared_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Конфиг Finder|po_finder_config.json|JSON|*.json",
            Title = "Выберите po_finder_config.json в папке «Конфиг»" };
        if (dialog.ShowDialog(this) == true) Shared.Text = dialog.FileName;
    }

    private void Root_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Корень диска прошивок" };
        if (dialog.ShowDialog(this) == true) RootPath.Text = dialog.FolderName;
    }

    private void Addresses_Click(object sender, RoutedEventArgs e)
    {
        try { ChooseAddress(ServerSettings.AddressChoices("", ServerSettings.ActiveAddresses())); }
        catch (Exception ex) { Report(ex.Message, true); }
    }

    private void ChooseAddress(string[] choices)
    {
        if (choices.Length == 0)
            throw new InvalidOperationException("Нет активного IPv4. Проверьте сеть или впишите адрес для телефона.");
        Report("Выберите адрес сети, к которой подключён телефон.");
        var menu = new ContextMenu { PlacementTarget = Display, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var address in choices)
        {
            var item = new MenuItem { Header = address };
            item.Click += (_, _) => { Display.Text = address; Report("Адрес выбран. Нажмите «Запустить»."); };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = ServerSettings.ResolvePath(SettingsPath.Text);
            if (_settings is null || !string.Equals(path, _loadedPath, StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(path) || _settings is null)
                {
                    OpenSettings(path);
                    if (_settings is not null) Report("Проверьте загруженные настройки и нажмите «Запустить».");
                    return;
                }
                _settings = ServerSettings.Load(path);
                _loadedPath = path;
            }
            SettingsPath.Text = path;
            if (string.IsNullOrWhiteSpace(Shared.Text)) Shared_Click(sender, e);
            if (string.IsNullOrWhiteSpace(Shared.Text)) { Report("Для запуска выберите общий конфиг."); return; }
            if (string.IsNullOrWhiteSpace(Port.Text)) Port.Text = ServerSettings.DefaultPort.ToString();
            if (!int.TryParse(Port.Text, out var port) || port is < 1 or > 65535)
                throw new ArgumentException("Введите порт от 1 до 65535.");
            var bind = IPAddress.Any;
            if (!string.IsNullOrWhiteSpace(Listen.Text) &&
                (!IPAddress.TryParse(Listen.Text.Trim(), out bind) || bind.AddressFamily != AddressFamily.InterNetwork))
                throw new ArgumentException("Укажите IPv4 для прослушивания или оставьте поле пустым.");
            var choices = ServerSettings.AddressChoices(Display.Text,
                bind.Equals(IPAddress.Any) ? ServerSettings.ActiveAddresses() : [bind]);
            if (choices.Length != 1) { ChooseAddress(choices); return; }

            SetBusy(true);
            Report("Читаю общий конфиг…");
            var settings = _settings;
            settings.ListenAddress = Listen.Text.Trim();
            settings.DisplayAddress = Display.Text.Trim();
            settings.Port = port;
            settings.SharedConfig = Path.GetFullPath(Shared.Text.Trim());
            if (string.Equals(settings.SharedConfig, path, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Для настроек сервера и общего конфига нужны разные файлы.");
            // Иначе даже открытие базы отправит запись в журнал профиля Finder.
            Core.Services.AppLog.Folder = Path.Combine(Path.GetDirectoryName(path)!, "logs");
            var catalog = _catalog = new MobileCatalog(path);
            var snapshot = await Task.Run(() => catalog.Read(settings.SharedConfig)!);
            if (string.IsNullOrWhiteSpace(RootPath.Text))
            {
                if (string.IsNullOrWhiteSpace(snapshot.SourceRoot) ||
                    MessageBox.Show(this, $"Использовать корень из снимка?\n{snapshot.SourceRoot}", Title,
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    Report("Укажите корень диска прошивок, доступный серверу.");
                    return;
                }
                RootPath.Text = snapshot.SourceRoot;
            }
            settings.FirmwareRoot = RootPath.Text.Trim();
            if (!Path.IsPathFullyQualified(settings.FirmwareRoot))
                throw new ArgumentException("Укажите полный путь к корню диска прошивок.");
            settings.SchematicsRoot = Schematics.Text;
            settings.Save(path);
            await Task.Run(() => catalog.Apply(snapshot, settings.FirmwareRoot));
            ShowStats(catalog);
            _server = new MobileAccessServer(port, settings.Token,
                (route, query) => catalog.Render(route, query, settings.Token), catalog.IoMap,
                listenAddress: bind, displayAddress: choices[0]);
            Url.Text = _server.Url;
            Qr.Source = MobileQr.Create(_server.Url);
            _timer.Start();
            Report("Отсканируйте QR-код в локальной сети. Не передавайте ссылку посторонним.");
        }
        catch (Exception ex)
        {
            ShutdownServer();
            Report("Сервер не запущен. " + ex.Message, true);
        }
        finally { SetBusy(false); }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await UpdateAsync(false);

    private async Task UpdateAsync(bool onlyChanged)
    {
        if (_busy || _catalog is not { } catalog || _settings is not { } settings) return;
        SetBusy(true);
        try
        {
            await Task.Run(() =>
            {
                if (catalog.Read(settings.SharedConfig, onlyChanged) is { } snapshot)
                    catalog.Apply(snapshot, settings.FirmwareRoot);
            });
            ShowStats(catalog);
            Report("Проверка завершена. Следующая проверка через 10 минут.");
        }
        catch (Exception ex) { Report("Не удалось обновить каталог. " + ex.Message, true); }
        finally { SetBusy(false); }
    }

    private void ShowStats(MobileCatalog catalog) =>
        Stats.Text = $"Версия каталога · {catalog.Version}\nОбновлён · {catalog.Updated:G}\nПрошивок · {catalog.Count}";

    private void SetBusy(bool busy)
    {
        _busy = busy;
        var running = _server is not null;
        Start.IsEnabled = Fields.IsEnabled = !busy && !running;
        Stop.IsEnabled = Refresh.IsEnabled = !busy && running;
        State.Text = busy ? "Загрузка…" : running ? "Работает" : "Остановлен";
        State.SetResourceReference(ForegroundProperty, running ? "SuccessBrush" : "TextBrush");
    }

    private void Report(string message, bool error = false)
    {
        Notice.SetResourceReference(ForegroundProperty, error ? "ErrorBrush" : "TextMutedBrush");
        Notice.Text = message;
    }

    private void ShutdownServer()
    {
        _timer.Stop();
        _server?.Dispose();
        _server = null;
        _catalog?.Dispose();
        _catalog = null;
        Url.Clear();
        Qr.Source = null;
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        ShutdownServer();
        SetBusy(false);
        Report("Сервер остановлен.");
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_busy) { e.Cancel = true; Report("Дождитесь окончания загрузки каталога."); }
        else if (!e.Cancel) ShutdownServer();
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        _dark = !_dark;
        var theme = _dark ? "Dark" : "Light";
        Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri($"/AntarusPoFinder.MobileServer;component/Themes/{theme}.xaml", UriKind.Relative)
        };
    }
}
