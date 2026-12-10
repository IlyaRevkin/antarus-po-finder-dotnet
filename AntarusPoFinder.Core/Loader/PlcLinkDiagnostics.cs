using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Core.Loader;

/// <summary>Единый снимок настроек ручной проверки: карточка не хранит устаревшие IP и таймаут.</summary>
public sealed record PlcLinkCheckRequest(string Address, int TimeoutMs, string Adapter)
{
    public static PlcLinkCheckRequest FromConfig(ConfigService config) =>
        new(config.LoaderPlcIp().Trim(), config.LoaderLinkTimeoutMs(), config.LoaderNetworkAdapter());
}

/// <summary>Общий запуск и текст результата для настроек и карточки поиска.</summary>
public static class PlcLinkDiagnostics
{
    public static Task<string> CheckAsync(ConfigService config, LongOperationRegistry operations) =>
        CheckAsync(PlcLinkCheckRequest.FromConfig(config), operations,
            (address, timeout) => PlcLinkCheck.CheckAsync(address, timeout), DescribeAdapter);

    internal static async Task<string> CheckAsync(PlcLinkCheckRequest request,
        LongOperationRegistry operations, Func<string, int, Task<PlcLinkResult>> check,
        Func<string, string, string> describeAdapter)
    {
        if (!operations.TryBegin(LongOperationKind.PlcLinkCheck, LongOperationSubject.None,
                "Проверка связи с ПЛК", out var lease, out var refusal))
            return refusal;

        using (lease)
        {
            // Перечисление интерфейсов и синхронная часть сетевых API тоже могут задержаться.
            // Весь сетевой этап уходит с потока интерфейса, а право держится до его окончания.
            return await Task.Run(async () =>
            {
                var elapsed = Stopwatch.StartNew();
                try
                {
                    var result = await check(request.Address, request.TimeoutMs).ConfigureAwait(false);
                    string adapter;
                    try { adapter = describeAdapter(request.Address, result.LocalAddress); }
                    catch (Exception) { adapter = "не определён"; }
                    var selection = DescribeSelection(request.Adapter, PlcLinkCheck.AdapterDetails());
                    return $"{(result.Reachable ? "Удалось" : "Не удалось")}. Адрес: {DisplayAddress(request.Address)}. " +
                        $"{result.Message} ({result.ElapsedMs} мс)\n" +
                        $"Адаптер{(result.LocalAddress.Length == 0 ? " (маршрут ОС)" : "")}: {adapter}. " +
                        $"Выбор Loader: {selection}. TCP-проверка использует маршрутизацию ОС. " +
                        "Проверяется TCP/SSH, подключение Loader по USB не проверяется." +
                        (request.Address.Length == 0 ? "\nЗадайте адрес ПЛК: Настройки → Лоадер." :
                            result.Reachable ? "" : "\nПроверьте питание ПЛК, кабель, IP и подсеть адаптера, " +
                            "маршрут ОС, доступ к порту 22 (SSH) и правила брандмауэра. " +
                            "Адрес и адаптер: Настройки → Лоадер.");
                }
                catch (Exception ex)
                {
                    return $"Не удалось. Адрес: {DisplayAddress(request.Address)}. Адаптер: не определён. " +
                        $"Ошибка проверки: {ex.Message} ({elapsed.ElapsedMilliseconds} мс). " +
                        "Проверьте адрес ПЛК и сетевые настройки компьютера, затем повторите проверку.";
                }
            }).ConfigureAwait(false);
        }
    }

    private static string DisplayAddress(string address) => address.Length == 0 ? "не задан" : address;

    internal static string DescribeSelection(string selection, IReadOnlyList<PlcNetworkAdapterInfo> adapters) =>
        string.IsNullOrWhiteSpace(selection) ? "как в Loader" :
        PlcNetworkAdapterInfo.Find(adapters, selection)?.ToString() ?? $"сохранённый адаптер недоступен ({selection})";

    /// <summary>При успехе берём адрес TCP-сокета. При отказе показываем только маршрут ОС;
    /// UDP Connect выбирает маршрут локально и ничего не отправляет в контроллер.</summary>
    internal static string DescribeAdapter(string address, string localAddress)
    {
        if (localAddress.Length == 0)
        {
            // Для имени без состоявшегося TCP-соединения не угадываем, какой из DNS-адресов выбран.
            if (!IPAddress.TryParse(address, out var remote)) return "не определён";
            using var route = new Socket(remote.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            route.Connect(new IPEndPoint(remote, PlcLinkCheck.SshPort));
            localAddress = (route.LocalEndPoint as IPEndPoint)?.Address.ToString() ?? "";
        }

        // Dual-stack TCP-сокет может вернуть IPv4 в форме ::ffff:192.168.1.1.
        if (IPAddress.TryParse(localAddress, out var local) && local.IsIPv4MappedToIPv6)
            localAddress = local.MapToIPv4().ToString();

        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (adapter.GetIPProperties().UnicastAddresses.Any(a => a.Address.ToString() == localAddress))
                    return $"{adapter.Name} ({localAddress})";
            }
            catch (NetworkInformationException) { /* Адаптер могли отключить во время проверки. */ }
        }
        return localAddress.Length > 0 ? $"не определён, локальный IP {localAddress}" : "не определён";
    }
}
