namespace AntarusPoFinder.Core.Services;

/// <summary>Обновление готово, но закрывать процесс сейчас опасно. Это отсрочка, а не ошибка
/// скачивания: автоматическая установка должна повториться после окончания работы с ПЛК.</summary>
public sealed class AppRestartDeferredException(string reason)
    : InvalidOperationException($"Перезапуск отложен — {reason}.")
{
    public string Reason { get; } = reason;
}

public static class AppRestartGuard
{
    /// <summary>Подготовка может ждать сеть, не мешая наладчику. Непосредственно перед установкой
    /// заново проверяем реестр и запрещаем старт новых операций до завершения передачи управления.</summary>
    public static async Task RunAsync<T>(LongOperationRegistry operations, Func<Task<T>> prepare, Action<T> restart)
    {
        if (operations.RestartBlockReason() is { } reason)
            throw new AppRestartDeferredException(reason);

        var prepared = await prepare();
        using var lease = operations.BeginRestart();
        restart(prepared);
    }
}
