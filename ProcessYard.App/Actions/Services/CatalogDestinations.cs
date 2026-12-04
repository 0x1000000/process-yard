using ProcessYard.Core;

namespace ProcessYard.App.Actions.Services;

internal static class CatalogDestinations
{
    public static IReadOnlyList<(string? Id, string Label)> ForMove(
        CatalogStore store,
        Entry entry,
        Catalog document,
        string rootLabel)
    {
        var parentId = entry.GroupBehavior?.GroupId;
        var destinations = document.Groups.Where(group => !StringComparer.OrdinalIgnoreCase.Equals(group.Id, parentId))
            .Select(ToDestination)
            .ToList();
        // Moves stay in the document that defines the entry.
        if (parentId is not null && store.GetGroupFile(entry.Id) is null)
        {
            destinations.Insert(0, (null, rootLabel));
        }

        return destinations;
    }

    public static IReadOnlyList<(string? Id, string Label)> ForCopy(CatalogStore store, Entry entry, string rootLabel)
    {
        var targetSource = entry.TargetId is { } targetId ? store.GetGroupFile(targetId) : null;
        var destinations = store.Current.Groups
            .Where(group => entry.TargetId is null || store.GetGroupFile(group.Id)?.RegistrationId == targetSource?.RegistrationId
            )
            .Select(ToDestination)
            .ToList();
        if (targetSource is null)
        {
            destinations.Insert(0, (null, rootLabel));
        }

        return destinations;
    }

    private static (string? Id, string Label) ToDestination(Group group)
        => (group.Id, $"{group.Name} ({CatalogIds.Local(group.Id)})");
}