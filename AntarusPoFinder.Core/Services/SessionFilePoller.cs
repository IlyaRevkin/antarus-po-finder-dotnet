using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

/// <summary>Опрос только канала сеансов: метаданные каждый тик, содержимое — при изменении.
/// Чтение отделено от SQLite и UI, чтобы зависший сетевой диск не удерживал их ресурсы.</summary>
public sealed class SessionFilePoller
{
    public readonly record struct Stamp(DateTime LastWriteUtc, long Length);

    public static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(2);
    private readonly Func<string, Stamp?> _stat;
    private readonly Func<string, IReadOnlyList<AppSession>> _read;
    private readonly TimeSpan _budget;
    private readonly object _gate = new();
    private Task<IReadOnlyList<AppSession>?>? _pending;
    private string? _pendingPath;
    private string? _lastPath;
    private Stamp? _lastStamp;

    public SessionFilePoller(Func<string, IReadOnlyList<AppSession>> read,
        Func<string, Stamp?>? stat = null, TimeSpan? budget = null)
    {
        _read = read;
        _stat = stat ?? ReadStamp;
        _budget = budget ?? ReadBudget;
    }

    public async Task<IReadOnlyList<AppSession>?> PollAsync(string path)
    {
        Task<IReadOnlyList<AppSession>?> pending;
        string? pendingPath;
        lock (_gate)
        {
            // WaitAsync ограничивает ожидание вызывающего кода, но НЕ отменяет синхронный SMB.
            // Поэтому удерживаем единственного работника до реального окончания ввода-вывода:
            // недоступная шара не создаёт каждые 10 секунд новые зависшие задачи и потоки.
            // Даже stat/FileInfo выполняется там же; в UI нет сетевых вызовов. Ошибки здесь
            // молча повторяются следующим тиком, без засорения журнала. После таймаута ОС
            // работник освобождается, а опрос продолжает работу; сеть не обещает срок доставки.
            if (_pending is null)
            {
                _pendingPath = path;
                _pending = Task.Run(() => ReadChanged(path));
            }
            pending = _pending;
            pendingPath = _pendingPath;
        }

        try
        {
            var result = await pending.WaitAsync(_budget).ConfigureAwait(false);
            lock (_gate)
            {
                if (ReferenceEquals(_pending, pending)) _pending = null;
            }
            // Путь мог смениться в настройках, пока старая шара не отвечала.
            return string.Equals(path, pendingPath, StringComparison.OrdinalIgnoreCase) ? result : null;
        }
        catch (TimeoutException) { return null; }
    }

    private IReadOnlyList<AppSession>? ReadChanged(string path)
    {
        try
        {
            var stamp = _stat(path);
            if (stamp is null) { _lastStamp = null; return null; }
            if (string.Equals(path, _lastPath, StringComparison.OrdinalIgnoreCase) && stamp == _lastStamp)
                return null;

            var rows = _read(path);
            // Битый или недописанный файл бросает исключение из read и не попадает в кэш:
            // иначе окончание записи с теми же метаданными могло бы остаться незамеченным.
            _lastPath = path;
            _lastStamp = stamp;
            return rows;
        }
        catch { return null; }
    }

    private static Stamp? ReadStamp(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new Stamp(info.LastWriteTimeUtc, info.Length) : null;
    }
}
