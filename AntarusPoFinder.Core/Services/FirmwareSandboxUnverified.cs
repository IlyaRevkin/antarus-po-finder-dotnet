using System;
using System.Collections.Generic;
using System.Linq;

namespace AntarusPoFinder.Core.Services;

/// <summary>Найденная в копии версия с неподтверждённым статусом; это не рабочая запись БД.</summary>
public sealed record FirmwareSandboxUnverified(string Group, string Subtype, string Controller,
    string Version, string Folder, string Filename, string Description, string Tags, bool IsOpc, string Reason)
{
    public static IReadOnlyList<FirmwareSandboxUnverified> Search(IEnumerable<FirmwareSandboxUnverified> entries, string query)
    {
        var tokens = SearchService.Normalize(query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return entries.Where(e =>
        {
            var searchable = SearchService.Normalize(string.Join(" ", e.Group, e.Subtype, e.Controller,
                e.Version, e.Folder, e.Filename, e.Description, e.Tags));
            return tokens.All(searchable.Contains);
        }).ToArray();
    }
}
