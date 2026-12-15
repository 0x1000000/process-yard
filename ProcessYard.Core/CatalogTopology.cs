using System.Collections.Immutable;
using ProcessYard.Core.Runtime;

namespace ProcessYard.Core;

public sealed record StartOccurrence(Entry Occurrence, Entry Target, ImmutableArray<Group> Prerequisites)
{
    internal string LockScope { get; init; } = string.Empty;

    internal ImmutableDictionary<string, string>? GroupEnvironment { get; init; }

    internal RunOptions? Options { get; init; }

    internal ImmutableDictionary<string, string>? ApplyEnvironment(ImmutableDictionary<string, string>? environment)
    {
        var configured = this.GroupEnvironment is { } inherited && environment is not null
            ? inherited.SetItems(environment)
            : environment ?? this.GroupEnvironment;
        return this.Options?.ApplyEnvironment(configured) ?? configured;
    }
}

public sealed record StartBranch(bool Parallel, ImmutableArray<StartBranch> Children, StartOccurrence? Work);

public sealed class CatalogTopology(Catalog catalog)
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<string, Group> _groups = catalog.Groups.ToDictionary(static group => group.Id, Ids);
    private readonly Dictionary<string, Entry> _entries = catalog.Applications.ToDictionary(static entry => entry.Id, Ids);

    private readonly ILookup<string?, Group> _groupsByParent = catalog.Groups.ToLookup(
        static group => group.GroupBehavior?.GroupId,
        Ids
    );

    private readonly ILookup<string?, Entry> _entriesByParent = catalog.Applications.ToLookup(
        static entry => entry.GroupBehavior?.GroupId,
        Ids
    );

    public StartOccurrence IndividualStart(string id) => this.Resolve(this._entries[id]);

    public static string SharedStepId(Group group, Preparation step) => $"{group.Id}:{step.Id}";

    public static IEnumerable<Preparation> SharedSteps(StartOccurrence work) => work.Prerequisites.SelectMany(static group
        => group.PreparationSteps.IsDefaultOrEmpty
            ? []
            : group.PreparationSteps.Where(static step => step.Enabled)
                .Select(step => step with { Id = SharedStepId(group, step), Name = $"{group.Name} · {step.Name}" })
    );

    public StartBranch FolderStart(string? id = null)
    {
        return this.StartFolder(id is null ? null : this._groups[id].Id, false);
    }

    public Group? AutoStartAncestor(Placement? placement)
    {
        while (placement is { IncludeInFolderActions: true, GroupId: { } id })
        {
            var group = this._groups[id];

            if (group.AutoStart)
            {
                return group;
            }

            placement = group.GroupBehavior;
        }

        return null;
    }

    public IEnumerable<(string Id, bool IsGroup)> AutoStartItems()
    {
        return Visit(null);

        IEnumerable<(string Id, bool IsGroup)> Visit(string? parent)
        {
            // The navigation tree shows applications before subgroups at each level.
            foreach (var entry in this._entriesByParent[parent])
            {
                if (entry.AutoStart && entry.TargetId is null && this.AutoStartAncestor(entry.GroupBehavior) is null)
                {
                    yield return (entry.Id, false);
                }
            }

            foreach (var group in this._groupsByParent[parent])
            {
                if (group.AutoStart && this.AutoStartAncestor(group.GroupBehavior) is null)
                {
                    yield return (group.Id, true);
                }

                // Detached descendants can still have independent startup commands.
                foreach (var item in Visit(group.Id))
                {
                    yield return item;
                }
            }
        }
    }

    public ImmutableArray<Entry> FolderStopTargets(string? id, bool unconditional = false)
    {
        if (id is not null)
        {
            id = this._groups[id].Id;
        }

        var seen = new HashSet<string>(Ids);
        return Enumerate(id).ToImmutableArray();

        IEnumerable<Entry> Enumerate(string? parent)
        {
            foreach (var group in this._groupsByParent[parent])
            {
                if (!unconditional && group.GroupBehavior?.IncludeInFolderActions == false)
                {
                    continue;
                }

                foreach (var target in Enumerate(group.Id))
                {
                    yield return target;
                }
            }

            foreach (var occurrence in this._entriesByParent[parent])
            {
                var target = this.Target(occurrence);
                if (seen.Add(target.Id))
                {
                    yield return target;
                }
            }
        }
    }

    internal IEnumerable<StartOccurrence> OrderedOccurrences(string? parent = null)
    {
        foreach (var group in this._groupsByParent[parent])
        {
            foreach (var work in this.OrderedOccurrences(group.Id))
            {
                yield return work;
            }
        }

        foreach (var entry in this._entriesByParent[parent])
        {
            yield return this.Resolve(entry);
        }
    }

    private StartBranch StartFolder(string? id, bool parallel)
    {
        var children = ImmutableArray.CreateBuilder<StartBranch>();
        foreach (var group in this._groupsByParent[id])
        {
            if (group.GroupBehavior?.IncludeInFolderActions != false)
            {
                children.Add(this.StartFolder(group.Id, group.GroupBehavior?.AllowParallelStart == true));
            }
        }

        foreach (var occurrence in this._entriesByParent[id])
        {
            if (occurrence.GroupBehavior?.IncludeInFolderActions != false)
            {
                children.Add(new(occurrence.GroupBehavior?.AllowParallelStart == true, [], this.Resolve(occurrence)));
            }
        }

        return new(parallel, children.ToImmutable(), null);
    }

    internal string LockScope(string? groupId)
    {
        if (groupId is null)
        {
            return string.Empty;
        }

        var group = this._groups[groupId];
        while (group.GroupBehavior?.GroupId is { } parent)
        {
            group = this._groups[parent];
        }

        return group.Id;
    }

    private StartOccurrence Resolve(Entry occurrence)
    {
        var prerequisites = ImmutableArray.CreateBuilder<Group>();
        if (occurrence.GroupBehavior?.DisregardGroupSteps != true)
        {
            var parent = occurrence.GroupBehavior?.GroupId;
            while (parent is not null)
            {
                var group = this._groups[parent];
                if (!group.PreparationSteps.IsDefaultOrEmpty && group.PreparationSteps.Any(static step => step.Enabled))
                {
                    prerequisites.Add(group);
                }

                if (group.GroupBehavior?.DisregardGroupSteps == true)
                {
                    break;
                }

                parent = group.GroupBehavior?.GroupId;
            }
        }

        prerequisites.Reverse();
        var target = this.Target(occurrence);
        var environment = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        AddGroupEnvironment(target.GroupBehavior?.GroupId);
        if (occurrence.TargetId is not null)
        {
            AddGroupEnvironment(occurrence.GroupBehavior?.GroupId);
        }

        return new(occurrence, target, prerequisites.ToImmutable())
        {
            LockScope = this.LockScope(occurrence.GroupBehavior?.GroupId),
            GroupEnvironment = environment.Count == 0 ? null : environment.ToImmutable()
        };

        void AddGroupEnvironment(string? groupId)
        {
            var ancestors = new Stack<Group>();
            while (groupId is not null)
            {
                var group = this._groups[groupId];
                ancestors.Push(group);
                groupId = group.GroupBehavior?.GroupId;
            }

            foreach (var group in ancestors)
            {
                if (group.Environment is { } variables)
                {
                    foreach (var (name, value) in variables)
                    {
                        environment[name] = value;
                    }
                }
            }
        }
    }

    private Entry Target(Entry occurrence) => occurrence.TargetId is { } id ? this._entries[id] : occurrence;
}