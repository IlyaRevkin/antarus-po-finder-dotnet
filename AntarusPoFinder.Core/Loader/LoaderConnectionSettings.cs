using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AntarusPoFinder.Core.Loader;

/// <summary>Как наладчик подключён к ПЛК прямо сейчас.</summary>
public enum PlcConnectionMode
{
    /// <summary>Выбор не сделан — что настроено в самом Segnetics Loader, то и остаётся. Это
    /// поведение по умолчанию: пока наладчик не выбрал режим у нас, мы в чужие настройки не лезем.</summary>
    Unspecified,
    Usb,
    Ethernet,
}

/// <summary>Сходятся ли выбор в программе и настройки самого Segnetics Loader.</summary>
public enum LoaderConnectionAgreement
{
    /// <summary>Loader настроен ровно так, как выбрано у нас.</summary>
    Agreed,

    /// <summary>Loader настроен ИНАЧЕ: выбор до него не доехал, и заливка пойдёт по настройкам Loader.</summary>
    Conflict,

    /// <summary>Настройки Loader прочитать не удалось — сказать, сходятся они или нет, нельзя.</summary>
    Unknown,
}

/// <summary>ОДИН ОТВЕТ НА ВОПРОС «ЧЕРЕЗ ЧТО МЫ СЕЙЧАС ГРУЗИМ».
///
/// <b>Откуда взялось.</b> Тикет наладчика от 19.11.2026: «Статуст подключение противоречит тексту
/// причины, что делает некоторые догадки о том, что переключатель "через что загружаем" выполняет
/// декоративную функцию». И он был прав дважды:
/// <list type="bullet">
/// <item>в карточке стоял USB, а окно подготовки ПЛК в ту же секунду писало «Loader сейчас настроен
///       на Ethernet» — потому что выбор переносился в настройки Loader ПОЗЖЕ, уже внутри заливки,
///       а вопрос про подготовку задавался раньше и читал ещё старый файл;</item>
/// <item>если в settings.json Loader'а не нашлось знакомого поля, выбор не переносился вообще
///       никогда, и переключатель действительно оставался украшением — молча.</item>
/// </list>
///
/// Поэтому ответ считается ОДНИМ местом и из ДВУХ источников сразу: что выбрал человек
/// (<paramref name="Chosen"/>, настройка loader_connection_mode) и что реально стоит в настройках
/// Loader (<paramref name="InLoader"/>, <see cref="LoaderConnectionSettings.ReadMode"/>). Любой
/// текст на экране берётся отсюда, а не собирается на месте — два места дали бы два ответа, с чего
/// всё и началось.
///
/// <b>Решающий голос у Loader.</b> Заливку выполняет он и читает свои собственные настройки
/// (docs/loader/LOADER_AUTOMATION_API.md), поэтому <see cref="Effective"/> — это то, что стоит у
/// НЕГО; наш выбор становится действительностью только после успешного переноса.</summary>
/// <param name="TransferProblem">Почему выбор НЕ удалось перенести в settings.json самого Loader —
/// или null, если переносить было нечего либо перенос удался. Отдельно от
/// <paramref name="Agreement"/>, потому что это разные беды: «не прочитали чужой файл» и «прочитали,
/// но своего поля там нет, и выбор физически никуда не уехал». Второе и привело к повторной жалобе
/// 24.11.2026: в карточке стоял Ethernet, Loader грузил по USB, а программа уверенно писала про USB
/// так, будто это и был выбор человека.</param>
public sealed record LoaderConnectionState(
    PlcConnectionMode Chosen,
    PlcConnectionMode InLoader,
    LoaderConnectionAgreement Agreement,
    string? TransferProblem = null)
{
    /// <summary>Как ПЛК будет заливаться на самом деле. Если настройки Loader прочитаны — по ним;
    /// иначе остаётся наш выбор, но тогда <see cref="Agreement"/> честно говорит «неизвестно».</summary>
    public PlcConnectionMode Effective =>
        InLoader != PlcConnectionMode.Unspecified ? InLoader : Chosen;

    /// <summary>Выбор человека подтверждённо действует. «Как в Loader» — тоже да: там выбора и не
    /// делали, спорить не с чем.</summary>
    public bool Honored => Agreement == LoaderConnectionAgreement.Agreed && TransferProblem is null;

    /// <summary>Противоречие словами — или null, если его нет. Это же текст предупреждения.</summary>
    public string? Conflict => Agreement != LoaderConnectionAgreement.Conflict
        ? null
        : $"В программе выбрано подключение {LoaderConnectionSettings.ModeCaption(Chosen)}, а сам "
          + $"Segnetics Loader настроен на {LoaderConnectionSettings.ModeCaption(InLoader)} — заливка "
          + $"пойдёт по {LoaderConnectionSettings.ModeCaption(InLoader)}. Перенести выбор в его "
          + "настройки не удалось: выберите режим один раз в самом Loader.";

    /// <summary>ЧЕСТНЫЙ ТЕКСТ ПРО «ВЫБОР НИКУДА НЕ УЕХАЛ» — или null, если уехал.
    ///
    /// Случай 24.11.2026, машина NALADKA1: в карточке выбран Ethernet, в settings.json Loader
    /// знакомого поля нет, запись не состоялась, Loader пошёл по своему USB и вернул «адаптер не
    /// найден». Программа при этом показывала два разных ответа — «выбрано Ethernet» и «Loader
    /// настроен на USB», — и ни один не говорил главного: выбор не действует, и нажимать «повторить»
    /// бессмысленно, пока режим не переключён в самом Loader.</summary>
    public string? Trouble => Conflict ?? (TransferProblem is null or "" ? null
        : $"В программе выбрано {LoaderConnectionSettings.ModeCaption(Chosen)}, но "
          + $"перенести выбор в настройки самого Segnetics Loader не удалось: {TransferProblem} "
          + "Заливка пойдёт по тому, что настроено в самом Loader.");

    /// <summary>Строка состояния — ровно одна и непротиворечивая. Её и показываем всюду, где
    /// раньше писали «Подключение: USB», не сверяясь с действительностью.</summary>
    public string Summary => TransferProblem is { Length: > 0 } && Agreement != LoaderConnectionAgreement.Conflict
        ? Trouble!
        : Agreement switch
    {
        LoaderConnectionAgreement.Conflict => Conflict!,
        LoaderConnectionAgreement.Agreed when Chosen == PlcConnectionMode.Unspecified =>
            $"Подключение: как настроено в самом Loader — сейчас {LoaderConnectionSettings.ModeCaption(InLoader)}.",
        LoaderConnectionAgreement.Agreed =>
            $"Подключение: {LoaderConnectionSettings.ModeCaption(Chosen)} — так же настроен и сам Loader.",
        _ when Chosen == PlcConnectionMode.Unspecified =>
            "Подключение: как настроено в самом Loader. Прочитать его настройки не удалось, поэтому "
            + "какое именно — программа не знает.",
        _ =>
            $"Подключение: выбрано {LoaderConnectionSettings.ModeCaption(Chosen)}. Прочитать настройки "
            + "самого Loader не удалось — если в нём стоит другое, заливка пойдёт по нему.",
    };
}

