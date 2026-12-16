using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AntarusPoFinder.Core.Infrastructure;

namespace AntarusPoFinder.Core.Services;

/// <summary>Минимальный клиент S3 — ровно два запроса, которые нужны приложению: положить файл и
/// проверить, что реквизиты рабочие. Своими руками, а не через AWS SDK: пакет тянет за собой
/// десяток зависимостей и собственную модель конфигурации ради двух запросов, а подпись — это
/// сотня строк (см. <see cref="AwsV4Signer"/>), проверенная тестами по эталону из botocore.
///
/// Адресация ПУТЁМ (<c>https://s3.twcstorage.ru/amperus/ключ</c>), а не поддоменом
/// (<c>https://amperus.s3.twcstorage.ru/ключ</c>): второй способ требует, чтобы у хостинга был
/// сертификат на поддомен с именем бакета, — у части провайдеров его нет, и тогда запрос падает
/// на проверке сертификата ещё до всякой подписи. Путь работает у всех.
///
/// <b>⚠️ КАЖДЫЙ await здесь обязан быть с <c>ConfigureAwait(false)</c>. Это не стилистика, а условие
/// работоспособности программы.</b> Выкладка снаружи выглядит синхронной
/// (<see cref="IInstructionPublisher"/> — обычный метод, внутри <c>GetAwaiter().GetResult()</c>), и
/// зовут её в том числе с потока интерфейса — например, при сохранении модерации прошивки. Без
/// <c>ConfigureAwait(false)</c> продолжение после <c>SendAsync</c> ставится в очередь диспетчера WPF,
/// а диспетчер в этот момент СТОИТ на <c>GetResult()</c> и эту очередь не разбирает: классическая
/// взаимная блокировка «синхронно поверх асинхронного». Наблюдалось ровно так, как и должно было:
/// «когда в модерации прошивки указываю инструкцию, всё зависает и инструкция не публикуется» —
/// окно замирало навсегда, файл на хостинг не уезжал, а следом за версией без инструкции на её
/// место вставала заглушка и уезжала на хостинг ПОД ИМЕНЕМ инструкции.
///
/// Контекст здесь не нужен ни одной строчке: класс не трогает ни визуалы, ни что-либо ещё,
/// привязанное к потоку. Добавляя сюда новый запрос — добавляйте и <c>ConfigureAwait(false)</c>.</summary>
public sealed class S3Client
{
    private static bool IsSandbox() => string.Equals(Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX"), "1", StringComparison.Ordinal);
    /// <summary>Тестовый режим пишет ТОЛЬКО внутрь своего префикса «new», обычный — куда угодно:
    /// иначе прогон на тестовой папке попадал бы в рабочее хранилище. Правило было вывернуто
    /// наизнанку вместе с общим запретом записи в S3 и запрещало запись в тестовом режиме вовсе.</summary>
    public static bool SandboxWriteAllowed(S3Settings settings, string key, bool sandbox)
    {
        if (!sandbox) return true;
        var root = settings.KeyFor("").TrimEnd('/');
        return settings.CanPublish && (root == "new" || root.EndsWith("/new", StringComparison.Ordinal))
            && key.StartsWith(root + "/", StringComparison.Ordinal);
    }
    private readonly HttpClient _http;

    /// <summary>Время на один запрос. Файл инструкции — это сканы и pdf на десятки мегабайт, а
    /// канал до хостинга может быть каким угодно, поэтому пять минут, а не стандартные 100 секунд
    /// HttpClient: смысл в том, чтобы ошибка пришла ЗАМЕТНО раньше, чем человек решит, что
    /// программа зависла, но и чтобы тяжёлый скан по слабому каналу успел долететь.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Один HttpClient на всё приложение — так и положено с HttpClient: он рассчитан на
    /// переиспользование, а создаваемый на каждую выкладку держит своё TCP-соединение открытым ещё
    /// пару минут после Dispose. Выкладок за смену бывает много (папка сканов — это файл на страницу),
    /// и каждая своим клиентом выедала бы порты.</summary>
    private static readonly HttpClient Shared = new() { Timeout = DefaultTimeout };

    /// <param name="http">Подставляется тестами (перехватывающий обработчик). Владелец — тот, кто
    /// подставил; свой клиент этот класс не заводит и закрывать за собой нечего.</param>
    public S3Client(HttpClient? http = null) => _http = http ?? Shared;

    /// <summary>Чем закончилась попытка. Отдельным типом, а не исключением: выкладка на хостинг —
    /// дополнение к укладке на диск, и её неудача НЕ должна отменять загрузку версии (файл уже лёг
    /// на диск, карточка уже создана). Вызывающий превращает <see cref="Error"/> в предупреждение
    /// рядом с остальными, ровно как с недоступным третьим диском.</summary>
    public sealed record Result(bool Ok, string? Error, string? Url)
    {
        public static Result Success(string url) => new(true, null, url);
        public static Result Fail(string error) => new(false, error, null);
    }

    /// <summary>Кладёт файл в бакет под указанным ключом. Тело подписывается по-настоящему (хеш
    /// содержимого в x-amz-content-sha256), а не помечается как «неподписанное»: часть провайдеров
    /// неподписанное тело не принимает, а посчитать SHA-256 по файлу дешевле, чем разбираться
    /// потом, почему у одного хостинга работает, а у другого нет.</summary>
    public async Task<Result> PutFileAsync(S3Settings s, string key, string filePath,
        CancellationToken ct = default)
    {
        if (!s.CanPublish) return Result.Fail("Хранилище на хостинге не настроено");
        if (!SandboxWriteAllowed(s, key, IsSandbox())) return Result.Fail("Тестовый режим: запись вне префикса new запрещена");

        byte[] content;
        try { content = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false); }
        catch (Exception ex) { return Result.Fail($"не прочитать файл — {ex.Message}"); }

        return Result.Fail("Прямая отправка файла в S3 запрещена: выберите инструкцию.");
    }

