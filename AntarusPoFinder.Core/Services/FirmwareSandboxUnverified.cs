using System;
using System.Collections.Generic;
using System.Linq;

namespace AntarusPoFinder.Core.Services;

/// <summary>Найденная в копии версия с неподтверждённым статусом; это не рабочая запись БД.</summary>
public sealed record FirmwareSandboxUnverified(string Group, string Subtype, string Controller,
    string Version, string Folder, string Filename, string Description, string Tags, bool IsOpc, string Reason)
{
    /// <summary>Подтверждённая запись скрыта из обычного поиска из-за другой непроверенной
    /// версии той же линии. Её можно показать только для обзора, без действий.</summary>
    public bool DisplayOnly { get; init; }
    /// <summary>Активный вариант скрыт, потому что в этой линии вручную выбрана текущей
    /// выключенная версия; показывается только как предупреждение, без действий.</summary>
    public bool DisabledCurrent { get; init; }
    public static IReadOnlyList<FirmwareSandboxUnverified> Search(IEnumerable<FirmwareSandboxUnverified> entries, string query,
        bool exact = false, bool hasFilters = false)
    {
        // Нет достоверных атрибутов для применения фильтров к неподтверждённым карточкам.
        if (exact || hasFilters) return Array.Empty<FirmwareSandboxUnverified>();
        var tokens = SearchService.Normalize(query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return entries.Where(e =>
        {
            var searchable = SearchService.Normalize(string.Join(" ", e.Group, e.Subtype, e.Controller,
                e.Version, e.Folder, e.Filename, e.Description, e.Tags));
            return tokens.All(searchable.Contains);
        }).ToArray();
    }
}
