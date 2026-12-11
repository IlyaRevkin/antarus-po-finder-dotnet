using System.Net;
using System.Net.Sockets;

namespace AntarusPoFinder.Core.Loader;

public enum EthernetAddressMode { Dhcp, Static }

/// <summary>Параметры подключения к ПЛК. Маска и шлюз — памятка о сети объекта:
/// Loader принимает только режим, адрес ПЛК и локальный адаптер, настройки ОС не меняем.</summary>
public sealed record EthernetConnectionProfile
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "";
    public EthernetAddressMode AddressMode { get; init; }
    public string IpAddress { get; init; } = "";
    public string SubnetMask { get; init; } = "";
    public string Gateway { get; init; } = "";

    public string Summary => AddressMode == EthernetAddressMode.Dhcp
        ? "DHCP · автоматическое подключение" : $"Статический · {IpAddress} / {SubnetMask}";
    public override string ToString() => $"{Name} — {Summary}";

    public EthernetConnectionProfile Normalize() => this with
    {
        Name = Name?.Trim() ?? "",
        IpAddress = AddressMode == EthernetAddressMode.Dhcp ? "" : IpAddress?.Trim() ?? "",
        SubnetMask = AddressMode == EthernetAddressMode.Dhcp ? "" : SubnetMask?.Trim() ?? "",
        Gateway = AddressMode == EthernetAddressMode.Dhcp ? "" : Gateway?.Trim() ?? "",
    };

    public string? ValidationError()
    {
        if (!Guid.TryParseExact(Id, "N", out _)) return "Некорректный идентификатор профиля.";
        if (string.IsNullOrWhiteSpace(Name)) return "Введите название профиля.";
        if (!Enum.IsDefined(AddressMode)) return "Выберите DHCP или статический адрес.";
        if (AddressMode == EthernetAddressMode.Dhcp) return null;
        if (!TryIpv4(IpAddress, out var ip) || !IsHost(ip)) return "Введите корректный IPv4-адрес ПЛК (например, 192.168.1.10).";
        if (!TryIpv4(SubnetMask, out var mask) || mask == 0 || mask == uint.MaxValue
            || ((~mask + 1) & ~mask) != 0)
            return "Введите непрерывную маску подсети (например, 255.255.255.0).";
        if ((ip & ~mask) == 0 || (ip & ~mask) == ~mask)
            return "Адрес ПЛК не должен быть адресом сети или широковещательным адресом.";
        if (!string.IsNullOrWhiteSpace(Gateway)
            && (!TryIpv4(Gateway, out var gateway) || !IsHost(gateway)
                || (gateway & mask) != (ip & mask) || (gateway & ~mask) == 0
                || (gateway & ~mask) == ~mask || gateway == ip))
            return "Шлюз должен быть отдельным IPv4-адресом узла в подсети ПЛК; либо оставьте поле пустым.";
        return null;
    }

    private static bool IsHost(uint ip) => (ip >> 24) is > 0 and < 224 && (ip >> 24) != 127;

    private static bool TryIpv4(string? text, out uint value)
    {
        value = 0;
        if (text is null) return false;
        var parts = text.Trim().Split('.');
        if (parts.Length != 4 || parts.Any(p => p.Length is < 1 or > 3
            || p.Any(c => c is < '0' or > '9') || (p.Length > 1 && p[0] == '0') || !byte.TryParse(p, out _))
            || !IPAddress.TryParse(text.Trim(), out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        foreach (var b in address.GetAddressBytes()) value = (value << 8) | b;
        return true;
    }
}