/// <summary>Что получилось из попытки перенести выбор в настройки Loader.</summary>
/// <param name="Applied">Хоть что-то реально записано.</param>
/// <param name="ChangedKeys">Какие именно поля настроек Loader изменены — для лога окна загрузки.</param>
/// <param name="Message">Человекочитаемое объяснение, если применить не удалось (или null).</param>
public sealed record LoaderConnectionApplyResult(bool Applied, IReadOnlyList<string> ChangedKeys, string? Message)
{
    public LoaderSettingsSnapshot? SettingsBefore { get; init; }
    public LoaderSettingsSnapshot? SettingsAfter { get; init; }

    public static LoaderConnectionApplyResult Skipped(string? message = null) =>
        new(false, Array.Empty<string>(), message);
}

/// <summary>Перенос выбора «USB / Ethernet + адрес + сетевой адаптер» в настройки Segnetics Loader.
///
/// ПОЧЕМУ ТАК, А НЕ ПАРАМЕТРОМ ЗАПРОСА: Automation-процесс параметры подключения в запросе не
/// принимает вообще — «Параметры подключения, учётные данные и путь к прошивке не входят в запрос.
/// Automation читает их из настроек Loader: %LOCALAPPDATA%\SegneticsLoader\settings.json»
/// (docs/loader/LOADER_AUTOMATION_API.md). Значит единственный способ дать наладчику выбирать
/// подключение из карточки — записать выбор в этот файл перед запуском операции.
///
/// ГЛАВНОЕ ПРАВИЛО: файл ЧУЖОЙ, его схема нами не документирована и может меняться от версии к
/// версии Loader. Поэтому мы **никогда не придумываем структуру**: правим только те поля, которые в
/// файле УЖЕ есть (имя ищется без учёта регистра среди известных синонимов, на любой глубине), и
/// только если тип значения подходит. У поставляемого Loader 2.8.9 проверена также реальная схема:
/// корневые UseUsbConnection (bool), PlcHost и SelectedNetworkAdapterKey (ID|текущий IPv4 интерфейса).
/// UseEthernetDhcp сохраняем: переключение USB/Ethernet не означает смены DHCP на статический адрес.
/// Нет файла или нет подходящего поля — ничего не пишем и честно
/// говорим об этом наладчику: «выберите режим один раз в самом Loader». Так мы физически не можем
/// сломать его настройки, даже если схема окажется другой.
///
/// Перед первой правкой рядом кладётся резервная копия <c>settings.json.antarus-backup</c>.</summary>
public static class LoaderConnectionSettings
{
    /// <summary>Точные синонимы; регистр и разделители слов несущественны. Никакого поиска
    /// по вхождению «connection»: connectionPassword и connectionTimeout — другие поля.</summary>
    private static readonly string[] ModeKeys =
    {
        "connectionMode", "connection_mode", "mode", "plcConnectionMode", "connectionType",
        "connection", "connectionKind", "connectionMethod", "connect", "connectionName",
        "linkMode", "link", "transport", "plcConnection", "plcLink", "interfaceMode",
        "connectMode", "connectType", "plcConnectionType", "plcConnectionKind", "plcConnectionMethod",
        "controllerConnectionMode", "controllerConnectionType", "networkConnectionMode", "networkConnectionType",
        "selectedConnectionMode", "selectedConnectionType", "transportMode", "transportType",
        "communicationMode", "communicationType", "interfaceType", "linkType", "linkKind",
    };