    /// <summary>То же самое для уже готового содержимого — им пользуются и выкладка файла выше, и
    /// тесты, которым незачем ходить на диск.</summary>
    public Task<Result> PutBytesAsync(S3Settings s, string key, byte[] content, string contentType,
        CancellationToken ct = default) => Task.FromResult(Result.Fail("Отправка данных в S3 приостановлена; тикеты и RustDesk через S3 недоступны."));

    /// <summary>Публикация инструкции — то, ради чего хранилище на хостинге и существует: QR на
    /// наклейке шкафа обязан открывать документ с телефона вне офиса, где общего диска нет.
    ///
    /// Поэтому запрет «ничего открытого в S3» на инструкции НЕ распространяется: инструкция и есть
    /// публичный документ, её ссылка напечатана на железе. Запрет касается всего остального —
    /// тикетов, паролей удалённого доступа, снимков диска: у них свои методы, и общая отправка
    /// произвольных данных (PutBytesAsync/PutFileAsync) закрыта.
    ///
    /// Открытым текстом отсюда уходит только то, что прошло две проверки: проверенный PDF без
    /// встроенных файлов (<see cref="InstructionPdfPolicy"/>) и жёсткий предел размера, если он
    /// включён — ссылку из цеха на стомегабайтный файл всё равно никто не откроет.</summary>
    private Result? InstructionRefusal(S3Settings s, byte[] content)
    {
        if (!InstructionPdfPolicy.IsAllowed(content))
            return Result.Fail("В хранилище допускается только проверенный PDF без встроенных файлов.");
        if (s.HardSizeLimit && content.LongLength > s.MaxFileBytes)
            return Result.Fail($"Файл больше разрешённого предела ({s.MaxFileBytes} байт); выкладка не выполнена.");
        return null;
    }

