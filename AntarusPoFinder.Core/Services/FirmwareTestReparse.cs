using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AntarusPoFinder.Core.Services;

/// <summary>Только обычный файл Windows Data Deduplication допускается как reparse point.
/// Все каталоги-ссылки, неизвестные теги и ошибки запроса остаются запрещены.</summary>
public static class FirmwareTestReparse
{
    private const uint DedupTag = 0x80000013;
    private const uint ShareReadWriteDelete = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;
    private const uint ReadAttributes = 0x80;
    private const uint OpenReparsePoint = 0x00200000 | 0x02000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo { public uint Attributes; public uint ReparseTag; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
        IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out AttributeTagInfo information, uint size);

    public static bool SafeEntry(string path, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) == 0) return true;
        if ((attributes & FileAttributes.Directory) != 0 || !OperatingSystem.IsWindows()) return false;
        try
        {
            using var handle = CreateFileW(path, ReadAttributes, ShareReadWriteDelete, IntPtr.Zero,
                OpenExisting, OpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 9, out var info,
                    (uint)Marshal.SizeOf<AttributeTagInfo>())) return false;
            return IsSafeDedupTag(info.Attributes, info.ReparseTag);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        { return false; }
    }

    internal static bool IsSafeDedupTag(uint attributes, uint tag) =>
        (attributes & (uint)FileAttributes.Directory) == 0 &&
        (attributes & (uint)FileAttributes.ReparsePoint) != 0 && tag == DedupTag;

    public static bool SafeDirectoryChain(string path)
    {
        try
        {
            for (var item = new DirectoryInfo(Path.GetFullPath(path)); item is not null; item = item.Parent)
                if (!SafeEntry(item.FullName, item.Attributes)) return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { return false; }
    }
}
