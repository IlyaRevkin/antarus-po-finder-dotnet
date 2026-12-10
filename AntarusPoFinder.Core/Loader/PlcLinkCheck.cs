using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace AntarusPoFinder.Core.Loader;

/// <summary>Итог проверки связи с ПЛК. <paramref name="Reachable"/>=false — это НЕ повод отменять
/// заливку самой программой: наладчик может знать лучше (адрес временный, ПЛК ещё грузится).</summary>
public sealed record PlcLinkResult(bool Reachable, string Message, long ElapsedMs)
{
    /// <summary>Локальный адрес состоявшегося TCP-соединения, а не сохранённый выбор Loader.</summary>
    public string LocalAddress { get; init; } = "";
}

/// <summary>Есть ли связь с контроллером ДО того, как запускать заливку. Смысл ровно один: не ждать
/// минуту ради «CONNECTION_FAILED» из-за невоткнутого шнурка или чужого адреса — это самая частая и
/// самая обидная потеря времени в поле.
///
/// Проверяем TCP-портом SSH (22): именно по SSH Loader и работает с ПЛК после подключения
/// (docs/loader/LOADER_AUTOMATION_ARCHITECTURE.md, PlcConnectionResolver), поэтому открытый порт —
/// куда более точный признак, чем ICMP-ping, который в цеховых сетях режут пачками. Если 22-й
/// закрыт, но ping проходит — сообщаем и это: «адрес отвечает, но SSH закрыт» — другая проблема и
/// другое лечение.</summary>
public static class PlcLinkCheck
{
    public const int SshPort = 22;

    public static Task<PlcLinkResult> CheckAsync(string? ip, int timeoutMs, CancellationToken ct = default) =>
        CheckAsync(ip, timeoutMs, ct, TryTcpAsync, TryPingAsync);

    internal static async Task<PlcLinkResult> CheckAsync(string? ip, int timeoutMs, CancellationToken ct,
        Func<string, int, int, CancellationToken, Task<(bool Connected, string LocalAddress)>> tryTcp,
        Func<string, int, CancellationToken, Task<bool>> tryPing)
    {
        if (string.IsNullOrWhiteSpace(ip))
            return new PlcLinkResult(false, "Адрес ПЛК не задан.", 0);

        var host = ip.Trim();
        var started = Environment.TickCount64;

        var tcp = await tryTcp(host, SshPort, timeoutMs, ct);
        var elapsed = Environment.TickCount64 - started;
        if (tcp.Connected) return new PlcLinkResult(true, $"Связь есть: {host}, порт {SshPort} отвечает.", elapsed)
        {
            LocalAddress = tcp.LocalAddress,
        };

        var pinged = await tryPing(host, timeoutMs, ct);
        elapsed = Environment.TickCount64 - started;
        return pinged
            ? new PlcLinkResult(false, $"{host} отвечает на ping, но порт {SshPort} (SSH) закрыт — " +
                "ПЛК ещё загружается либо по этому адресу другое устройство.", elapsed)
            : new PlcLinkResult(false, $"{host} не отвечает — проверьте кабель, адрес и выбранный сетевой адаптер.", elapsed);
    }

    private static async Task<(bool Connected, string LocalAddress)> TryTcpAsync(string host, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(timeoutMs);
            await client.ConnectAsync(host, port, timeout.Token);
            return (client.Connected, (client.Client.LocalEndPoint as IPEndPoint)?.Address.ToString() ?? "");
        }
        catch (Exception)
        {
            // Недоступный хост, отказ в соединении, отмена по таймауту — для нас всё это одно и то
            // же «связи нет»; разбирать причины тут нечего, следующим шагом идёт ping.
            return (false, "");
        }
    }

    private static async Task<bool> TryPingAsync(string host, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(host, timeoutMs);
            return reply.Status == IPStatus.Success;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Не loopback и не туннели. Отключённые интерфейсы тоже показываем: кабель могут
    /// воткнуть уже после выбора. Ошибка чтения одного переходника не скрывает остальные.</summary>
    public static IReadOnlyList<PlcNetworkAdapterInfo> AdapterDetails()
    {
        try
        {
            var result = new List<PlcNetworkAdapterInfo>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                            && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel))
            {
                try
                {
                    var address = PreferredAddress(nic.GetIPProperties().UnicastAddresses
                        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                        .Select(a => (a.Address.ToString(), OperatingSystem.IsWindows() && a.PrefixOrigin == PrefixOrigin.Dhcp)));
                    result.Add(new(nic.Id, nic.Name, address, nic.OperationalStatus == OperationalStatus.Up));
                }
                catch (NetworkInformationException) { /* Переходник могли вынуть во время перечисления. */ }
            }
            return result.OrderByDescending(n => n.IsUp)
                .ThenBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (Exception)
        {
            return Array.Empty<PlcNetworkAdapterInfo>();
        }
    }

    public static IReadOnlyList<string> Adapters() => AdapterDetails().Select(a => a.Name).ToList();

    // Провайдер Loader на Windows исключает DHCP-адреса, если у интерфейса есть статический.
    // Та же очередность нужна здесь, иначе ключ с первым адресом ОС может не найтись у Loader.
    internal static string PreferredAddress(IEnumerable<(string Address, bool IsDhcp)> addresses) =>
        addresses.OrderBy(a => a.IsDhcp).Select(a => a.Address).FirstOrDefault() ?? "";

    /// <summary>Адрес, на который сейчас настроен этот адаптер, — подсказка в настройках: увидев
    /// «192.168.1.5», наладчик сразу понимает, тот ли переходник выбран. Пусто — адреса нет.</summary>
    public static string AdapterAddress(string selection) =>
        PlcNetworkAdapterInfo.Find(AdapterDetails(), selection)?.Address ?? "";
}