    /// <summary>Выложить инструкцию, не трогая уже лежащий на хостинге объект: условие
    /// If-None-Match отдаёт решение серверу, чтобы одновременная выкладка с двух машин не
    /// затирала чужой документ.</summary>
    public async Task<Result> PutConfirmedInstructionIfAbsentAsync(S3Settings s, string key, byte[] pdf, CancellationToken ct = default)
    {
        if (InstructionRefusal(s, pdf) is { } refusal) return refusal;
        if (!s.CanPublish) return Result.Fail("Хранилище на хостинге не настроено");
        if (!SandboxWriteAllowed(s, key, IsSandbox())) return Result.Fail("Тестовый режим: запись вне префикса new запрещена");

        try
        {
            using var request = BuildRequest(s, HttpMethod.Put, key, pdf, "application/pdf", DateTimeOffset.UtcNow);
            request.Headers.TryAddWithoutValidation("If-None-Match", "*");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.PreconditionFailed || response.StatusCode == System.Net.HttpStatusCode.Conflict)
                return Result.Fail("Документ уже есть на хостинге; он не изменён.");
            if (!response.IsSuccessStatusCode)
                return Failed(key, pdf.Length, await DescribeFailureAsync(response, ct).ConfigureAwait(false));
            return Result.Success(PublicUrl(s, key));
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failed(key, pdf.Length, "хранилище не ответило вовремя");
        }
        catch (Exception ex)
        {
            return Failed(key, pdf.Length, Explain(ex));
        }
    }

    /// <summary>Выкладка инструкции с заменой прежней редакции: «Перезалить всё» и обычная выкладка
    /// документа, который правили на диске.</summary>
    /// Проверку «это обычный PDF без вложений» делает InstructionPublisher по самому файлу
    /// (InstructionPdfPolicy.IsAllowedFile) — до того, как в документ вшивается страница сервиса;
    /// дублировать её здесь нельзя: сюда приходит уже сшитая временная копия.
    internal Task<Result> PutInstructionAsync(S3Settings s, string key, byte[] content, CancellationToken ct = default) =>
        s.HardSizeLimit && content.LongLength > s.MaxFileBytes
            ? Task.FromResult(Result.Fail($"Файл больше разрешённого предела ({s.MaxFileBytes} байт); выкладка не выполнена."))
            : SendApprovedAsync(s, key, content, "application/pdf", ct);

    // Отдельная внутренняя ветка: публичные API произвольных данных остаются закрыты,
    // PDF-методы по-прежнему принимают только PDF. Зону проверяет InstructionPublisher.
    internal Task<Result> PutHtmlInstructionAsync(S3Settings s, string key, byte[] content, CancellationToken ct = default)
    {
        if (!InstructionHtmlPolicy.IsHtml(key))
            return Task.FromResult(Result.Fail("Ожидается расширение .html/.htm инструкции."));
        if (!InstructionHtmlPolicy.IsAllowed(content, out var reason))
            return Task.FromResult(Result.Fail($"HTML не прошёл проверку самодостаточности — {reason}."));
        if (s.HardSizeLimit && content.LongLength > s.MaxFileBytes)
            return Task.FromResult(Result.Fail($"Файл больше разрешённого предела ({s.MaxFileBytes} байт); выкладка не выполнена."));
        return SendApprovedAsync(s, key, content, InstructionHtmlPolicy.ContentType, ct);
    }

    internal Task<Result> PutEncryptedBackupAsync(S3Settings s, string key, byte[] plain, string password, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(password)) return Task.FromResult(Result.Fail("Для резервной копии нужен пароль."));
        var encrypted = ConfigFileCrypto.EncryptWithPassword(plain, password);
        return SendApprovedAsync(s, key, encrypted, "application/octet-stream", ct);
    }

    private async Task<Result> SendApprovedAsync(S3Settings s, string key, byte[] content, string contentType, CancellationToken ct = default)
    {
        if (!s.CanPublish) return Result.Fail("Хранилище на хостинге не настроено");
        if (!SandboxWriteAllowed(s, key, IsSandbox())) return Result.Fail("Тестовый режим: запись вне префикса new запрещена");

        try
        {
            var request = BuildRequest(s, HttpMethod.Put, key, content, contentType, DateTimeOffset.UtcNow);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Failed(key, content.Length, await DescribeFailureAsync(response, ct).ConfigureAwait(false));
            return Result.Success(PublicUrl(s, key));
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failed(key, content.Length, "хранилище не ответило вовремя");
        }
        catch (Exception ex)
        {
            return Failed(key, content.Length, Explain(ex));
        }
    }

    /// <summary>Только тестовая песочница: создать новый объект атомарно, никогда не заменяя существующий.</summary>
    public async Task<Result> PutSandboxBytesIfAbsentAsync(S3Settings s, string key, byte[] content, string contentType,
        CancellationToken ct = default)
    {
        if (!IsSandbox() || !SandboxWriteAllowed(s, key, true)) return Result.Fail("Запись разрешена только в тестовый префикс new");
        if (!s.CanPublish) return Result.Fail("Тестовое хранилище не настроено");
        try
        {
            using var request = BuildRequest(s, HttpMethod.Put, key, content, contentType, DateTimeOffset.UtcNow);
            request.Headers.TryAddWithoutValidation("If-None-Match", "*");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.PreconditionFailed || response.StatusCode == System.Net.HttpStatusCode.Conflict)
                return Result.Fail("Конфликт: объект уже существует; он не изменён.");
            if (!response.IsSuccessStatusCode) return Result.Fail(await DescribeFailureAsync(response, ct).ConfigureAwait(false));
            return Result.Success(PublicUrl(s, key));
        }
        catch (Exception ex) { return Result.Fail(Explain(ex)); }
    }

    // Отзыв создаётся атомарно и никогда не заменяет существующий объект.
    internal Task<Result> PutRevocationIfAbsentAsync(S3Settings s, string key, byte[] content, CancellationToken ct = default)
    {
        return Task.FromResult(Result.Fail("Запись в S3 приостановлена: обмен тикетами и RustDesk через S3 недоступен."));
    }

    // События ручной выдачи разрешены только внутри выделенного каталога и не перезаписываются.
    internal Task<Result> PutManualIssueIfAbsentAsync(S3Settings s, string key, byte[] content, CancellationToken ct = default)
    {
        return Task.FromResult(Result.Fail("Запись в S3 приостановлена: обмен тикетами и RustDesk через S3 недоступен."));
    }

    /// <summary>Неудачная ЗАПИСЬ в хранилище — единственное место, через которое проходят все до
    /// одной выкладки: инструкции, тикеты, резервные копии, слепки. Поэтому строка в журнал
    /// пишется здесь, а не в десятке вызывающих: «выложить не удалось» молча глотают почти все они
    /// (выкладка best effort по построению), и до появления журнала отказ был виден только тому,
    /// кто в этот момент смотрел на экран.
    ///
    /// Ключ в журнал идёт, содержимое — нет: ключ это путь в бакете, а содержимое бывает чем
    /// угодно, вплоть до резервной копии базы.</summary>
    private static Result Failed(string key, int bytes, string reason)
    {
        AppLog.Warn(AppLog.AreaStore, $"не выложено «{key}» ({bytes} Б): {reason}");
        return Result.Fail(reason);
    }

    /// <summary>Пересказать сетевую беду по-человечески.
    ///
    /// .NET на неудачном рукопожатии TLS говорит «The SSL connection could not be established, see
    /// inner exception», и это ровно то, с чем человек приходит: «выдаёт ошибку SSL какую-то».
    /// Понять по ней нечего, а причина почти всегда одна из двух и обе НЕ в программе: либо
    /// корпоративный фильтр разрывает соединение и подставляет свой сертификат, которому машина не
    /// обучена, либо наружу вообще не пускают. Пишем это прямо — и главное, пишем, что делать.
    ///
    /// Внутренние исключения разворачиваются: сообщение верхнего уровня у HttpRequestException
    /// почти всегда бессодержательно, а настоящая причина лежит на два уровня глубже.</summary>
    public static string Explain(Exception ex)
    {
        var chain = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException) chain.Add(e.Message);
        var all = string.Join(" | ", chain);

        if (all.Contains("SSL", StringComparison.OrdinalIgnoreCase)
            || all.Contains("TLS", StringComparison.OrdinalIgnoreCase)
            || all.Contains("certificate", StringComparison.OrdinalIgnoreCase)
            || all.Contains("сертификат", StringComparison.OrdinalIgnoreCase)
            || all.Contains("SecureChannel", StringComparison.OrdinalIgnoreCase))
            return "защищённое соединение с хранилищем не устанавливается. Обычно это корпоративный " +
                   "фильтр: он разрывает соединение и подставляет свой сертификат, а машина ему не " +
                   "обучена. Нужен корневой сертификат предприятия в хранилище «Доверенные корневые " +
                   "центры сертификации» этого компьютера либо разрешение ходить на адрес хранилища " +
                   "напрямую — это к тем, кто ведёт сеть. Подробность: " + chain[^1];

        if (all.Contains("No such host", StringComparison.OrdinalIgnoreCase)
            || all.Contains("не удалось разрешить", StringComparison.OrdinalIgnoreCase)
            || all.Contains("known", StringComparison.OrdinalIgnoreCase) && all.Contains("host", StringComparison.OrdinalIgnoreCase))
            return "адрес хранилища не разрешается в сети этого компьютера. Подробность: " + chain[^1];

        // «couldn't connect», «connection refused», «did not properly respond», «forcibly closed» —
        // это всё одно и то же для человека: наружу не пускают. Формулировок у системы много, и
        // ловим мы их по общему признаку «connect», а не списком: пропущенная формулировка означает
        // невнятное сообщение ровно в том случае, ради которого всё и писалось.
        if (all.Contains("connect", StringComparison.OrdinalIgnoreCase)
            || all.Contains("refused", StringComparison.OrdinalIgnoreCase)
            || all.Contains("отказано", StringComparison.OrdinalIgnoreCase)
            || all.Contains("соединени", StringComparison.OrdinalIgnoreCase)
            || all.Contains("forcibly closed", StringComparison.OrdinalIgnoreCase)
            || all.Contains("did not properly respond", StringComparison.OrdinalIgnoreCase))
            return "до хранилища не достучаться: соединение не устанавливается. Обычно с этой машины " +
                   "наружу не пускают — межсетевой экран или прокси предприятия. Проверять надо не " +
                   "программу, а доступ к адресу хранилища с этого компьютера. Подробность: " + chain[^1];

        return chain[0];
    }

    /// <summary>Лежит ли объект в бакете — HEAD по ключу. Нужен странице «Хранилище», чтобы отвечать
    /// на вопрос «эта инструкция там или нет» ПРАВДОЙ, а не своей записью о том, что когда-то
    /// выкладывали: файл могли удалить руками через S3-клиент, выложить с другой машины, или наша
    /// запись о выкладке могла потеряться вместе с локальной базой.
    ///
    /// Отсутствие объекта (404) — это НЕ ошибка, а законный ответ «нет», поэтому у метода отдельный
    /// тип результата: <c>Exists</c> false при <c>Ok</c> true. Смешай мы их в один Result — страница
    /// не смогла бы отличить «точно не выложено» от «не смогли проверить», а это разные состояния:
    /// первое чинится кнопкой «Выложить», второе — разбирательством с сетью.</summary>
    public sealed record Presence(bool Ok, bool Exists, long? Length, string? Error)
    {
        public static Presence Found(long? length) => new(true, true, length, null);
        public static Presence Missing() => new(true, false, null, null);
        public static Presence Unknown(string error) => new(false, false, null, error);
    }

    public async Task<Presence> HeadAsync(S3Settings s, string key, CancellationToken ct = default)
    {
        if (!s.CanPublish) return Presence.Unknown("Хранилище на хостинге не настроено");

        try
        {
            var request = BuildRequest(s, HttpMethod.Head, key, Array.Empty<byte>(), null, DateTimeOffset.UtcNow);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound) return Presence.Missing();
            if (!response.IsSuccessStatusCode) return Presence.Unknown(await DescribeFailureAsync(response, ct).ConfigureAwait(false));
            return Presence.Found(response.Content.Headers.ContentLength);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Presence.Unknown("хранилище не ответило вовремя");
        }
        catch (Exception ex)
        {
            return Presence.Unknown(Explain(ex));
        }
    }

    // ── Чтение объекта ──────────────────────────────────────────────────────────
    // До обмена тикетами (TicketStorageSync) программа в бакет только КЛАЛА: инструкция уезжает
    // туда, а читает её телефон по публичной ссылке. Двусторонняя синхронизация тикетов означает,
    // что состояние в бакете правит и другая сторона, — значит его надо уметь забрать обратно.

    /// <summary>Скачивает объект как текст. Отсутствие объекта (404) — не ошибка, а законный ответ
    /// «его там нет»: он мог быть удалён между перечислением и чтением, и обмен на этом
    /// спотыкаться не должен. Различаются эти два случая по <c>Error</c>: у «нет объекта» он null.
    ///
    /// Через ПОДПИСАННЫЙ запрос, а не через публичный веб-адрес: публичный адрес отдаёт хостинг
    /// (и раздаёт его кеш), а тут нужно то, что лежит в бакете прямо сейчас.</summary>
    public async Task<(string? Text, string? Error)> GetStringAsync(S3Settings s, string key,
        CancellationToken ct = default)
    {
        if (!s.HasAddress) return (null, "не задан адрес хранилища или бакет");
        if (!s.HasCredentials) return (null, "не заданы ключи доступа");

        try
        {
            var request = BuildRequest(s, HttpMethod.Get, key, Array.Empty<byte>(), null, DateTimeOffset.UtcNow);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return (null, null);
            if (!response.IsSuccessStatusCode)
                return (null, await DescribeFailureAsync(response, ct).ConfigureAwait(false));
            return (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), null);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, "хранилище не ответило вовремя");
        }
        catch (Exception ex)
        {
            return (null, Explain(ex));
        }
    }

    /// <summary>То же самое, но байтами. Понадобилось резервным копиям: они лежат в бакете
    /// ЗАШИФРОВАННЫМИ (бакет публичен на чтение), и прогонять шифротекст через строку — это
    /// гарантированно испорченный архив, потому что произвольные байты не являются текстом ни в
    /// какой кодировке.
    ///
    /// Через подписанный запрос, а не по публичному адресу, по той же причине, что и выше: нужен
    /// объект, лежащий в бакете прямо сейчас, а не то, что отдаёт кеш хостинга.</summary>
    public async Task<(byte[]? Bytes, string? Error)> GetBytesAsync(S3Settings s, string key,
        CancellationToken ct = default)
    {
        if (!s.HasAddress) return (null, "не задан адрес хранилища или бакет");
        if (!s.HasCredentials) return (null, "не заданы ключи доступа");

        try
        {
            var request = BuildRequest(s, HttpMethod.Get, key, Array.Empty<byte>(), null, DateTimeOffset.UtcNow);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return (null, null);
            if (!response.IsSuccessStatusCode)
                return (null, await DescribeFailureAsync(response, ct).ConfigureAwait(false));
            return (await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false), null);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, "хранилище не ответило вовремя");
        }
        catch (Exception ex)
        {
            return (null, Explain(ex));
        }
    }

    // ── Обзор бакета ────────────────────────────────────────────────────────────
    // Страница «Хранилище» показывает то, что ДОЛЖНО лежать на хостинге (список строится из базы и
    // диска), и по каждой строке умеет спросить, лежит ли. Чего она не умела вовсе — показать то,
    // что там лежит НА САМОМ ДЕЛЕ: объекты, оставшиеся после переименований, выкладки с другой
    // машины, ручных опытов. Просьба от 12.08.2026: «сделать взаимодействие с файловой системой
    // во вкладке хранилище, типа чтобы можно было посмотреть, может удалить что-то — допустим, тот
    // же мусор вручную». Для этого нужны ровно два запроса: перечислить и удалить.

    /// <summary>Объект в бакете таким, каким его показывает хостинг.
    ///
    /// <paramref name="ETag"/> — отпечаток тела (у обычного объекта это его md5 в кавычках). Нужен
    /// обмену тикетами: по нему видно, что объект ПЕРЕПИСАЛИ, не скачивая его (см.
    /// TicketStorageSync.TagOf). Присылает его не всякий хостинг, поэтому поле необязательное и
    /// пустая строка — законное значение.</summary>
    public sealed record BucketObject(string Key, long Size, DateTime? Modified, string ETag = "");

    /// <summary>Одна страница ответа: объекты, «папки» (общие префиксы) и метка продолжения. Хостинг
    /// отдаёт список порциями (обычно по тысяче), и продолжение — единственный способ узнать
    /// остальное; страница ходит по нему сама, но остановиться посреди обхода тоже должна уметь.</summary>
    public sealed record ListPage(bool Ok, string? Error, IReadOnlyList<BucketObject> Objects,
        IReadOnlyList<string> Folders, string? NextToken)
    {
        public static ListPage Fail(string error) =>
            new(false, error, Array.Empty<BucketObject>(), Array.Empty<string>(), null);
    }

    /// <param name="grouped">true — как в проводнике: вложенное скрывается за «папками» (delimiter),
    /// показывается только содержимое текущего уровня. false — все ключи под префиксом подряд;
    /// так считается объём «папки» перед её удалением.</param>
    public async Task<ListPage> ListAsync(S3Settings s, string prefix = "", bool grouped = true,
        string? continuationToken = null, int maxKeys = 1000, CancellationToken ct = default)
    {
        if (!s.HasAddress) return ListPage.Fail("не задан адрес хранилища или бакет");
        if (!s.HasCredentials) return ListPage.Fail("не заданы ключи доступа");

        var query = new List<(string Name, string Value)>
        {
            ("list-type", "2"),
            ("max-keys", maxKeys.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        };
        if (!string.IsNullOrEmpty(prefix)) query.Add(("prefix", prefix));
        if (grouped) query.Add(("delimiter", "/"));
        if (!string.IsNullOrEmpty(continuationToken)) query.Add(("continuation-token", continuationToken));

        try
        {
            var request = BuildRequest(s, HttpMethod.Get, "", Array.Empty<byte>(), null, DateTimeOffset.UtcNow, query);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return ListPage.Fail(await DescribeFailureAsync(response, ct).ConfigureAwait(false));
            return ParseListing(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return ListPage.Fail("хранилище не ответило вовремя");
        }
        catch (Exception ex)
        {
            return ListPage.Fail(Explain(ex));
        }
    }

    /// <summary>Разбор ответа ListObjectsV2. Отдельным методом и публично — чтобы проверялся тестом
    /// на настоящих ответах: у разных провайдеров (AWS, Ceph у Timeweb) отличаются пространство имён,
    /// порядок узлов и то, приходит ли <c>NextContinuationToken</c> при <c>IsTruncated=false</c>.
    /// Имена узлов ищутся БЕЗ учёта пространства имён по этой же причине.</summary>
    public static ListPage ParseListing(string xml)
    {
        try
        {
            var root = System.Xml.Linq.XDocument.Parse(xml).Root;
            if (root is null) return ListPage.Fail("хранилище прислало пустой ответ");

            var objects = new List<BucketObject>();
            foreach (var node in Elements(root, "Contents"))
            {
                var key = Value(node, "Key");
                if (key.Length == 0) continue;
                long.TryParse(Value(node, "Size"), System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var size);
                DateTime? modified = DateTime.TryParse(Value(node, "LastModified"),
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                    out var when) ? when.ToLocalTime() : null;
                objects.Add(new BucketObject(key, size, modified, Value(node, "ETag").Trim('"')));
            }

            var folders = new List<string>();
            foreach (var node in Elements(root, "CommonPrefixes"))
            {
                var value = Value(node, "Prefix");
                if (value.Length > 0) folders.Add(value);
            }

            // Продолжение берём ТОЛЬКО когда список правда обрезан: часть провайдеров присылает метку
            // и в последнем ответе, и обход по ней ходил бы по кругу.
            var truncated = string.Equals(Value(root, "IsTruncated"), "true", StringComparison.OrdinalIgnoreCase);
            var token = truncated ? Value(root, "NextContinuationToken") : "";

            return new ListPage(true, null, objects, folders, token.Length > 0 ? token : null);
        }
        catch (Exception ex)
        {
            return ListPage.Fail($"не разобрать ответ хранилища — {ex.Message}");
        }

        static IEnumerable<System.Xml.Linq.XElement> Elements(System.Xml.Linq.XElement parent, string name) =>
            parent.Elements().Where(e => e.Name.LocalName == name);

        static string Value(System.Xml.Linq.XElement parent, string name) =>
            parent.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() ?? "";
    }

    /// <summary>Удаляет объект. Безвозвратно и мимо всякой корзины — у бакета её нет, и спрашивает об
    /// этом страница, а не клиент. Удаление того, чего уже нет, у S3 успешно (204), и это правильно:
    /// цель «в бакете этого нет» достигнута.</summary>
    public async Task<Result> DeleteAsync(S3Settings s, string key, CancellationToken ct = default)
    {
        if (!SandboxWriteAllowed(s, key, IsSandbox())) return Result.Fail("Тестовый режим: удаление вне префикса new запрещено");
        if (!s.HasAddress) return Result.Fail("не задан адрес хранилища или бакет");
        if (!s.HasCredentials) return Result.Fail("не заданы ключи доступа");
        if (string.IsNullOrWhiteSpace(key)) return Result.Fail("не указан ключ объекта");

        try
        {
            var request = BuildRequest(s, HttpMethod.Delete, key, Array.Empty<byte>(), null, DateTimeOffset.UtcNow);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
                return Result.Fail(await DescribeFailureAsync(response, ct).ConfigureAwait(false));
            return Result.Success(PublicUrl(s, key));
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result.Fail("хранилище не ответило вовремя");
        }
        catch (Exception ex)
        {
            return Result.Fail(Explain(ex));
        }
    }

    /// <summary>Проверка «реквизиты рабочие»: запрашиваем у бакета один объект из списка. Именно
    /// список, а не запись пробного файла, — проверка не должна оставлять за собой мусор в чужом
    /// бакете, и она же честно отвечает на вопрос «а ключи вообще подходят к ЭТОМУ бакету».
    /// Единственное, чего она не проверяет, — право на ЗАПИСЬ: его без записи не проверить, о чём
    /// и сказано в подсказке рядом с кнопкой.</summary>
    public async Task<Result> CheckAsync(S3Settings s, CancellationToken ct = default)
    {
        if (!s.HasAddress) return Result.Fail("не задан адрес хранилища или бакет");
        if (!s.HasCredentials) return Result.Fail("не заданы ключи доступа");

        try
        {
            var request = BuildRequest(s, HttpMethod.Get, "", Array.Empty<byte>(), null,
                DateTimeOffset.UtcNow, query: "list-type=2&max-keys=1");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Result.Fail(await DescribeFailureAsync(response, ct).ConfigureAwait(false));
            return Result.Success(s.Endpoint.TrimEnd('/') + "/" + s.Bucket);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result.Fail("хранилище не ответило вовремя");
        }
        catch (Exception ex)
        {
            return Result.Fail(Explain(ex));
        }
    }

    /// <summary>Собранный и подписанный запрос. Публичный, чтобы тест мог проверить подпись, не
    /// поднимая сервер: подпись — единственное место, где ошибка не видна ни по коду, ни по логам,
    /// а только по ответу «SignatureDoesNotMatch» от чужого сервера.</summary>
    public static HttpRequestMessage BuildRequest(S3Settings s, HttpMethod method, string key,
        byte[] content, string? contentType, DateTimeOffset when, string query = "") =>
        BuildRequest(s, method, key, content, contentType, when, SplitQuery(query));

    /// <summary>То же самое, но параметры приходят парами, а не строкой. Так их и надо передавать,
    /// когда в значении бывает что угодно: префикс папки — это кириллица со слешами, а метка
    /// продолжения — набор символов на усмотрение хостинга. Собранные в строку, они разъезжались бы
    /// с ней при разборе (слеш в значении обязан стать <c>%2F</c>, а разделителем остаться не
    /// должен).</summary>
    public static HttpRequestMessage BuildRequest(S3Settings s, HttpMethod method, string key,
        byte[] content, string? contentType, DateTimeOffset when,
        IReadOnlyList<(string Name, string Value)> query)
    {
        var endpoint = new Uri(s.Endpoint.TrimEnd('/'));
        var objectPath = string.IsNullOrEmpty(key) ? s.Bucket : $"{s.Bucket}/{key}";
        var canonicalPath = AwsV4Signer.CanonicalPath(objectPath);
        // В адрес идёт ТА ЖЕ строка параметров, от которой считается подпись. Раньше в адрес уходил
        // исходный вид, а подписывался закодированный: пока параметрами были «list-type=2» и
        // «max-keys=1», это одно и то же, но с первым же префиксом с кириллицей подпись не сошлась бы.
        var canonicalQuery = EncodeQuery(query);
        var url = endpoint.GetLeftPart(UriPartial.Authority) + canonicalPath +
                  (canonicalQuery.Length > 0 ? "?" + canonicalQuery : "");

        var payloadHash = content.Length == 0 ? AwsV4Signer.EmptyPayloadHash : AwsV4Signer.Sha256Hex(content);
        var amzDate = AwsV4Signer.AmzDate(when);
        var host = endpoint.IsDefaultPort ? endpoint.Host : $"{endpoint.Host}:{endpoint.Port}";

        // Подписываем ровно три заголовка — host и два обязательных x-amz-*. Content-Type
        // сознательно НЕ подписывается: он не влияет на права и на адрес объекта, а любой прокси по
        // дороге, поправивший его, ломал бы подпись.
        var headers = new Dictionary<string, string>
        {
            ["host"] = host,
            ["x-amz-content-sha256"] = payloadHash,
            ["x-amz-date"] = amzDate,
        };

        var canonicalRequest = AwsV4Signer.CanonicalRequest(method.Method, canonicalPath,
            canonicalQuery, headers, payloadHash);

        var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("Authorization",
            AwsV4Signer.AuthorizationHeader(s.AccessKey, s.SecretKey, when, s.Region, "s3", headers, canonicalRequest));

        if (content.Length > 0 || method == HttpMethod.Put)
        {
            request.Content = new ByteArrayContent(content);
            if (!string.IsNullOrEmpty(contentType))
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        }
        return request;
    }

    /// <summary>Параметры запроса в каноническом виде: имя=значение, отсортировано по имени. У нас
    /// их всего два (list-type и max-keys), но порядок всё равно обязан быть определённым — иначе
    /// сервер посчитает подпись от другой строки.</summary>
    public static string CanonicalQuery(string query) => EncodeQuery(SplitQuery(query));

    /// <summary>Параметры строкой — в пары. Значение отделяется по ПЕРВОМУ «=»: у метки продолжения
    /// внутри бывает и «=», и «/», и в значении они обязаны остаться.</summary>
    private static List<(string Name, string Value)> SplitQuery(string query)
    {
        var pairs = new List<(string Name, string Value)>();
        if (string.IsNullOrEmpty(query)) return pairs;
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            pairs.Add(eq < 0 ? (part, "") : (part[..eq], part[(eq + 1)..]));
        }
        return pairs;
    }

    private static string EncodeQuery(IReadOnlyList<(string Name, string Value)> query)
    {
        if (query.Count == 0) return "";
        var encoded = query
            .Select(p => (Name: AwsV4Signer.UriEncode(p.Name), Value: AwsV4Signer.UriEncode(p.Value)))
            .ToList();
        encoded.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return string.Join("&", encoded.Select(p => $"{p.Name}={p.Value}"));
    }

    /// <summary>Адрес, по которому файл потом откроется снаружи: веб-адрес хостинга + ключ. Если
    /// веб-адрес не задан, возвращаем адрес самого хранилища — он хотя бы позволяет убедиться, что
    /// файл долетел, хотя в QR такой ссылке не место.</summary>
    public static string PublicUrl(S3Settings s, string key)
    {
        var web = (s.WebUrl ?? "").Trim().TrimEnd('/');
        var path = string.Join("/", Array.ConvertAll(key.Split('/'), LabelLinkBuilder.EscapeSegment));
        return web.Length > 0
            ? $"{web}/{path}"
            : $"{s.Endpoint.TrimEnd('/')}/{s.Bucket}/{path}";
    }

    /// <summary>Ошибка сервера человеческим языком. S3 отвечает XML-документом с кодом ошибки
    /// внутри, и именно код («AccessDenied», «SignatureDoesNotMatch», «NoSuchBucket») говорит, что
    /// чинить, — тогда как один лишь HTTP-код 403 не отличает «ключи не те» от «нет прав».</summary>
    private static async Task<string> DescribeFailureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = "";
        try { body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false); }
        catch (Exception) { /* тело читать необязательно — код ответа уже есть */ }

        var code = Between(body, "<Code>", "</Code>");
        var message = Between(body, "<Message>", "</Message>");

        var human = code switch
        {
            "SignatureDoesNotMatch" => "не сходится подпись — проверьте Secret Access Key",
            "InvalidAccessKeyId" => "хостинг не знает такой Access Key",
            "AccessDenied" => "доступ запрещён — у ключа нет прав на этот бакет",
            "NoSuchBucket" => "на хостинге нет такого бакета",
            "RequestTimeTooSkewed" => "часы компьютера разошлись с хостингом больше чем на 15 минут",
            _ => null,
        };

        if (human is not null) return human;
        if (!string.IsNullOrEmpty(message)) return message;
        if (response.StatusCode == HttpStatusCode.Forbidden) return "доступ запрещён (403)";
        return $"хостинг ответил {(int)response.StatusCode} {response.ReasonPhrase}";
    }

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        if (from < 0) return "";
        from += start.Length;
        var to = text.IndexOf(end, from, StringComparison.Ordinal);
        return to < 0 ? "" : text[from..to];
    }

    /// <summary>Тип содержимого по расширению — чтобы pdf с хостинга открывался в браузере телефона,
    /// а не скачивался файлом (ровно то, ради чего наклейку с QR и печатают).</summary>
    public static string ContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".doc" => "application/msword",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".txt" => "text/plain; charset=utf-8",
        ".zip" => "application/zip",
        _ => "application/octet-stream",
    };
}