    internal static string NormalizeName(string name) =>
        new(name.Where(c => c is not ('_' or '-' or ' ')).Select(char.ToLowerInvariant).ToArray());

    private static bool IsConnectionSection(string name) => NormalizeName(name) is
        "connection" or "plcconnection" or "controllerconnection" or "networkconnection"
        or "transport" or "communication" or "plclink" or "link";

    internal static bool IsModeField(JsonObject parent, string key)
    {
        if (IsUsbModeField(parent, key))
            return parent[key] is JsonValue flag && flag.TryGetValue<bool>(out _);
        // Не ищем настройки подключения внутри учётных данных.
        for (JsonNode? node = parent; node?.Parent is not null; node = node.Parent)
            if (node.Parent is JsonArray) return false; // профили в списке не означают активный режим
            else if (node.Parent is JsonObject container)
            {
                var section = container.First(p => ReferenceEquals(p.Value, node)).Key;
                if (LoaderSettingsSnapshot.IsSensitiveName(section)) return false;
            }
        var name = NormalizeName(key);
        if (name is "type" or "kind" or "method" or "mode")
        {
            if (parent.Parent is null) return name == "mode"; // старый плоский формат
            if (parent.Parent is not JsonObject container) return false;
            return IsConnectionSection(container.First(p => ReferenceEquals(p.Value, parent)).Key);
        }
        return ModeKeys.Any(n => NormalizeName(n) == name);
    }

    internal static bool IsUsbModeField(JsonObject parent, string key) =>
        parent.Parent is null && string.Equals(key, "UseUsbConnection", StringComparison.OrdinalIgnoreCase);

    internal static bool CanWriteEmptyMode(string key) => NormalizeName(key) is not
        ("mode" or "type" or "kind" or "method" or "connection" or "connect" or "connectionname"
        or "link" or "transport" or "plcconnection" or "plclink");

    private static readonly string[] IpKeys =
        { "ipAddress", "ip", "host", "address", "plcIp", "plcAddress", "targetIp", "PlcHost" };

