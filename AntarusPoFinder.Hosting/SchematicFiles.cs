using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Services;

internal static class SchematicFiles
{
    internal static string ResolveRoot(string root)
    {
        using (var rootHandle = CreateFileW(root, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
            return rootHandle.IsInvalid ? throw new IOException("Корень схем недоступен.") : FinalPath(rootHandle) ?? throw new IOException("Не удалось определить конечный путь папки схем.");
    }

    public static bool IsSafePath(string root, string file, bool checkDefaultExtension = true)
    {
        try
        {
            var basePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var full = Path.GetFullPath(file);
            if (!full.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
            var current = basePath;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            foreach (var segment in Path.GetRelativePath(basePath, full).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, segment);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 &&
                    (!string.Equals(current, full, StringComparison.OrdinalIgnoreCase) || !IsDeduplicatedFile(current))) return false;
            }
            return File.Exists(full) && (!checkDefaultExtension || SchematicService.SchematicExtensions.Contains(Path.GetExtension(full), StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }
    internal static (string ContentType, string Disposition) FileHeaders(string file)
    {
        var type = BrowserContentType(file);
        return (type ?? "application/octet-stream", (type is null ? "attachment" : "inline") +
            "; filename*=UTF-8''" + Uri.EscapeDataString(Path.GetFileName(file)));
    }

    internal static string? BrowserContentType(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf", ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif", ".bmp" => "image/bmp", _ => null
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindData
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint SizeHigh, SizeLow, ReparseTag, Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternateName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileW(string path, out FindData data);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindClose(IntPtr handle);

    private static bool IsDeduplicatedFile(string path)
    {
        var handle = FindFirstFileW(path, out var data);
        if (handle == new IntPtr(-1)) return false;
        try { return (data.Attributes & (uint)FileAttributes.Directory) == 0 && data.ReparseTag == 0x80000013; }
        finally { FindClose(handle); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    private static string? FinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(32768);
        var count = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        return count == 0 || count >= buffer.Capacity ? null : buffer.ToString();
    }

    // Validate the opened handle, not merely the pathname checked before opening.
    internal static FileStream? OpenVerifiedFile(string root, string file, string? expectedRoot = null)
    {
        try
        {
            using var rootHandle = CreateFileW(root, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
            if (rootHandle.IsInvalid) return null;
            var finalRoot = FinalPath(rootHandle);
            if (finalRoot is null || (expectedRoot is not null && !string.Equals(finalRoot, expectedRoot, StringComparison.OrdinalIgnoreCase))) return null;
            var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            var finalFile = FinalPath(stream.SafeFileHandle);
            if (finalFile is not null && finalFile.StartsWith(Path.TrimEndingDirectorySeparator(finalRoot) + "\\", StringComparison.OrdinalIgnoreCase))
                return stream;
            stream.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
}
