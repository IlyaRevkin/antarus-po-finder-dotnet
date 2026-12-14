using System;
using System.IO;
using System.Text;
using System.Security.Cryptography;

namespace AntarusPoFinder.Core.Services;

public static class FirmwareSandboxIdentity
{
    /// <summary>Отдельный ID для тестовой копии, когда исходная запись не подтверждена.
    /// Не является идентификатором рабочей прошивки и не переносится в общую базу.</summary>
    public static string SandboxId(string root, string folder, bool isOpc, string execution, string config)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(folder))
            throw new ArgumentException("Не указан путь тестовой версии.");
        var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var folderPath = Path.GetFullPath(folder);
        var relative = Path.GetRelativePath(rootPath, folderPath);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Версия находится вне тестовой папки.");
        var identity = string.Join("\n", "finder-sandbox-firmware-v1", relative.Replace('\\', '/').Normalize().ToUpperInvariant(),
            isOpc ? "opc" : "firmware", (execution ?? "").Trim().Normalize().ToUpperInvariant(),
            (config ?? "").Trim().Normalize().ToUpperInvariant());
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return new Guid(hash.AsSpan(0, 16)).ToString();
    }

}