    private static readonly string[] AdapterKeys =
        { "networkAdapter", "adapter", "networkInterface", "interface", "nic", "adapterName" };

    public static string DefaultSettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SegneticsLoader", "settings.json");

    /// <summary>Известные значения enum и их написания с разделителями. Произвольные строки,
    /// содержащие usb/dhcp (пути, имена адаптеров, пароли), режимом не считаются.</summary>
    public static PlcConnectionMode ParseMode(string? raw)
    {
        var value = NormalizeName(raw?.Trim() ?? "").Replace("/", "");
        return value switch
        {
            "usb" or "rndis" or "usbrndis" or "usbethernet" or "usbrndisethernet" => PlcConnectionMode.Usb,
            "ethernet" or "ethernetdhcp" or "ethernetstatic" or "dhcp" or "eth" or "lan" or "tcp" or "tcpip"
                => PlcConnectionMode.Ethernet,
            _ => PlcConnectionMode.Unspecified,
        };
    }

    /// <summary>Пустые значения допускаются только у явных имён режима. Общее поле connection
    /// может хранить адрес, а link — ссылку: без узнаваемого значения такие поля не трогаем.</summary>
    private static bool LooksLikeMode(string key, string? raw) =>
        (CanWriteEmptyMode(key) && string.IsNullOrWhiteSpace(raw)) || ParseMode(raw) != PlcConnectionMode.Unspecified;

    public static string ModeToConfig(PlcConnectionMode mode) => mode switch
    {
        PlcConnectionMode.Usb => "usb",
        PlcConnectionMode.Ethernet => "ethernet",
        _ => "",
    };

    public static string ModeCaption(PlcConnectionMode mode) => mode switch
    {
        PlcConnectionMode.Usb => "USB",
        PlcConnectionMode.Ethernet => "Ethernet",
        _ => "Как в Loader",
    };

    /// <summary>Свести выбор человека и настройки Loader в одно состояние. Чистая функция — чтобы
    /// проверялась тестами без чужого файла на диске; читающая обёртка рядом
    /// (<see cref="StateFor"/>).</summary>
    public static LoaderConnectionState Describe(PlcConnectionMode chosen, PlcConnectionMode inLoader)
    {
        var agreement = inLoader == PlcConnectionMode.Unspecified
            // Настройки Loader не прочитались. Для «как в Loader» это тоже «неизвестно», а не
            // «согласны»: сказать, через что пойдёт заливка, мы по-прежнему не можем.
            ? LoaderConnectionAgreement.Unknown
            : chosen == PlcConnectionMode.Unspecified || chosen == inLoader
                ? LoaderConnectionAgreement.Agreed
                : LoaderConnectionAgreement.Conflict;
        return new LoaderConnectionState(chosen, inLoader, agreement);
    }

    /// <summary>То же, но настройки Loader читаются с диска прямо сейчас. Звать ПОСЛЕ
    /// <see cref="Apply"/>: до переноса файл отвечает за прошлую заливку, и именно на этом
    /// расхождении выросла жалоба про «декоративный переключатель».</summary>
    public static LoaderConnectionState StateFor(PlcConnectionMode chosen, string? settingsPath = null) =>
        Describe(chosen, ReadMode(settingsPath));

    /// <summary>Перенести выбор в настройки Loader и сразу сказать, что из этого вышло: состояние
    /// считается ПО ФАКТУ, перечитыванием файла, а не по тому, что мы собирались записать.
    ///
    /// Одна точка входа на всех: окно загрузки, страница настроек и карточка версии обязаны
    /// говорить одно и то же, иначе переключатель снова начнёт жить своей жизнью.</summary>
    public static (LoaderConnectionApplyResult Apply, LoaderConnectionState State) ApplyAndDescribe(
        PlcConnectionMode mode, string? ip, string? adapter, string? settingsPath = null,
        IReadOnlyList<PlcNetworkAdapterInfo>? availableAdapters = null,
        EthernetConnectionProfile? ethernetProfile = null)
    {
        var applied = Apply(mode, ip, adapter, settingsPath, availableAdapters, ethernetProfile);
        var (inLoader, snapshot) = ReadModeAndSnapshot(settingsPath);
        applied = applied with { SettingsAfter = snapshot };
        var state = Describe(mode, inLoader);

        // Неудачу переноса НЕЛЬЗЯ терять по дороге: именно она и есть причина, по которой заливка
        // сейчас пойдёт не тем способом, который человек выбрал. Раньше сообщение уходило только
        // строкой в журнал, а состояние об этом не знало — и все экраны продолжали говорить
        // «выбрано Ethernet», как будто выбор действует.
        if (!applied.Applied
            && applied.Message is { Length: > 0 } problem)
            state = state with { TransferProblem = problem };
        else if (mode != PlcConnectionMode.Unspecified && state.Agreement != LoaderConnectionAgreement.Agreed)
            state = state with { TransferProblem = "Не удалось подтвердить выбранный режим повторным чтением settings.json." };

        return (applied, state);
    }

