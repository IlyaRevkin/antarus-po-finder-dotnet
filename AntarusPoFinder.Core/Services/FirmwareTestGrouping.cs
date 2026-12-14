using System;
using System.Collections.Generic;
using System.Linq;

namespace AntarusPoFinder.Core.Services;

/// <summary>Группы для тестового просмотра. Группировка не выбирает текущую версию и не меняет статус.</summary>
public static class FirmwareTestGrouping
{
    public sealed record Group<T>(string Equipment, string Subtype, string Controller, bool IsOpc, IReadOnlyList<T> Versions);

    public static IReadOnlyList<Group<T>> Create<T>(IEnumerable<T> rows,
        Func<T, string> equipment, Func<T, string> subtype, Func<T, string> controller, Func<T, bool> isOpc)
    {
        static string Key(string value) => (value ?? "").Trim().ToUpperInvariant();
        return rows.GroupBy(row => (Key(equipment(row)), Key(subtype(row)), Key(controller(row)), isOpc(row)))
            .Select(g => {
                var first = g.First();
                return new Group<T>(equipment(first), subtype(first), controller(first), isOpc(first), g.ToArray());
            }).ToArray();
    }
}
