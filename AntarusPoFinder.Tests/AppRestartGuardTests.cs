using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

public class AppRestartGuardTests
{
    [Theory]
    [InlineData(LongOperationKind.PlcDeploy)]
    [InlineData(LongOperationKind.LfsBuild)]
    [InlineData(LongOperationKind.DiskRebuild)]
    [InlineData(LongOperationKind.LegacyImport)]
    [InlineData(LongOperationKind.FirmwareReplace)]
    public async Task Операция_начавшаяся_при_скачивании_откладывает_перезапуск(LongOperationKind kind)
    {
        var registry = new LongOperationRegistry();
        var downloading = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = false;
        var install = AppRestartGuard.RunAsync(registry, () => downloading.Task, _ => restarted = true);

        Assert.True(registry.TryBegin(kind, "folder:A", "Работа с прошивкой", out var operation, out _));
        downloading.SetResult("готовый релиз");

        var ex = await Assert.ThrowsAsync<AppRestartDeferredException>(() => install);
        Assert.Contains(LongOperationRules.Caption(kind).ToLowerInvariant(), ex.Reason);
        Assert.False(restarted);
        Assert.True(registry.IsRunning(kind));

        operation!.Dispose();
        await AppRestartGuard.RunAsync(registry, () => Task.FromResult("готовый релиз"), _ => restarted = true);
        Assert.True(restarted);
    }

    [Fact]
    public async Task Начатая_заливка_не_даёт_даже_начать_подготовку_обновления()
    {
        var registry = new LongOperationRegistry();
        registry.TryBegin(LongOperationKind.PlcDeploy, "folder:A", "Заливка", out var operation, out _);
        using var lease = operation;
        var prepared = false;
        var restarted = false;

        await Assert.ThrowsAsync<AppRestartDeferredException>(() => AppRestartGuard.RunAsync(registry,
            () => { prepared = true; return Task.FromResult("релиз"); }, _ => restarted = true));

        Assert.False(prepared);
        Assert.False(restarted);
    }

    [Fact]
    public async Task Передача_управления_перезапуску_не_допускает_новую_заливку_и_вторую_установку()
    {
        var registry = new LongOperationRegistry();
        await AppRestartGuard.RunAsync(registry, () => Task.FromResult("релиз"), release =>
        {
            Assert.Equal("релиз", release);
            Assert.False(registry.TryBegin(LongOperationKind.PlcDeploy, "folder:A", "Заливка", out var lease, out var reason));
            Assert.Null(lease);
            Assert.Contains("перезапускается", reason);
            // Повторная установка тоже не должна успеть запустить вспомогательный скрипт.
            var second = AppRestartGuard.RunAsync(registry, () => Task.FromResult("другой"), _ => Assert.Fail("Повторный перезапуск"));
            Assert.True(second.IsFaulted);
            Assert.IsType<AppRestartDeferredException>(second.Exception!.InnerException);
        });
        Assert.Null(registry.RestartBlockReason());
    }

    [Fact]
    public async Task Ошибка_установки_освобождает_право_для_заливки_и_повтора()
    {
        var registry = new LongOperationRegistry();
        await Assert.ThrowsAsync<IOException>(() => AppRestartGuard.RunAsync(registry,
            () => Task.FromResult("релиз"), _ => throw new IOException("Нет прав на запись")));

        Assert.Null(registry.RestartBlockReason());
        Assert.True(registry.TryBegin(LongOperationKind.PlcDeploy, "folder:A", "Заливка", out var lease, out _));
        lease!.Dispose();
        await AppRestartGuard.RunAsync(registry, () => Task.FromResult("релиз"), _ => { });
    }

    [Fact]
    public async Task Ошибка_скачивания_не_перезапускает_и_не_блокирует_работу()
    {
        var registry = new LongOperationRegistry();
        var restarted = false;
        await Assert.ThrowsAsync<IOException>(() => AppRestartGuard.RunAsync(registry,
            () => Task.FromException<string>(new IOException("Обрыв чтения")), _ => restarted = true));

        Assert.False(restarted);
        Assert.Null(registry.RestartBlockReason());
    }

    [Theory]
    [InlineData(LongOperationKind.DiskCleanup)]
    [InlineData(LongOperationKind.DiskSnapshot)]
    public async Task Безопасная_фоновая_операция_не_задерживает_обновление(LongOperationKind kind)
    {
        var registry = new LongOperationRegistry();
        registry.TryBegin(kind, "", "Фоновая работа", out var operation, out _);
        using var lease = operation;
        var restarted = false;
        await AppRestartGuard.RunAsync(registry, () => Task.FromResult("релиз"), _ => restarted = true);
        Assert.True(restarted);
    }
}
