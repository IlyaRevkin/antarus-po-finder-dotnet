using System;
using System.IO;

namespace AntarusPoFinder.Core.Services;

/// <summary>Copies a test version to a unique local directory; never writes to the source tree or the working cache.</summary>
public static class FirmwareTestCache
{
    public sealed record Copy(string VersionFolder, string SelectedFile);

    public static Copy Create(FirmwareTestIndex index, FirmwareTestIndex.Row row, string localCacheRoot)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(row);
        if (index.IsPartial) throw new IOException("Неполный просмотр: копирование файлов отключено.");
        var source = index.ExistingFolder(row) ?? throw new IOException("Тестовая папка недоступна или содержит ссылку.");
        var selectedFile = index.ExistingFile(row) ?? throw new IOException("Файл прошивки недоступен или содержит ссылку.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localCacheRoot));
        if (new Uri(root).IsUnc) throw new IOException("Тестовый кэш должен находиться на локальном диске.");
        var drive = Path.GetPathRoot(root);
        if (string.IsNullOrEmpty(drive) || new DriveInfo(drive).DriveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory)
            throw new IOException("Тестовый кэш должен находиться на доступном локальном диске.");
        var testRoot = Path.TrimEndingDirectorySeparator(index.Folder);
        if (IsInside(root, testRoot) || IsInside(testRoot, root) || string.Equals(root, testRoot, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Тестовый кэш должен находиться отдельно от папки ПО.");
        for (var item = new DirectoryInfo(root); item is not null; item = item.Parent)
            if (item.Exists && (item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Путь тестового кэша содержит ссылку.");
        Directory.CreateDirectory(root);
        for (var item = new DirectoryInfo(root); item is not null; item = item.Parent)
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Путь тестового кэша содержит ссылку.");
        var id = Guid.NewGuid().ToString("N");
        var partial = Path.Combine(root, id + ".partial");
        var destination = Path.Combine(root, id);
        Directory.CreateDirectory(partial);
        CopyDirectory(index, source, partial);
        var relativeFile = Path.GetRelativePath(source, selectedFile);
        var copiedFile = Path.GetFullPath(Path.Combine(partial, relativeFile));
        if (!IsInside(copiedFile, partial) || !File.Exists(copiedFile))
            throw new IOException("Файл не попал в локальную копию.");
        Directory.Move(partial, destination);
        return new(destination, Path.Combine(destination, relativeFile));
    }

    private static void CopyDirectory(FirmwareTestIndex index, string source, string destination)
    {
        if (index.ExistingFolder(new FirmwareTestIndex.Row("", "", "", "", source, "", "", "", false)) is null)
            throw new IOException("Исходный каталог недоступен или содержит ссылку.");
        foreach (var path in Directory.EnumerateFileSystemEntries(source))
        {
            var attrs = File.GetAttributes(path);
            if (!FirmwareTestReparse.SafeEntry(path, attrs)) throw new IOException("Тестовая папка содержит ссылку: " + path);
            var target = Path.Combine(destination, Path.GetFileName(path));
            if ((attrs & FileAttributes.Directory) != 0)
            {
                Directory.CreateDirectory(target);
                CopyDirectory(index, path, target);
            }
            else File.Copy(path, target, overwrite: false);
        }
    }

    private static bool IsInside(string path, string folder) => path.StartsWith(
        Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
