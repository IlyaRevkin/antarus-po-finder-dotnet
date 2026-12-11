using System.Windows;
using System.Windows.Controls;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

public partial class EthernetProfileDialog : Window
{
    private readonly ConfigService _cfg;
    private readonly IReadOnlyList<PlcNetworkAdapterInfo> _availableAdapters;
    private readonly List<AdapterOption> _adapters = new() { new("", "Адаптер, выбранный в Loader") };
    private EthernetConnectionProfile _editing = new();
    private bool _ready;
    internal EthernetConnectionProfile? SelectedProfile { get; private set; }
    internal string SelectedAdapter => (AdapterBox.SelectedItem as AdapterOption)?.Id ?? "";

    internal EthernetProfileDialog(ConfigService cfg, EthernetConnectionProfile? last,
        IReadOnlyList<PlcNetworkAdapterInfo>? adapters = null)
    {
        _cfg = cfg;
        _availableAdapters = adapters ?? PlcLinkCheck.AdapterDetails();
        InitializeComponent();
        var profiles = cfg.LoaderEthernetProfiles();
        ProfilesBox.ItemsSource = profiles;
        IntroText.Text = profiles.Count == 0
            ? "Создайте первый профиль ETH для загрузки в ПЛК."
            : "Выберите профиль или создайте новый. Параметры выбранного профиля можно изменить здесь.";
        _adapters.AddRange(_availableAdapters.Select(a => new AdapterOption(a.Id, a.ToString())));
        _ready = true;
        ProfilesBox.SelectedItem = profiles.FirstOrDefault(p => p.Id == last?.Id);
        if (ProfilesBox.SelectedItem is null)
            Edit(new EthernetConnectionProfile { Name = "DHCP", IpAddress = cfg.LoaderPlcIp(), SubnetMask = "255.255.255.0" });
    }

    private sealed record AdapterOption(string Id, string Caption)
    {
        public override string ToString() => Caption;
    }

    private void Profile_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ready && ProfilesBox.SelectedItem is EthernetConnectionProfile profile) Edit(profile);
    }

    private void Edit(EthernetConnectionProfile profile)
    {
        _editing = profile;
        SelectAdapter(_cfg.LoaderEthernetProfileAdapter(profile.Id));
        ProfileNameBox.Text = profile.Name;
        IpBox.Text = profile.IpAddress;
        MaskBox.Text = profile.SubnetMask;
        GatewayBox.Text = profile.Gateway;
        DhcpRadio.IsChecked = profile.AddressMode == EthernetAddressMode.Dhcp;
        StaticRadio.IsChecked = profile.AddressMode == EthernetAddressMode.Static;
        UpdateMode();
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void SelectAdapter(string saved)
    {
        var current = PlcNetworkAdapterInfo.Find(_availableAdapters, saved);
        var id = current?.Id ?? saved;
        var option = _adapters.FirstOrDefault(a => a.Id == id);
        if (option is null)
        {
            option = new(id, "Сохранённый адаптер (сейчас недоступен)");
            _adapters.Add(option);
        }
        AdapterBox.ItemsSource = null;
        AdapterBox.ItemsSource = _adapters;
        AdapterBox.SelectedItem = option;
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e)
    {
        ProfilesBox.SelectedItem = null;
        Edit(new EthernetConnectionProfile { SubnetMask = "255.255.255.0" });
        ProfileNameBox.Focus();
    }

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (StaticRadio.IsChecked == true && ProfileNameBox.Text == "DHCP")
            ProfileNameBox.Text = "Статический IP";
        UpdateMode();
    }

    private void UpdateMode()
    {
        var isStatic = StaticRadio.IsChecked == true;
        StaticFields.Visibility = isStatic ? Visibility.Visible : Visibility.Collapsed;
        DhcpHint.Visibility = isStatic ? Visibility.Collapsed : Visibility.Visible;
    }

    internal EthernetConnectionProfile Draft() => (_editing with
    {
        Name = ProfileNameBox.Text,
        AddressMode = StaticRadio.IsChecked == true ? EthernetAddressMode.Static : EthernetAddressMode.Dhcp,
        IpAddress = IpBox.Text, SubnetMask = MaskBox.Text, Gateway = GatewayBox.Text,
    }).Normalize();

    private void Continue_Click(object sender, RoutedEventArgs e)
    {
        var profile = Draft();
        if (profile.ValidationError() is { } error)
        {
            ErrorText.Text = error;
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        SelectedProfile = profile;
        DialogResult = true;
    }

    internal static EthernetConnectionProfile? Ask(Window? owner, ConfigService cfg, EthernetConnectionProfile? last)
    {
        var dialog = new EthernetProfileDialog(cfg, last) { Owner = owner };
        if (dialog.ShowDialog() != true) return null;
        cfg.SetLoaderNetworkAdapter(dialog.SelectedAdapter);
        cfg.SetLoaderEthernetProfileAdapter(dialog.SelectedProfile!.Id, dialog.SelectedAdapter);
        return dialog.SelectedProfile;
    }
}
