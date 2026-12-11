using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Core.Loader;

/// <summary>Общий вход перед загрузкой: USB и сборка проходят без вопроса и записи профилей.</summary>
public static class EthernetProfileSelection
{
    public static bool BeforeStart(ConfigService cfg, LoaderOperation operation,
        Func<EthernetConnectionProfile?, EthernetConnectionProfile?> ask,
        out EthernetConnectionProfile? selected, PlcConnectionMode? mode = null)
    {
        selected = null;
        if (operation != LoaderOperation.Deploy
            || (mode ?? LoaderConnectionSettings.ParseMode(cfg.LoaderConnectionMode())) != PlcConnectionMode.Ethernet)
            return true;
        selected = ask(cfg.LastLoaderEthernetProfile());
        if (selected is null) return false;
        selected = selected.Normalize();
        cfg.UseLoaderEthernetProfile(selected);
        return true;
    }
}
