using System;
using System.IO;
using AntarusPoFinder.Core.Data;

namespace AntarusPoFinder.Core.Services;

/// <summary>Добавить новую редакцию только в локальный тестовый профиль, не изменяя прежние файлы.</summary>
public static class InstructionSandboxAttach
{
    public static string Attach(Database db, int versionId, InstructionDraft draft, string versionFolder)
    {
        if (Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX") != "1")
            throw new InvalidOperationException("Действие доступно только в отдельном тестовом профиле.");
        var source = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SOURCE");
        var appData = Environment.GetEnvironmentVariable("ANTARUS_TEST_APPDATA");
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(appData)) throw new InvalidOperationException("Пути тестового профиля не заданы.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appData));
        var version = Path.TrimEndingDirectorySeparator(Path.GetFullPath(versionFolder));
        var record = db.GetFwVersionById(versionId) ?? throw new InvalidOperationException("Версия не найдена в тестовой базе.");
        if (string.IsNullOrWhiteSpace(record.DiskPath) || !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(record.DiskPath)), version, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Папка не соответствует выбранной версии.");
        if (root.StartsWith(@"\\", StringComparison.Ordinal) || profile.StartsWith(@"\\", StringComparison.Ordinal) ||
            !Within(root, version) || !Within(profile, Path.GetFullPath(db.DataSourcePath)))
            throw new InvalidOperationException("Версия или база находятся за пределами локального тестового профиля.");
        if (!Directory.Exists(root) || !Directory.Exists(profile) || !Directory.Exists(version)) throw new DirectoryNotFoundException("Тестовая папка недоступна.");
        RejectLinks(root); RejectLinks(profile); RejectLinks(version);
        var folder = Path.Combine(version, "Инструкция");
        if (Directory.Exists(folder)) RejectLinks(folder); else Directory.CreateDirectory(folder);
        RejectLinks(folder);
        // Время закрепляется в имени файла и, следовательно, в публичном адресе PDF. Случайный
        // суффикс исключает совпадение при одновременных публикациях даже на разных машинах.
        var path = Path.Combine(folder, "инструкция-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", System.Globalization.CultureInfo.InvariantCulture)
            + "-" + Guid.NewGuid().ToString("N") + ".docx");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) InstructionDraftDocx.Write(stream, draft);
        db.UpdateFwVersionAttachments(versionId, instructionsPath: path);
        return path;
    }
    private static bool Within(string root, string path) => path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static void RejectLinks(string path)
    {
        var full = Path.GetFullPath(path); var prefix = Path.GetPathRoot(full) ?? throw new InvalidOperationException("Некорректный путь.");
        foreach (var segment in full[prefix.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            prefix = Path.Combine(prefix, segment);
            if ((File.GetAttributes(prefix) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Тестовый путь содержит ссылку.");
        }
    }
}
