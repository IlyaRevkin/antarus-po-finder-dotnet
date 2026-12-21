using System.Diagnostics;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Loader;
using AntarusPoFinder.Core.Services;

internal sealed class Backfill(string tree, IFirmwareLoaderBackend? backend, int limit, Action<string> write)
{
    private int _versions, _selected, _built, _skipped, _manual, _failed, _scanErrors;
    private bool _unavailable;
    private static readonly IProgress<LoaderProgress> Progress = new Progress<LoaderProgress>();

    public async Task<int> RunAsync()
    {
        await VisitAsync(tree, 0);
        var stop = _unavailable ? " Среда сборки недоступна, прогон остановлен."
            : _selected == limit ? " Достигнут лимит." : "";
        write($"Итог: версий {_versions}, " +
              $"отобрано {_selected}, собрано {_built}, пропущено {_skipped} (вручную {_manual}), " +
              $"отказов {_failed}, ошибок обхода {_scanErrors}.{stop}");
        return _failed + _scanErrors == 0 ? 0 : 1;
    }

    private async Task VisitAsync(string path, int depth)
    {
        var clock = Stopwatch.StartNew();
        var name = Path.GetFileName(path);
        var opc = name.Equals(HierarchyFolders.Opc, StringComparison.OrdinalIgnoreCase);
        if (!opc && (VersionLayout.IsVersionOwnFolder(name)
            || name.Equals(VersionLayout.ReplacedFolderName, StringComparison.OrdinalIgnoreCase)
            || name.Equals(VersionLayout.ExtrasFolderName, StringComparison.OrdinalIgnoreCase))) return;

        string[] children;
        bool version;
        try
        {
            // Ссылки могут вывести запись за пределы выбранного дерева.
            RequireRealPath(path);
            var inOpc = depth >= 3 && string.Equals(Path.GetFileName(Path.GetDirectoryName(path)),
                HierarchyFolders.Opc, StringComparison.OrdinalIgnoreCase);
            version = depth >= 3 && (FwVersionNumber.Parse(name) is not null || inOpc);
            children = version ? [] : Directory.GetDirectories(path);
            // Имя папки бывает нестандартным. Признак новой раскладки позволяет увидеть
            // и такие версии, не спускаясь в проекты и исполнения внутри прошивки.
            version |= depth >= 3 && children.Contains(VersionLayout.FirmwareFolder(path), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _scanErrors++;
            Row(path, "?", "отказ", $"ошибка обхода: {ex.Message}", clock);
            return;
        }

        if (version)
        {
            await ProcessAsync(path, clock);
            return;
        }
        // При одинаковом дереве пробная партия должна совпасть с показанной в --dry.
        foreach (var child in children.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (_unavailable || _selected >= limit) break;
            await VisitAsync(child, depth + 1);
        }
    }

    private async Task ProcessAsync(string path, Stopwatch clock)
    {
        _versions++;
        var model = "?";
        string action, reason;
        try
        {
            model = Controller(path);
            (action, reason) = await EvaluateAsync(path, model);
        }
        catch (Exception ex)
        {
            (action, reason) = ("отказ", ex.Message);
        }
        switch (action)
        {
            case "собрано": _built++; break;
            case "отказ": _failed++; break;
            case "пропущено": _skipped++; break;
        }
        Row(path, model, action, reason, clock);
    }

    private string Controller(string path)
    {
        // У подтипа «—» нет отдельной папки. У новой ОПЦ между контроллером и
        // заявкой есть ещё один уровень, у старой ОПЦ контроллера может не быть.
        var parts = Path.GetRelativePath(tree, path).Split(Path.DirectorySeparatorChar);
        var index = parts.Length - 2;
        if (parts[index].Equals(HierarchyFolders.Opc, StringComparison.OrdinalIgnoreCase)) index--;
        if (index is not (1 or 2)) return "?";
        var model = parts[index].ToUpperInvariant();
        if (parts.Take(index).Any(p => IsSupported(p.ToUpperInvariant()) || IsExcluded(p.ToUpperInvariant())))
            return "?";
        return model;
    }

    private static bool IsSupported(string model) => model is "PIXEL2" or "SMH4" or "SMH5";

    private static bool IsExcluded(string model) =>
        model is "KINCO" or "SIEMENS" or "ОВЕН" || model.StartsWith("ОВЕН ", StringComparison.Ordinal);

    private async Task<(string Action, string Reason)> EvaluateAsync(string path, string model)
    {
        if (IsExcluded(model))
            return ("пропущено", "для контроллера LFS не используется");

        // Проверяем обе раскладки вместе. Рекурсивный поиск мог бы подобрать
        // исходник отдельного исполнения или архив заменённых файлов.
        var sources = new List<string>();
        string? existing = null;
        var folders = VersionLayout.FirmwareFolders(path);
        // При ошибке доступа Directory.Exists может вернуть false. В этом случае
        // нельзя молча перейти на старую раскладку и собрать второй LFS в корне.
        if (folders.Count == 1 && Directory.EnumerateDirectories(path)
            .Contains(VersionLayout.FirmwareFolder(path), StringComparer.OrdinalIgnoreCase))
            throw new IOException("Не удалось проверить папку прошивки.");
        foreach (var folder in folders)
        {
            RequireRealPath(folder);
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var ext = Path.GetExtension(file);
                if (ext.Equals(LoaderFiles.PslExtension, StringComparison.OrdinalIgnoreCase)) sources.Add(file);
                if (ext.Equals(LoaderFiles.LfsExtension, StringComparison.OrdinalIgnoreCase)) existing = file;
            }
        }
        if (sources.Count > 1) return Manual($"найдено PSL: {sources.Count}");
        if (existing is not null) return ("пропущено", $"уже есть {existing}");
        if (sources.Count == 0) return ("пропущено", "нет PSL");
        if (!IsSupported(model))
            return Manual("нет однозначной поддерживаемой модели в пути");

        RequireRealPath(sources[0]);
        // Лимит расходуется на попытку, даже если проект не собрался.
        _selected++;
        if (backend is null) return ("к сборке", sources[0]);

        var publish = LfsPublisher.Plan(path, null) with { CreateOnly = true };
        if (publish.NetworkFolder != folders[0])
            throw new IOException("Папка прошивки изменилась во время проверки.");
        var plan = new LfsConversionPlan(sources[0], publish);
        LoaderWorkspace? workspace = null;
        try
        {
            var result = await LfsConversionService.BuildAndPublishAsync(backend, plan,
                ConfigService.LocalLoader, Path.GetFileName(path), Progress, CancellationToken.None,
                created => workspace = created);
            _unavailable = result.Status == LfsConversionStatus.Unavailable;
            var message = string.Join(" ", result.Warnings.Prepend(result.Message));
            return (result.Status == LfsConversionStatus.Built ? "собрано" : "отказ", message);
        }
        finally
        {
            // Иначе после большой партии на машине останутся сотни копий проектов.
            workspace?.Delete();
        }
    }

    private (string, string) Manual(string reason)
    {
        _manual++;
        return ("пропущено", $"нужно решение человека: {reason}");
    }

    private static void RequireRealPath(string path)
    {
        // Windows Server дедуплицирует файлы на диске прошивок: у них стоит ReparsePoint, хотя
        // это обычные файлы, а не ссылки, — в дереве таких тысячи. Грубая проверка по флагу
        // отбросила бы их все. SafeEntry пропускает только дедупликацию (тег 0x80000013) и
        // по-прежнему запрещает каталоги-ссылки и любые неизвестные теги.
        if (!FirmwareTestReparse.SafeEntry(path, File.GetAttributes(path)))
            throw new IOException($"ссылка: {path}");
    }

    private void Row(string path, string model, string action, string reason, Stopwatch clock) =>
        write($"{path} | {model} | {action} | {reason.ReplaceLineEndings(" ")} | {clock.Elapsed.TotalSeconds:F3} с");
}
