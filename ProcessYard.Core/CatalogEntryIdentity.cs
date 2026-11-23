using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace ProcessYard.Core;

internal static class CatalogEntryIdentity
{
    private static readonly ConditionalWeakTable<Entry, string> Keys = new();

    internal static string Get(Entry entry) => Keys.GetValue(entry, static _ => Guid.NewGuid().ToString("N"));

    internal static Entry Create(Entry entry)
    {
        var copy = entry with { };
        _ = Get(copy);
        return copy;
    }

    internal static Entry Preserve(Entry previous, Entry replacement)
    {
        var copy = replacement with { };
        Keys.Add(copy, Get(previous));
        return copy;
    }

    internal static Catalog Preserve(Catalog previous, Catalog candidate)
    {
        var existing = previous.Applications.ToDictionary(static entry => entry.Id, StringComparer.OrdinalIgnoreCase);
        return candidate with
        {
            Applications = candidate.Applications.Select(entry
                    => !Keys.TryGetValue(entry, out _) && existing.TryGetValue(entry.Id, out var original)
                        ? Preserve(original, entry)
                        : entry
                )
                .ToImmutableArray()
        };
    }
}