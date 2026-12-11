using System.Text.Json;
using AntarusPoFinder.Core.Loader;

namespace AntarusPoFinder.Core.Services;

public partial class ConfigService
{
    public const string EthernetProfileKeyPrefix = "loader_eth_profile_";
    public const string LastEthernetProfileKey = "loader_eth_last_profile";
    public const string EthernetProfileAdapterKeyPrefix = "loader_eth_adapter_";

    // Определение сети переносимо, ID сетевой карты — только для этого компьютера.
    public static bool IsLocalEthernetProfileSetting(string key) =>
        key.StartsWith(EthernetProfileAdapterKeyPrefix, StringComparison.Ordinal);

    public string LoaderEthernetProfileAdapter(string profileId)
    {
        var key = EthernetProfileAdapterKeyPrefix + profileId;
        return _db.HasSetting(key) ? Get(key) : LoaderNetworkAdapter();
    }

    public void SetLoaderEthernetProfileAdapter(string profileId, string adapter)
    {
        if (!Guid.TryParseExact(profileId, "N", out _)) throw new ArgumentException("Некорректный ID профиля.", nameof(profileId));
        Set(EthernetProfileAdapterKeyPrefix + profileId, adapter.Trim());
    }

    // Каждому профилю — свой ключ: синхронизация settings добавляет/обновляет записи,
    // но не переносит удаления. Список не заменяем и удалениями не управляем.
    // Пустая установленная база сразу поддерживает профили; предустановленных профилей нет.
    public IReadOnlyList<EthernetConnectionProfile> LoaderEthernetProfiles()
    {
        var profiles = new List<EthernetConnectionProfile>();
        foreach (var (key, value) in _db.GetAllSettings())
        {
            if (!key.StartsWith(EthernetProfileKeyPrefix, StringComparison.Ordinal)) continue;
            try
            {
                var profile = JsonSerializer.Deserialize<EthernetConnectionProfile>(value);
                if (profile is not null && Guid.TryParseExact(profile.Id, "N", out _)
                    && Enum.IsDefined(profile.AddressMode) && key == EthernetProfileKeyPrefix + profile.Id)
                    profiles.Add(profile);
            }
            catch (JsonException) { /* Повреждение одного профиля не скрывает остальные. */ }
        }
        return profiles.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public EthernetConnectionProfile? LastLoaderEthernetProfile()
    {
        var profiles = LoaderEthernetProfiles();
        return profiles.FirstOrDefault(p => p.Id == Get(LastEthernetProfileKey)) ?? profiles.FirstOrDefault();
    }

    public EthernetConnectionProfile SaveLoaderEthernetProfile(EthernetConnectionProfile profile)
    {
        profile = profile.Normalize();
        if (profile.ValidationError() is { } error) throw new ArgumentException(error, nameof(profile));
        var key = EthernetProfileKeyPrefix + profile.Id;
        var json = JsonSerializer.Serialize(profile);
        // Повторный выбор без правок не должен блокировать входящее обновление профиля.
        if (Get(key) != json)
        {
            Set(key, json);
            MarkEditedHere([key]);
        }
        return profile;
    }

    public void UseLoaderEthernetProfile(EthernetConnectionProfile profile)
    {
        profile = SaveLoaderEthernetProfile(profile);
        Set(LastEthernetProfileKey, profile.Id);
        SetLoaderPlcIp(profile.IpAddress);
        SetLoaderNetworkAdapter(LoaderEthernetProfileAdapter(profile.Id));
    }
}
