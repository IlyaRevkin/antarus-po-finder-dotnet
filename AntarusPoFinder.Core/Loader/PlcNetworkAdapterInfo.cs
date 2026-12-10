namespace AntarusPoFinder.Core.Loader;

/// <summary>Снимок интерфейса: имя предназначено человеку, ID — настройкам Loader.
/// IP и имя меняются при DHCP и переименовании, поэтому сохраняем именно ID.</summary>
public sealed record PlcNetworkAdapterInfo(string Id, string Name, string Address, bool IsUp)
{
    public string LoaderKey => $"{Id}|{Address}";
    public override string ToString() => $"{Name} ({(IsUp ? Address.Length > 0 ? Address : "без IPv4" : "нет связи")})";

    /// <summary>Старый ключ ID|IPv4 разрешаем по ID и строим заново перед передачей Loader:
    /// его Ethernet-резолвер требует точного совпадения полного ключа, даже после DHCP.
    /// Поддержка имени нужна для настроек Finder, записанных до перехода на ID.</summary>
    public static PlcNetworkAdapterInfo? Find(IEnumerable<PlcNetworkAdapterInfo> adapters, string selection)
    {
        if (string.IsNullOrWhiteSpace(selection)) return null;
        var saved = selection.Trim();
        var separator = saved.LastIndexOf('|');
        var id = separator > 0 ? saved[..separator] : saved;
        var candidates = adapters.ToList();
        var byId = candidates.Where(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byId.Count > 0) return byId.Count == 1 ? byId[0] : null;
        var byName = candidates.Where(a => string.Equals(a.Name, saved, StringComparison.OrdinalIgnoreCase)).ToList();
        // При неоднозначном старом имени нельзя случайно направить загрузку в другую сеть.
        return byName.Count == 1 ? byName[0] : null;
    }
}
