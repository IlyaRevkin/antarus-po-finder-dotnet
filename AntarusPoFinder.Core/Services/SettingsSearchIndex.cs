namespace AntarusPoFinder.Core.Services;

/// <summary>A caption collected by the UI. No control values or role state are stored here.</summary>
public sealed record SettingsSearchEntry(string Id, string TabId, string TabTitle, string Caption)
{
    public string DisplayText => $"{TabTitle} → {Caption}";
}

/// <summary>Immutable caption index; access is evaluated anew for every query.</summary>
public sealed class SettingsSearchIndex
{
    private sealed record IndexedEntry(SettingsSearchEntry Entry, string Title, string Caption);
    private readonly IndexedEntry[] _entries;

    public SettingsSearchIndex(IEnumerable<SettingsSearchEntry> entries) =>
        _entries = entries.Where(entry => !string.IsNullOrWhiteSpace(entry.Caption))
            .Select(entry => new IndexedEntry(entry, Normalize(entry.TabTitle), Normalize(entry.Caption)))
            .ToArray();

    public IReadOnlyList<SettingsSearchEntry> Search(string? query, Func<string, bool> canAccessTab)
    {
        var term = Normalize(query);
        if (term.Length == 0) return Array.Empty<SettingsSearchEntry>();

        return _entries.Where(item => canAccessTab(item.Entry.TabId)
                && (item.Caption.Contains(term, StringComparison.Ordinal) || item.Title.Contains(term, StringComparison.Ordinal)))
            .OrderBy(item => item.Caption == term ? 0 : item.Caption.Contains(term, StringComparison.Ordinal) ? 1 : 2)
            .ThenBy(item => item.Title, StringComparer.Ordinal)
            .ThenBy(item => item.Caption, StringComparer.Ordinal)
            .ThenBy(item => item.Entry.TabTitle, StringComparer.Ordinal)
            .ThenBy(item => item.Entry.Caption, StringComparer.Ordinal)
            .ThenBy(item => item.Entry.TabId, StringComparer.Ordinal)
            .ThenBy(item => item.Entry.Id, StringComparer.Ordinal)
            .Select(item => item.Entry).ToArray();
    }

    // Ordinal Unicode casing handles both alphabets independently of the current culture.
    private static string Normalize(string? text) =>
        string.Join(" ", (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToUpperInvariant().Replace('Ё', 'Е');
}