    /// <summary>Записывает выбор в настройки Loader. Ничего не бросает: любая неудача — это
    /// Applied=false с объяснением, потому что из-за настроек подключения нельзя рушить заливку.
    /// <paramref name="availableAdapters"/> — снимок для воспроизводимой проверки без сети;
    /// при обычной работе читается текущий список интерфейсов ОС.</summary>
    public static LoaderConnectionApplyResult Apply(PlcConnectionMode mode, string? ip, string? adapter,
        string? settingsPath = null, IReadOnlyList<PlcNetworkAdapterInfo>? availableAdapters = null,
        EthernetConnectionProfile? ethernetProfile = null)
    {
        // USB не читает и не применяет настройки ETH-профиля.
        ethernetProfile = mode == PlcConnectionMode.Ethernet ? ethernetProfile?.Normalize() : null;
        if (ethernetProfile?.ValidationError() is { } validationError)
            return LoaderConnectionApplyResult.Skipped(validationError);
        if (mode == PlcConnectionMode.Unspecified && string.IsNullOrWhiteSpace(ip) && string.IsNullOrWhiteSpace(adapter))
            return LoaderConnectionApplyResult.Skipped();

        var path = string.IsNullOrWhiteSpace(settingsPath) ? DefaultSettingsPath : settingsPath!;
        LoaderSettingsSnapshot? snapshot = null;
        LoaderConnectionApplyResult Finish(LoaderConnectionApplyResult result) =>
            result with { SettingsBefore = snapshot };
        if (!File.Exists(path))
        {
            snapshot = LoaderSettingsSnapshot.Unavailable(path, "Файл не найден.");
            return Finish(LoaderConnectionApplyResult.Skipped(
                "Настройки Segnetics Loader ещё не созданы — выберите режим подключения один раз в самом Loader, " +
                "дальше программа будет переключать его сама."));
        }

        JsonNode? root;
        string original;
        try
        {
            original = File.ReadAllText(path);
            root = JsonNode.Parse(original, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            snapshot = LoaderSettingsSnapshot.FromParsed(path, root);
        }
        catch (Exception ex)
        {
            snapshot = LoaderSettingsSnapshot.Unavailable(path, ex.GetType().Name);
            return Finish(LoaderConnectionApplyResult.Skipped("Не удалось прочитать настройки Loader — проверьте доступ к settings.json и формат файла."));
        }

        if (root is not JsonObject obj)
            return Finish(LoaderConnectionApplyResult.Skipped("Настройки Loader в неожиданном формате — не трогаем их."));

        var changed = new List<string>();

        if (ethernetProfile is not null)
        {
            // Проверенный контракт AppSettings поставляемого Loader. Не создаём выдуманные
            // поля в неизвестной схеме; весь перенос сохраняется одной атомарной записью ниже.
            var dhcpField = obj.FirstOrDefault(p => string.Equals(p.Key, "UseEthernetDhcp", StringComparison.OrdinalIgnoreCase)).Key;
            if (dhcpField is null || obj[dhcpField] is not JsonValue flag || !flag.TryGetValue<bool>(out var previousDhcp))
                return Finish(LoaderConnectionApplyResult.Skipped("В настройках Loader нет поддерживаемого поля UseEthernetDhcp. Откройте поставляемый Loader и сохраните настройки подключения."));
            var dhcp = ethernetProfile.AddressMode == EthernetAddressMode.Dhcp;
            if (previousDhcp != dhcp)
            {
                obj[dhcpField] = dhcp;
                changed.Add(dhcpField);
            }
            ip = dhcp ? null : ethernetProfile.IpAddress;
            if (!dhcp)
            {
                var hostField = obj.FirstOrDefault(p => string.Equals(p.Key, "PlcHost", StringComparison.OrdinalIgnoreCase)).Key;
                if (hostField is null || obj[hostField] is not JsonValue host || !host.TryGetValue<string>(out var previousHost))
                    return Finish(LoaderConnectionApplyResult.Skipped("В настройках Loader нет поддерживаемого поля PlcHost для статического адреса."));
                if (previousHost != ip)
                {
                    obj[hostField] = ip;
                    changed.Add(hostField);
                }
            }
        }

        // РЕЖИМ — ОТДЕЛЬНО ОТ ОСТАЛЬНОГО. Адрес и адаптер — уточнения, а режим это и есть «через
        // что грузим»: не нашли его поля — перенос ПРОВАЛЕН, сколько бы ни записалось остального.
        // Прежний код мерил успех одним счётчиком изменений, и из-за этого путал две совершенно
        // разные вещи: «поля нет» и «там уже стоит ровно то, что нужно» (второе возвращало
        // Applied=false с текстом «не нашлось полей» — то есть программа пугала расхождением,
        // которого не было).
        var modeOutcome = mode == PlcConnectionMode.Unspecified
            ? FieldOutcome.AlreadySet
            : SetMode(obj, mode, changed);

        if (modeOutcome == FieldOutcome.NotFound)
            return Finish(LoaderConnectionApplyResult.Skipped(
                "в settings.json самого Loader нет поля режима подключения, которое программа умеет " +
                "править" + FieldsTail(obj) + " — выберите режим один раз в самом Loader, программа " +
                "его не переопределяет."));
        if (modeOutcome == FieldOutcome.Ambiguous)
            return Finish(LoaderConnectionApplyResult.Skipped(
                "в settings.json найдено несколько возможных полей режима подключения, и определить активное " +
                "безопасно нельзя" + FieldsTail(obj) + " — выберите режим в самом Loader."));

        if (ethernetProfile is null && !string.IsNullOrWhiteSpace(ip) && mode != PlcConnectionMode.Usb)
            TrySetString(obj, IpKeys, ip!.Trim(), changed);
        if (!string.IsNullOrWhiteSpace(adapter))
        {
            var selection = adapter.Trim();
            var nativeKey = obj.FirstOrDefault(p => string.Equals(p.Key, "SelectedNetworkAdapterKey", StringComparison.OrdinalIgnoreCase)
                && p.Value is JsonValue v && v.TryGetValue<string>(out _)).Key;
            if (nativeKey is not null)
            {
                var nic = PlcNetworkAdapterInfo.Find(availableAdapters ?? PlcLinkCheck.AdapterDetails(), selection);
                if (nic is null)
                    return Finish(LoaderConnectionApplyResult.Skipped(
                        "Выбранный сетевой адаптер не найден или его имя неоднозначно — выберите адаптер заново в настройках Finder."));
                if (nic.Address.Length == 0)
                    return Finish(LoaderConnectionApplyResult.Skipped(
                        "У выбранного сетевого адаптера пока нет IPv4-адреса — проверьте его сетевые настройки и повторите подключение."));
                // Finder хранит ID, а Ethernet-резолвер Loader требует точный ID|IPv4.
                // Старый IP из сохранённого ключа нельзя повторять после DHCP.
                TrySetString(obj, [nativeKey], nic.LoaderKey, changed, StringComparison.Ordinal);
            }
            else
            {
                // Старые схемы со строковым adapterName по-прежнему ждут имя, а Finder уже хранит ID.
                if (Guid.TryParse(selection.Split('|')[0], out _))
                {
                    var nic = PlcNetworkAdapterInfo.Find(availableAdapters ?? PlcLinkCheck.AdapterDetails(), selection);
                    if (nic is null)
                        return Finish(LoaderConnectionApplyResult.Skipped("Выбранный сетевой адаптер не найден — выберите его заново в настройках Finder."));
                    selection = nic.Name;
                }
                var hasField = FindStringProperties(obj).Any(p => AdapterKeys.Contains(p.Key, StringComparer.OrdinalIgnoreCase));
                if (!hasField)
                    return Finish(LoaderConnectionApplyResult.Skipped("В settings.json Loader нет поддерживаемого поля адаптера — выберите адаптер в самом Loader."));
                TrySetString(obj, AdapterKeys, selection, changed);
            }
        }

        // Писать нечего — всё уже стоит как надо. Это УСПЕХ: выбор действует.
        if (changed.Count == 0)
            return Finish(new LoaderConnectionApplyResult(mode != PlcConnectionMode.Unspecified,
                Array.Empty<string>(), null));

        var temporary = path + ".antarus-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var backup = path + ".antarus-backup";
            if (!File.Exists(backup)) File.Copy(path, backup);
            File.WriteAllText(temporary, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            // Обрыв записи не должен оставлять Loader с обрезанным settings.json.
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex)
        {
            return Finish(LoaderConnectionApplyResult.Skipped($"Не удалось сохранить настройки Loader: {ex.Message}"));
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception) { /* Остаток временного файла безопаснее потери исходной ошибки. */ }
        }

        return Finish(new LoaderConnectionApplyResult(true, changed, null));
    }

