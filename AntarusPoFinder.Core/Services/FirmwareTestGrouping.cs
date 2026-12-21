using System;
using System.Collections.Generic;
using System.Linq;
using AntarusPoFinder.Core.Domain;
using System.IO;

namespace AntarusPoFinder.Core.Services;

/// <summary>Группы для тестового просмотра. Группировка не выбирает текущую версию и не меняет статус.</summary>
public static class FirmwareTestGrouping
{
    public sealed record Group<T>(string Equipment, string Subtype, string Controller, bool IsOpc, IReadOnlyList<T> Versions);

    public static IReadOnlyList<Group<T>> Create<T>(IEnumerable<T> rows,
        Func<T, string> equipment, Func<T, string> subtype, Func<T, string> controller, Func<T, bool> isOpc,
        Func<T, string>? opcIdentity = null)
    {
        static string Key(string value) => (value ?? "").Trim().ToUpperInvariant();
        return rows.GroupBy(row => (Key(equipment(row)), Key(subtype(row)), Key(controller(row)), isOpc(row),
                isOpc(row) ? Key(opcIdentity?.Invoke(row) ?? "") : ""))
            .Select(g => {
                var first = g.First();
                return new Group<T>(equipment(first), subtype(first), controller(first), isOpc(first), g.ToArray());
            }).ToArray();
    }

    /// <summary>Без полного совпадения маркеров разные шкафы нельзя объединять.</summary>
    public static string OpcIdentity(string folder, string filename)
    {
        var (request, serial) = OpcDetails(folder, filename);
        return string.IsNullOrEmpty(request) || string.IsNullOrEmpty(serial)
            ? "PATH:" + folder : $"REQUEST:{request}|SERIAL:{serial}";
    }

    public static (string Request, string Serial) OpcDetails(string folder, string filename)
    {
        var (folderRequest, folderSerial) = OpcLayout.ParseFolderName(Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        var (fileRequest, fileSerial) = FirmwareNaming.ParseOpcMarkers(filename);
        if ((!string.IsNullOrEmpty(folderRequest) && !string.IsNullOrEmpty(fileRequest) && !folderRequest.Equals(fileRequest, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(folderSerial) && !string.IsNullOrEmpty(fileSerial) && !folderSerial.Equals(fileSerial, StringComparison.OrdinalIgnoreCase)))
            return ("", "");
        var request = string.IsNullOrEmpty(folderRequest) ? fileRequest : folderRequest;
        var serial = string.IsNullOrEmpty(folderSerial) ? fileSerial : folderSerial;
        return (request, serial);
    }
}
