using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace AntarusPoFinder.Core.Loader;

/// <summary>ОТПЕЧАТОК ТОГО, ЧТО РЕАЛЬНО УЕХАЛО В КОНТРОЛЛЕР.
///
/// <b>Зачем.</b> До сих пор журнал заливки называл только ИМЯ файла. Пока прошивки собирал один
/// человек, этого хватало: имя и версия однозначно задавали содержимое. Теперь владелец разрешил
/// наладчикам собирать LFS у себя на машине — значит штатно возможно, что из одного .psl получились
/// два разных .lfs, и они уехали в два разных шкафа под одинаковым именем и одинаковой версией.
/// Вопрос «почему два шкафа ведут себя по-разному, хотя версия одна» без хеша не имеет ответа
/// вообще: сравнивать нечего, файлы в рабочих областях давно убраны.
///
/// <b>Почему хеш считается от копии в рабочей папке, а не от источника на диске.</b> В ПЛК уходит
/// именно копия (см. <see cref="LoaderWorkspace.Import"/>), и ради этого она там и заводится. Хеш
/// источника отвечал бы на другой вопрос — «что лежало на шаре», — а разбирать потом надо то, что
/// действительно отправили.
///
/// <b>Почему отказ подсчёта не срывает заливку.</b> Это НАБЛЮДЕНИЕ, а не допуск. Целостность копии
/// уже проверена побайтово при импорте; здесь мы только записываем, что именно получилось. Файл
/// занят антивирусом или отвалился диск — наладчик у шкафа всё равно должен залить прошивку, а в
/// журнал ложится честное «посчитать не удалось».
///
/// <b>Почему в строке нет полного пути.</b> Журнал уезжает в хранилище и попадает в тикеты, а путь
/// рабочей области содержит имя учётной записи Windows. Имени файла, длины и хеша достаточно, чтобы
/// сличить две заливки между собой.</summary>
public sealed record DeployFingerprint
{
    /// <summary>Имя файла без пути — ровно то, что можно показать человеку.</summary>
    public string FileName { get; init; } = "";

    /// <summary>Длина в байтах; отрицательная, если узнать не удалось.</summary>
    public long Length { get; init; } = -1;

    /// <summary>SHA-256 строчными шестнадцатеричными цифрами либо null, если посчитать не вышло.</summary>
    public string? Sha256 { get; init; }

    /// <summary>Почему не посчитали. Короткая причина без пути и без учётных данных.</summary>
    public string? Problem { get; init; }

    public bool Ok => Sha256 is not null;

    /// <summary>Строка журнала операции. Первая половина разбора «почему два шкафа разные»
    /// начинается отсюда, поэтому строка самодостаточна: имя, длина, хеш.</summary>
    public string LogLine => Describe("Ушло в ПЛК");

    /// <summary>Та же строка, но с явным указанием, ЧЕЙ это отпечаток. Из .psl Loader собирает
    /// .lfs и грузит в контроллер именно его, поэтому «исходник» и «ушло в ПЛК» — разные файлы с
    /// разными хешами, и путать их в журнале нельзя: на этом и строится весь разбор.</summary>
    public string Describe(string what) => Ok
        ? $"{what}: {FileName}, {FormatLength(Length)}, SHA-256 {Sha256}."
        : $"{what}: {FileName} — SHA-256 посчитать не удалось ({Problem}). "
          + "Заливка продолжается: это запись для разбора, а не допуск.";

    /// <summary>Короткое значение для машинного поля записи диагностики: либо хеш, либо пометка о
    /// неудаче. Пустым не бывает — пустое поле в разборе неотличимо от «старая версия программы».</summary>
    public string Short => Sha256 ?? ("не посчитан: " + (Problem ?? "причина неизвестна"));

    /// <summary>Посчитать отпечаток файла. НИКОГДА не бросает: любой сбой превращается в запись
    /// с <see cref="Problem"/>. Чтение идёт асинхронно и потоками — файл бывает в десятки мегабайт,
    /// а вызывают это из окна заливки, которое в этот момент обязано оставаться живым.</summary>
    public static async Task<DeployFingerprint> ComputeAsync(string? path, CancellationToken cancellationToken = default)
    {
        var name = SafeFileName(path);
        if (string.IsNullOrWhiteSpace(path))
            return new DeployFingerprint { FileName = name, Problem = "файл не указан" };

        try
        {
            var length = new FileInfo(path).Length;
            using var sha = SHA256.Create();
            // useAsync: true — файл может лежать на сетевом диске; синхронное чтение заняло бы
            // поток пула на всё время ожидания сети.
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 64 * 1024, useAsync: true);
            var hash = await sha.ComputeHashAsync(stream, cancellationToken).ConfigureAwait(false);
            return new DeployFingerprint { FileName = name, Length = length, Sha256 = Convert.ToHexString(hash).ToLowerInvariant() };
        }
        catch (OperationCanceledException)
        {
            // Отмену не глотаем: её ждёт тот, кто нажал «Остановить», и подменять её записью
            // «не удалось посчитать» значило бы врать про причину.
            throw;
        }
        catch (Exception ex)
        {
            return new DeployFingerprint { FileName = name, Problem = Scrub(ex.Message, path) };
        }
    }

    /// <summary>Причина отказа, пригодная для журнала: без полного пути (в нём имя учётной записи)
    /// и без учётных данных, если их туда занесло из сообщения Loader.</summary>
    private static string Scrub(string? message, string path)
    {
        var text = LoaderLogSanitizer.Clean(message).Replace("\r", " ").Replace("\n", " ").Trim();
        if (text.Length == 0) return "причина неизвестна";

        // Сообщения .NET про ввод-вывод почти всегда содержат путь целиком — вырезаем сначала его,
        // потом папку: иначе в хранилище уедет «C:\Users\<фамилия>\...».
        text = text.Replace(path, SafeFileName(path), StringComparison.OrdinalIgnoreCase);
        var dir = TryGetDirectory(path);
        if (dir is { Length: > 0 }) text = text.Replace(dir, "рабочая папка", StringComparison.OrdinalIgnoreCase);
        return text;
    }

    private static string SafeFileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "файл не выбран";
        try { return Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)); }
        catch (Exception) { return "файл"; }
    }

    private static string? TryGetDirectory(string path)
    {
        try { return Path.GetDirectoryName(path); }
        catch (Exception) { return null; }
    }

    /// <summary>«1 234 567 байт». Группы разделяются обычным пробелом, а не тем, что подставит
    /// текущая культура: запись читают в разборе и копируют в переписку, а неразрывный пробел из
    /// ru-RU там превращается в мусор.</summary>
    private static string FormatLength(long length) =>
        length < 0 ? "длина неизвестна" : length.ToString("#,0", CultureInfo.InvariantCulture).Replace(",", " ") + " байт";
}