    /// <summary>ЧТО НА САМОМ ДЕЛЕ СТОИТ В НАСТРОЙКАХ LOADER.
    ///
    /// Зачем читать, если мы же их и пишем. Потому что пишем мы их УГАДЫВАЯ: подменяется строковое
    /// свойство с одним из знакомых имён (см. ModeKeys), и если в этой версии Loader режим хранится
    /// иначе — числом, неизвестной галочкой, другим именем, — подмена не происходит. Корневая
    /// галочка UseUsbConnection теперь поддержана по проверенной схеме Loader 2.8.9. Снаружи отказ выглядит
    /// так: в программе выбран USB, а Loader работает по Ethernet.
    ///
    /// Так и поймали 15.10.2026 на машине коллеги: заливка с подготовкой упала с «Обновление ядра
    /// поддерживается только при USB-подключении», хотя в карточке стоял USB.
    ///
    /// <see cref="PlcConnectionMode.Unspecified"/> — «прочитать не удалось»: файла нет, он не
    /// разобрался или знакомого ключа в нём не оказалось. Это НЕ «значит Ethernet» — выводов из
    /// этого делать нельзя, можно только предупредить человека.</summary>
    public static PlcConnectionMode ReadMode(string? settingsPath = null) => ReadModeAndSnapshot(settingsPath).Mode;

