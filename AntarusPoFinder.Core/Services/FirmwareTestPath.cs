using System;
using System.IO;
using System.Linq;

namespace AntarusPoFinder.Core.Services;

/// <summary>Строгое сопоставление пути прошивки с отдельным тестовым деревом ПО.</summary>
public static class FirmwareTestPath
{
    /// <summary>Возвращает только реально существующий путь внутри выбранной папки ПО.
    /// При неизвестном формате пути, попытке выхода за папку или отсутствии файла возвращает null.</summary>
    public static string? ExistingPath(string testPoFolder, string storedPath)
    {
        if (string.IsNullOrWhiteSpace(testPoFolder) || string.IsNullOrWhiteSpace(storedPath)) return null;
        try
        {
            var root = Path.GetFullPath(testPoFolder);
            if (!FirmwareTestReparse.SafeDirectoryChain(root)) return null;
            if (!string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(root)), "ПО", StringComparison.OrdinalIgnoreCase))
                return null;
            var parts = storedPath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            var anchor = Array.FindIndex(parts, p => string.Equals(p, "ПО", StringComparison.OrdinalIgnoreCase));
            if (anchor < 0 || anchor == parts.Length - 1) return null;
            var tail = parts.Skip(anchor + 1).ToArray();
            if (tail.Any(p => p == "." || p == ".." || p.Contains(':'))) return null;
            var candidate = Path.GetFullPath(Path.Combine(new[] { root }.Concat(tail).ToArray()));
            var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
            if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            // Ссылка внутри дерева могла бы увести обратно на рабочее ПО, несмотря на текстовый префикс.
            var current = root;
            foreach (var part in tail)
            {
                current = Path.Combine(current, part);
                if (!FirmwareTestReparse.SafeEntry(current, File.GetAttributes(current))) return null;
            }
            return candidate;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }
}
