using System.Collections.Immutable;

namespace ProcessYard.Core;

public static class CatalogEdits
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    public static Catalog SaveEntry(Catalog catalog, Entry entry, string? replacingId = null)
    {
        if (replacingId is null)
        {
            return catalog with { Applications = catalog.Applications.Add(CatalogEntryIdentity.Create(entry)) };
        }

        var index = Find(catalog.Applications, item => item.Id, replacingId);
        var entries = catalog.Applications.SetItem(index, CatalogEntryIdentity.Preserve(catalog.Applications[index], entry));
        if (!string.Equals(replacingId, entry.Id, StringComparison.Ordinal))
        {
            entries = entries.Select(item => Ids.Equals(item.TargetId, replacingId)
                    ? CatalogEntryIdentity.Preserve(item, item with { TargetId = entry.Id })
                    : item
                )
                .ToImmutableArray();
        }

        return catalog with { Applications = entries };
    }

    public static Catalog SaveGroup(Catalog catalog, Group group, string? replacingId = null)
    {
        if (replacingId is null)
        {
            return catalog with { Groups = catalog.Groups.Add(group) };
        }

        var index = Find(catalog.Groups, item => item.Id, replacingId);
        var groups = catalog.Groups.SetItem(index, CatalogGroupIdentity.Preserve(catalog.Groups[index], group));
        if (string.Equals(replacingId, group.Id, StringComparison.Ordinal))
        {
            return catalog with { Groups = groups };
        }

        return catalog with
        {
            Groups = groups.Select(item => Ids.Equals(item.GroupBehavior?.GroupId, replacingId)
                    ? Reparent(item, group.Id)
                    : item
                )
                .ToImmutableArray(),
            Applications = ChangeMembership(catalog.Applications, replacingId, group.Id)
        };
    }

    public static Catalog DeleteGroup(Catalog catalog, string id)
    {
        var index = Find(catalog.Groups, group => group.Id, id);
        var removedGroups = new HashSet<string>(Ids) { catalog.Groups[index].Id };
        var descendants = catalog.Groups.ToLookup(static group => group.GroupBehavior?.GroupId ?? "", Ids);
        var pending = new Queue<string>(removedGroups);
        while (pending.TryDequeue(out var parent))
        {
            foreach (var child in descendants[parent])
            {
                if (removedGroups.Add(child.Id))
                {
                    pending.Enqueue(child.Id);
                }
            }
        }

        bool IsInside(Entry entry) => entry.GroupBehavior?.GroupId is { } groupId && removedGroups.Contains(groupId);
        var removedTargets = catalog.Applications.Where(entry => entry.TargetId is null && IsInside(entry))
            .Select(static entry => entry.Id)
            .ToHashSet(Ids);

        return catalog with
        {
            Groups = catalog.Groups.RemoveAll(group => removedGroups.Contains(group.Id)),
            Applications = catalog.Applications.RemoveAll(entry => IsInside(entry) ||
                                                                   entry.TargetId is { } targetId &&
                                                                   removedTargets.Contains(targetId)
            )
        };
    }

    public static Catalog DeleteEntry(Catalog catalog, string id, Func<string, bool> isActive)
    {
        var index = Find(catalog.Applications, entry => entry.Id, id);
        var entry = catalog.Applications[index];
        if (entry.TargetId is not null)
        {
            return catalog with { Applications = catalog.Applications.RemoveAt(index) };
        }

        if (isActive(entry.Id))
        {
            throw new InvalidOperationException("Stop the active target before deleting it.");
        }

        return catalog with
        {
            Applications = catalog.Applications.RemoveAll(item => Ids.Equals(item.Id, id) || Ids.Equals(item.TargetId, id))
        };
    }

    public static Catalog CopyEntry(Catalog catalog, string id)
    {
        var original = catalog.Applications[Find(catalog.Applications, static entry => entry.Id, id)];
        return original.TargetId is not null
            ? SaveEntry(catalog, original with { Id = FreshId() })
            : CopyApplication(catalog, id);
    }

    public static Catalog CopyApplication(Catalog catalog, string id)
    {
        var original = catalog.Applications[Find(catalog.Applications, entry => entry.Id, id)];
        if (original.TargetId is not null)
        {
            throw new InvalidOperationException("Select the application to make an independent copy.");
        }

        var copy = original with
        {
            Id = FreshId(),
            Name = $"{original.Name} (copy)",
            CleanupSteps
            = original.CleanupSteps.IsDefault
                ? default
                : original.CleanupSteps.Select(step => step with { Id = FreshId() }).ToImmutableArray(),
            PreparationSteps
            = original.PreparationSteps.IsDefault
                ? []
                : original.PreparationSteps.Select(step => step with { Id = FreshId() }).ToImmutableArray(),
            LaunchStep = original.LaunchStep is { } launch ? launch with { Id = FreshId() } : null,
            LogWatch = original.LogWatch is { } watch ? watch with { Id = FreshId() } : null
        };
        return SaveEntry(catalog, copy);
    }

    public static Catalog MoveGroup(Catalog catalog, string id, string? parent, int siblingIndex) => catalog with
    {
        Groups = Move(
            catalog.Groups,
            id,
            parent,
            siblingIndex,
            group => group.Id,
            group => group.GroupBehavior?.GroupId,
            group => Reparent(group, parent)
        )
    };

    public static Catalog MoveEntry(Catalog catalog, string id, string? parent, int siblingIndex) => catalog with
    {
        Applications = Move(
            catalog.Applications,
            id,
            parent,
            siblingIndex,
            entry => entry.Id,
            entry => entry.GroupBehavior?.GroupId,
            entry => Reparent(entry, parent)
        )
    };

    public static Catalog MoveRelative(
        Catalog catalog,
        bool group,
        string sourceId,
        string? destinationId,
        CatalogDropPosition position)
    {
        if ((group || position != CatalogDropPosition.Into) && Ids.Equals(sourceId, destinationId))
        {
            return catalog;
        }

        var items = group
            ? catalog.Groups.Select(static item => (item.Id, Parent: item.GroupBehavior?.GroupId)).ToArray()
            : catalog.Applications.Select(static item => (item.Id, Parent: item.GroupBehavior?.GroupId)).ToArray();
        string? parent;
        int index;
        if (position == CatalogDropPosition.Into)
        {
            if (destinationId is not null)
            {
                Find(catalog.Groups, static item => item.Id, destinationId);
            }

            parent = destinationId;
            index = items.Count(item => !Ids.Equals(item.Id, sourceId) && Ids.Equals(item.Parent, parent));
        }
        else
        {
            if (position is not (CatalogDropPosition.Before or CatalogDropPosition.After) || destinationId is null ||
                !items.Any(item => Ids.Equals(item.Id, destinationId)))
            {
                throw new ArgumentException("Choose a destination of the same kind for a sibling drop.");
            }

            parent = items.First(item => Ids.Equals(item.Id, destinationId)).Parent;
            index = items.Where(item => !Ids.Equals(item.Id, sourceId) && Ids.Equals(item.Parent, parent))
                .TakeWhile(item => !Ids.Equals(item.Id, destinationId))
                .Count();
            if (position == CatalogDropPosition.After)
            {
                index++;
            }
        }

        return group ? MoveGroup(catalog, sourceId, parent, index) : MoveEntry(catalog, sourceId, parent, index);
    }

    private static ImmutableArray<T> Move<T>(
        ImmutableArray<T> items,
        string id,
        string? parent,
        int siblingIndex,
        Func<T, string> getId,
        Func<T, string?> getParent,
        Func<T, T> reparent)
    {
        var source = Find(items, getId, id);
        var moved = reparent(items[source]);
        var remaining = items.RemoveAt(source);
        if (siblingIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(siblingIndex));
        }

        var siblingCount = 0;
        var destination = Math.Min(source, remaining.Length);
        for (var index = 0; index < remaining.Length; index++)
        {
            if (!Ids.Equals(getParent(remaining[index]), parent))
            {
                continue;
            }

            if (siblingCount == siblingIndex)
            {
                return remaining.Insert(index, moved);
            }

            siblingCount++;
            destination = index + 1;
        }

        if (siblingIndex > siblingCount)
        {
            throw new ArgumentOutOfRangeException(nameof(siblingIndex));
        }

        return remaining.Insert(destination, moved);
    }

    private static int Find<T>(ImmutableArray<T> items, Func<T, string> getId, string id)
    {
        for (var index = 0; index < items.Length; index++)
            if (Ids.Equals(getId(items[index]), id))
            {
                return index;
            }

        throw new KeyNotFoundException($"Unknown catalog ID '{id}'.");
    }

    private static Placement WithParent(Placement? placement, string? parent) => (placement ?? new()) with { GroupId = parent };

    private static Group Reparent(Group group, string? parent) => CatalogGroupIdentity.Preserve(
        group,
        group with { GroupBehavior = WithParent(group.GroupBehavior, parent) }
    );

    private static Entry Reparent(Entry entry, string? parent) => CatalogEntryIdentity.Preserve(
        entry,
        entry with { GroupBehavior = WithParent(entry.GroupBehavior, parent) }
    );

    private static ImmutableArray<Entry> ChangeMembership(ImmutableArray<Entry> entries, string from, string? to) => entries
        .Select(entry => Ids.Equals(entry.GroupBehavior?.GroupId, from) ? Reparent(entry, to) : entry)
        .ToImmutableArray();

    private static string FreshId() => Guid.NewGuid().ToString("N");
}