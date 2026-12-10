using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

namespace AntarusPoFinder.Core.Services;

public sealed record BridgeProbeResult(bool Ok, long ElapsedMilliseconds, string Message);

/// <summary>Подмена соединения позволяет проверять ошибки и таймаут без настоящей сети.</summary>
public interface IBridgeConnection
{
    Task ConnectAsync(BridgeEndpoint endpoint, CancellationToken cancellationToken);
}

public sealed class TcpBridgeConnection : IBridgeConnection
{
    public async Task ConnectAsync(BridgeEndpoint endpoint, CancellationToken cancellationToken)
    {
        using var tcp = new TcpClient();
        // Закрытие сокета прерывает и незавершённое соединение, и TLS при отмене.
        using var registration = cancellationToken.Register(tcp.Dispose);
        await tcp.ConnectAsync(endpoint.Host, endpoint.Port, cancellationToken).ConfigureAwait(false);
        if (!endpoint.UseTls) return;
        using var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = endpoint.Host,
            // Проверку доверия и имени сертификата оставляем платформе: недоверенный сервер
            // нельзя объявлять доступным по защищённому соединению.
        }, cancellationToken).ConfigureAwait(false);
    }
}

public sealed class BridgeConnectionProbe(IBridgeConnection? connection = null, TimeSpan? timeout = null)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);
    private readonly IBridgeConnection _connection = connection ?? new TcpBridgeConnection();
    private readonly TimeSpan _timeout = timeout ?? DefaultTimeout;

    public async Task<BridgeProbeResult> CheckAsync(BridgeSettings settings, CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        BridgeProbeResult Result(bool ok, string message) => new(ok, watch.ElapsedMilliseconds, message);
        BridgeEndpoint endpoint;
        try { endpoint = settings.Endpoint(); }
        catch (ArgumentException ex) { return Result(false, ex.Message); }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        try
        {
            // WaitAsync ограничивает ожидание даже подмены, которая игнорирует CancellationToken.
            await _connection.ConnectAsync(endpoint, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            return Result(true, endpoint.UseTls
                ? "Сервер отвечает, TLS-соединение установлено. Проверка входа и обмена данными пока не реализована."
                : "Сервер отвечает, TCP-соединение установлено. Проверка входа и обмена данными пока не реализована.");
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            return Result(false, cancellationToken.IsCancellationRequested ? "Проверка отменена."
                : $"Сервер не ответил за {_timeout.TotalSeconds:0.##} с. Проверьте адрес, порт и брандмауэр.");
        }
        catch (SocketException ex)
        {
            return Result(false, ex.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.NoData => "Имя сервера не найдено. Проверьте адрес и DNS.",
                SocketError.ConnectionRefused => "Сервер отклонил соединение. Проверьте порт и запуск службы.",
                SocketError.NetworkUnreachable or SocketError.HostUnreachable => "Сервер недоступен. Проверьте подключение к сети и маршрутизацию.",
                SocketError.TimedOut => "Сервер не отвечает. Проверьте адрес, порт и брандмауэр.",
                _ => "Не удалось установить сетевое соединение. Проверьте адрес, порт и доступ к сети.",
            });
        }
        catch (AuthenticationException)
        {
            return Result(false, "Не удалось установить TLS-соединение. Проверьте сертификат сервера, его имя и поддержку TLS.");
        }
        catch (Exception)
        {
            // Тексты сторонних исключений могут содержать адрес с секретом; в UI и журнал их не передаём.
            return Result(false, "Не удалось проверить соединение. Проверьте настройки службы и доступ к сети.");
        }
    }
}
