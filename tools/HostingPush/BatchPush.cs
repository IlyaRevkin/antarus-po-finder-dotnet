using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

internal sealed class BatchPush(S3Settings settings, string root, bool dry)
{
    private readonly S3Client _client = new();
    private readonly InstructionPublisher _publisher = new(settings)
    {
        Mode = dry ? InstructionPublisher.WriteMode.Preview : InstructionPublisher.WriteMode.CreateOnly
    };
    private readonly Dictionary<string, string> _sources = new(StringComparer.Ordinal);
    private int _versions, _published, _planned, _skipped, _failed;

    public int Run()
    {
        Console.WriteLine(dry ? "Предварительная проверка без записи" : "Добавление отсутствующих инструкций");
        Visit(Path.Combine(root, HierarchyService.FolderPo), 0);
        Console.WriteLine($"Версий: {_versions}, выложено: {_published}, к выкладке: {_planned}, " +
            $"пропущено: {_skipped}, отказов: {_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private void Visit(string path, int depth)
    {
        try
        {
            // Ссылки на каталоги могут замкнуть обход или вывести его за пределы ПО.
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            {
                Skip(path, "ссылка на каталог");
                return;
            }
            var name = Path.GetFileName(path);
            if (depth >= 3 && FwVersionNumber.Parse(name) is not null)
            {
                _versions++;
                ProcessVersion(path);
                return;
            }
            if ((VersionLayout.IsVersionOwnFolder(name) && !name.Equals(HierarchyFolders.Opc, StringComparison.OrdinalIgnoreCase))
                || name.Equals(VersionLayout.ReplacedFolderName, StringComparison.OrdinalIgnoreCase)
                || name.Equals(VersionLayout.ExtrasFolderName, StringComparison.OrdinalIgnoreCase)) return;
            foreach (var child in Directory.GetDirectories(path)) Visit(child, depth + 1);
        }
        catch (Exception ex) { Fail(path, ex.Message); }
    }

    private void ProcessVersion(string version)
    {
        var found = false;
        var controller = VersionLayout.ControllerFolderOf(version);
        foreach (var folder in VersionLayout.SlotReadFolders(version, controller, HierarchyFolders.Instructions))
        {
            try
            {
                if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                {
                    Fail(version, $"ссылка на каталог {folder}");
                    found = true;
                    continue;
                }
                // Только непосредственные документы. Вложенные папки могут содержать архив редакций.
                foreach (var file in Directory.GetFiles(folder))
                {
                    if (!Path.GetExtension(file).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                        && !InstructionHtmlPolicy.IsHtml(file)) continue;
                    found = true;
                    try { ProcessFile(version, file); }
                    catch (Exception ex) { Fail(file, ex.Message); }
                }
            }
            catch (Exception ex) { Fail(version, ex.Message); found = true; }
        }
        if (!found) Skip(version, "нет PDF или HTML");
    }

    private void ProcessFile(string version, string file)
    {
        var path = $"{version} | {Path.GetRelativePath(version, file)}";
        var key = _publisher.KeyOf(file, root);
        if (key is null) { Fail(path, "не удалось определить ключ"); return; }
        // Общий документ контроллера встречается у нескольких версий. Совпадение
        // ключей разных файлов после транслитерации требует решения человека.
        if (_sources.TryGetValue(key, out var source))
        {
            if (source == file) Skip(path, "общая инструкция уже учтена");
            else Fail(path, $"ключ {key} совпал с ключом {source}");
            return;
        }
        _sources.Add(key, file);
        var presence = _client.HeadAsync(settings, key).GetAwaiter().GetResult();
        if (!presence.Ok) { Fail(path, $"не удалось проверить {key}: {presence.Error}"); return; }
        if (presence.Exists) { Skip(path, $"уже есть {key}"); return; }

        var warnings = new List<string>();
        var url = _publisher.Publish(file, file, root, warnings);
        var details = string.Join(" | ", warnings);
        if (url is null) { Fail(path, details.Length == 0 ? "выкладка не выполнена" : details); return; }
        if (dry) _planned++;
        else _published++;
        Console.WriteLine($"{path} | {(dry ? "к выкладке" : "выложено")} | при проверке отсутствовал ключ {key}" +
            (details.Length == 0 ? "" : $" | {details}"));
    }

    private void Skip(string path, string reason)
    {
        _skipped++;
        Console.WriteLine($"{path} | пропущено | {reason}");
    }

    private void Fail(string path, string reason)
    {
        _failed++;
        Console.WriteLine($"{path} | отказ | {reason}");
    }
}