    private static (PlcConnectionMode Mode, LoaderSettingsSnapshot Snapshot) ReadModeAndSnapshot(string? settingsPath)
    {
        var path = string.IsNullOrWhiteSpace(settingsPath) ? DefaultSettingsPath : settingsPath!;
        try
        {
            if (!File.Exists(path)) return (PlcConnectionMode.Unspecified, LoaderSettingsSnapshot.Unavailable(path, "Файл не найден."));
            var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            var snapshot = LoaderSettingsSnapshot.FromParsed(path, root);
            if (root is not JsonObject obj) return (PlcConnectionMode.Unspecified, snapshot);

            var fields = FindModeProperties(obj).ToList();
            if (fields.Count == 1)
                return (ReadFieldMode(fields[0].Parent, fields[0].Key), snapshot);
            return (PlcConnectionMode.Unspecified, snapshot);
        }
        catch (Exception ex)
        {
            return (PlcConnectionMode.Unspecified, LoaderSettingsSnapshot.Unavailable(path, ex.GetType().Name));
        }
    }

    private static bool TrySetString(JsonObject obj, string[] names, string value, List<string> changed,
        StringComparison valueComparison = StringComparison.OrdinalIgnoreCase)
    {
        foreach (var (parent, key) in FindStringProperties(obj))
        {
            if (!names.Any(n => string.Equals(n, key, StringComparison.OrdinalIgnoreCase))) continue;
            var old = parent[key]?.GetValue<string>();
            if (string.Equals(old, value, valueComparison)) return false;
            parent[key] = value;
            changed.Add(Describe(key, old, value));
            return true;
        }
        return false;
    }

    /// <summary>Что стало с полем настроек Loader.</summary>
    private enum FieldOutcome
    {
        /// <summary>Поля нет (или его значение не похоже на режим) — трогать нечего.</summary>
        NotFound,

