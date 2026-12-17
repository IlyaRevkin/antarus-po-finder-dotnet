using System.IO;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Windows.Threading;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Hosting;

namespace AntarusPoFinder.App.Services;

// Запрос может закончиться уже после перезапуска слушателя. У каждой сессии свои пути,
// индекс схем и токен, чтобы старый запрос не получил ссылку с новым секретом.
internal sealed class FinderMobileSession : IDisposable
{
    private readonly AppServices _services;
    private readonly ServerSettings _settings;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly MobileSchematicSearch _schematics = new();
    public MobileAccessServer Server { get; }
    public DateTime Started { get; }

    public FinderMobileSession(AppServices services, ServerSettings settings, MobileSecuritySettings security,
        IPAddress? bind = null, string? display = null)
    {
        _services = services;
        _settings = settings;
        try
        {
            var auth = security.IsEmpty ? null : CreateAuthentication(security.Address, security.Thumbprint);
            // HTTPS проверяет IP сертификата и Origin. Молча менять адрес или переходить на HTTP нельзя.
            if (auth != null && bind != null &&
                ((!bind.Equals(IPAddress.Any) && !bind.Equals(IPAddress.Parse(auth.Address))) ||
                (!string.IsNullOrWhiteSpace(settings.DisplayAddress) && settings.DisplayAddress != auth.Address)))
                throw new ArgumentException($"Для настроенного HTTPS используйте IPv4 сертификата {auth.Address}.");
            Server = new MobileAccessServer(settings.Port, settings.Token, Render, IoMap, SubmitBug,
                auth, SubmitAuthenticatedBug, OpenSchematic, bind, display);
            Started = DateTime.Now;
        }
        catch
        {
            _schematics.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        Server.Dispose();
        _schematics.Dispose();
    }

    private string SchematicsRoot() => string.IsNullOrWhiteSpace(_settings.SchematicsRoot)
        ? _services.Cfg.SecondDiskPath() : _settings.SchematicsRoot;

    private string MapPath(string path)
    {
        if (string.IsNullOrWhiteSpace(_settings.FirmwareRoot) || string.IsNullOrWhiteSpace(path)) return path;
        var source = _services.Cfg.RootPath();
        if (string.IsNullOrWhiteSpace(source)) return path;
        var prefix = source.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(_settings.FirmwareRoot, path[prefix.Length..]) : path;
    }

    private MobileAccessAuthentication CreateAuthentication(string address, string thumbprint)
    {
        var fingerprint = new string(thumbprint.Where(Uri.IsHexDigit).ToArray());
        if (fingerprint.Length == 0) throw new ArgumentException("Администратор должен указать HTTPS-сертификат и адрес компьютера.");
        if (!System.Net.IPAddress.TryParse(address, out var ip) || !System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Any(x => x.Address.Equals(ip)))
            throw new ArgumentException("Указанный IP-адрес не принадлежит этому компьютеру.");
        foreach (var location in new[] { StoreLocation.LocalMachine, StoreLocation.CurrentUser })
        {
            using var store = new X509Store(StoreName.My, location);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var matches = store.Certificates.Find(X509FindType.FindByThumbprint, fingerprint, validOnly: false);
            foreach (var certificate in matches)
                if (certificate.HasPrivateKey)
                    return new MobileAccessAuthentication(new X509Certificate2(certificate), address, _services.Cfg.Get("ad_domain"),
                        (domain, user, password) => WindowsGroupAuth.ValidateAdCredentials(domain, user, password, out _));
        }
        throw new ArgumentException("Сертификат с закрытым ключом не найден в хранилище Windows.");
    }

    /// <summary>Мост между потоком сервера и базой. Исключение здесь нельзя выпускать наружу: оно
    /// ушло бы в поток сокета, где его никто не ловит, и уронило бы приложение целиком из-за одного
    /// кривого запроса с телефона.</summary>
    private MobileSite.Page Render(string path, string query)
    {
        try
        {
            MobileSite.SchematicResult? result = null;
            if (path.Trim('/') == "s")
            {
                var (root, extensions) = _dispatcher.Invoke(() => (SchematicsRoot(), _services.Db.GetAllowedExtensionsSchematic()));
                var term = MobileSite.ParseQuery(query).GetValueOrDefault("q", "");
                result = _schematics.Search(root, extensions, term);
            }
            return _dispatcher.Invoke(() => MobileSite.Render(_services.Db, path, query, "/" + _settings.Token, IoMap, schematics: result));
        }
        catch (System.Exception ex)
        {
            return new MobileSite.Page(500,
                $"<!doctype html><meta charset=\"utf-8\"><p>Ошибка: {MobileSite.Esc(ex.Message)}</p>");
        }
    }

    private (FileStream Stream, string FileName)? OpenSchematic(string id)
    {
        try { return _schematics.Open(_dispatcher.Invoke(() => SchematicsRoot()), id); }
        catch (Exception) { return null; }
    }

    /// <summary>Карта ВВ версии — для страницы и для выдачи самого файла.
    ///
    /// Через Dispatcher по той же причине, что и отрисовка: поиск файла начинается с чтения записи
    /// версии, то есть с того самого единственного соединения SQLite. Сам поход на диск при этом
    /// происходит уже в потоке интерфейса — карта лежит на сетевой шаре, и при отвалившейся сети
    /// это секунды ожидания. Терпимо ровно потому, что запросов с телефона единицы и приходят они
    /// по одному; альтернатива (второе соединение к базе) стоит дороже, чем лечит.</summary>
    private IoMapDoc? IoMap(int fwVersionId)
    {
        try { return _dispatcher.Invoke(() => IoMapDocs.FileFor(_services.Db, fwVersionId, MapPath) is { } path ? IoMapDocs.Read(path) : null); }
        catch (System.Exception) { return null; }
    }

    /// <summary>Приём жалобы на прошивку с телефона — единственное, что отсюда пишется в базу.
    ///
    /// <b>Тикет заводится ТЕМ ЖЕ вызовом, что и жучок на карточке в программе</b>
    /// (<see cref="TicketSyncService.CreateTicket(AppServices,string,string,string,string,string)"/>):
    /// автор, роль, строка в базе, событие в исходящей очереди на сетевой диск и запись в
    /// автовыгрузку — всё это уже внутри него. Соберись тикет здесь руками, он остался бы виден
    /// только на этой машине и не доехал бы ни до коллег, ни до того, кто правит прошивки.
    ///
    /// <b>Разбор тела — в Core</b> (MobileSite.SubmitBug): тип тикета там прошит константой, и
    /// подменить его запросом нечем. Сюда возвращается уже проверенная заготовка.
    ///
    /// Через Dispatcher — по той же причине, что отрисовка: соединение SQLite одно.</summary>
    private (MobileSite.Page Page, bool Created) SubmitBug(string body) => SubmitBug(body, _services.CurrentUserName);

    private (MobileSite.Page Page, bool Created) SubmitAuthenticatedBug(string body, string user) =>
        SubmitBug(body, $"(доменная учётная запись {user}; оформлено через Finder пользователя {_services.CurrentUserName})");

    private (MobileSite.Page Page, bool Created) SubmitBug(string body, string who)
    {
        var created = false;
        try
        {
            var page = _dispatcher.Invoke(() => MobileSite.SubmitBug(
                _services.Db, body, "/" + _settings.Token, who,
                draft =>
                {
                    try
                    {
                        TicketSyncService.CreateTicket(_services, TicketType.FwBug, draft.Text,
                            draft.Severity, draft.FwSyncId, draft.FwLabel);
                        created = true;
                        return true;
                    }
                    catch (System.Exception)
                    {
                        // Отказ базы или диска не должен выглядеть на телефоне как «отправлено»:
                        // человек у шкафа решил бы, что жалоба уехала, и больше к ней не вернулся.
                        return false;
                    }
                }));
            return (page, created);
        }
        catch (System.Exception ex)
        {
            return (new MobileSite.Page(500, MobileSite.Message("Баг прошивки",
                "Не удалось принять жалобу: " + ex.Message)), false);
        }
    }
}
