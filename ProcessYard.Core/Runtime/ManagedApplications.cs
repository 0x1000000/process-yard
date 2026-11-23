namespace ProcessYard.Core.Runtime;

public sealed class ManagedApplications(CatalogStore catalog, RuntimeManager? runtime)
{
    public static object SelectionKey(Group group) => CatalogGroupIdentity.Get(group);

    public static object SelectionKey(Entry entry) => CatalogEntryIdentity.Get(entry);

    public event Action? CatalogChanged
    {
        add => catalog.Committed += value;
        remove => catalog.Committed -= value;
    }

    public ManagedApplicationRow[] List() => this.List(catalog.Current);

    public ManagedApplicationRow[] List(Catalog snapshot)
    {
        var entries = snapshot.Applications.ToDictionary(static entry => entry.Id, StringComparer.OrdinalIgnoreCase);
        return snapshot.Applications.Select(entry => Resolve(entry, entries)).ToArray();
    }

    public ManagedApplicationRow? Get(string? id)
    {
        var entries = catalog.Current.Applications;
        var occurrence = entries.FirstOrDefault(entry => StringComparer.OrdinalIgnoreCase.Equals(entry.Id, id));
        return occurrence is null
            ? null
            : new(
                occurrence,
                occurrence.TargetId is { } targetId
                    ? entries.First(entry => StringComparer.OrdinalIgnoreCase.Equals(entry.Id, targetId))
                    : occurrence
            );
    }

    public RunSnapshot? ReadRuntime(string id, bool includeDetails = false)
        => includeDetails ? runtime?.Describe(id) : runtime?.Get(id);

    /// <summary>Waits for the next application status change. Start waiting before reading snapshots to avoid missing updates.</summary>
    public Task WaitForRuntimeChangeAsync(CancellationToken cancellationToken)
        => runtime?.WaitForRuntimeChangeAsync(cancellationToken) ?? Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

    private static ManagedApplicationRow Resolve(Entry entry, Dictionary<string, Entry> entries)
        => new(entry, entry.TargetId is { } id ? entries[id] : entry);
}