        /// <summary>Несколько кандидатов: нельзя угадать, какой из них читает Loader.</summary>
        Ambiguous,

        /// <summary>Поле есть, и там уже ровно то, что нужно. Писать не надо, выбор действует.</summary>
        AlreadySet,

        /// <summary>Поле переписано.</summary>
        Changed,
    }

    /// <summary>Переписать поле режима подключения. Отдельно от <see cref="TrySetString"/>, потому
    /// что здесь другое правило поиска: поле должно не просто называться знакомо, но и СОДЕРЖАТЬ
    /// узнаваемый режим. Иначе расширенный список имён («connection», «link») рано или поздно
    /// попал бы в чужое поле.</summary>
    private static FieldOutcome SetMode(JsonObject obj, PlcConnectionMode mode, List<string> changed)
    {
        var fields = FindModeProperties(obj).ToList();
        if (fields.Count == 0) return FieldOutcome.NotFound;
        if (fields.Count > 1) return FieldOutcome.Ambiguous;
        var (parent, key) = fields[0];
        if (ReadFieldMode(parent, key) == mode) return FieldOutcome.AlreadySet;

        if (IsUsbModeField(parent, key))
        {
            var oldUsb = parent[key]!.GetValue<bool>();
            var usb = mode == PlcConnectionMode.Usb;
            parent[key] = usb;
            changed.Add(Describe(key, oldUsb.ToString(), usb.ToString()));
            return FieldOutcome.Changed;
        }

        var old = parent[key]?.GetValue<string>();
        var value = ModeToConfig(mode);
        parent[key] = value;
        changed.Add(Describe(key, old, value));
        return FieldOutcome.Changed;
    }

    private static IEnumerable<(JsonObject Parent, string Key)> FindModeProperties(JsonObject obj) =>
        FindStringProperties(obj).Where(p => !IsUsbModeField(p.Parent, p.Key) && IsModeField(p.Parent, p.Key)
            && LooksLikeMode(p.Key, p.Parent[p.Key]?.GetValue<string>()))
        .Concat(obj.Where(p => IsUsbModeField(obj, p.Key) && p.Value is JsonValue v && v.TryGetValue<bool>(out _))
            .Select(p => (obj, p.Key)));

    private static PlcConnectionMode ReadFieldMode(JsonObject parent, string key) =>
        IsUsbModeField(parent, key)
            ? parent[key]!.GetValue<bool>() ? PlcConnectionMode.Usb : PlcConnectionMode.Ethernet
            : ParseMode(parent[key]?.GetValue<string>());

    /// <summary>«connectionMode: usb → ethernet». Старое значение в журнале нужно: если Loader
    /// окажется разборчив к написанию («UsbRndis» вместо «usb»), по журналу заливки это будет
    /// видно сразу, а не ещё через один круг переписки.</summary>
    private static string Describe(string key, string? old, string value) =>
        string.IsNullOrWhiteSpace(old) ? $"{key}: → {value}" : $"{key}: {old} → {value}";

    /// <summary>ИМЕНА полей чужого файла — для сообщения и журнала заливки. Только имена, без
    /// значений: в settings.json лежат и SSH-учётные данные, а знать нам надо ровно одно — как
    /// в этой версии Loader называется поле режима. Пока этого не видно, перенос выбора остаётся
    /// угадыванием (24.11.2026: ни одно знакомое имя не подошло).</summary>
    private static string FieldsTail(JsonObject obj)
    {
        var names = FindStringProperties(obj)
            .Select(p => p.Key)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(24)
            .ToList();
        return names.Count == 0 ? "" : $" (строковые поля файла: {string.Join(", ", names)})";
    }

    /// <summary>Все строковые свойства объекта и вложенных объектов, сверху вниз: настройки Loader
    /// могут быть как плоскими, так и с секцией «connection», а гадать мы не хотим.</summary>
    private static IEnumerable<(JsonObject Parent, string Key)> FindStringProperties(JsonObject obj)
    {
        foreach (var pair in obj)
            if (pair.Value is JsonValue v && v.TryGetValue<string>(out _))
                yield return (obj, pair.Key);

        foreach (var pair in obj)
            if (pair.Value is JsonObject nested)
                foreach (var found in FindStringProperties(nested))
                    yield return found;
    }
}
