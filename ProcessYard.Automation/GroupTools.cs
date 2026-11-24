using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;

namespace ProcessYard.Automation;

internal static class GroupTools
{
    private const string ListGroupsTool = "list_managed_app_groups";
    private const string GetChildrenTool = "get_managed_app_group_children";
    private const string GetParentTool = "get_managed_app_item_parent";
    private const string StartGroupTool = "start_managed_app_group";
    private const string StopGroupTool = "stop_managed_app_group";
    private const string GroupIdParameter = "groupId";
    private const string ItemIdParameter = "itemId";
    private const string ItemKindParameter = "itemKind";

    private static readonly string ActionSchema
        = $$$"""{"type":"object","required":["{{{GroupIdParameter}}}"],"properties":{"{{{GroupIdParameter}}}":{"type":"string"},{{{AutomationToolSchemas.WaitProperty}}}},"additionalProperties":false}""";

    internal static IReadOnlyList<Tool> CatalogToolsList { get; } =
    [
        Create(ListGroupsTool, "List groups in catalog order.", AutomationToolSchemas.NoArguments),
        Create(
            GetChildrenTool,
            "List the group's immediate children.",
            $$$"""{"type":"object","required":["{{{GroupIdParameter}}}"],"properties":{"{{{GroupIdParameter}}}":{"type":"string"}},"additionalProperties":false}"""
        ),
        Create(
            GetParentTool,
            "Read the immediate parent of a group, application, or link.",
            $$$"""{"type":"object","required":["{{{ItemKindParameter}}}","{{{ItemIdParameter}}}"],"properties":{"{{{ItemKindParameter}}}":{"enum":["{{{AutomationItemKinds.Group}}}","{{{AutomationItemKinds.Application}}}","{{{AutomationItemKinds.Link}}}"]},"{{{ItemIdParameter}}}":{"type":"string"}},"additionalProperties":false}"""
        )
    ];

    internal static IReadOnlyList<Tool> LifecycleTools { get; } =
    [
        Create(StartGroupTool, "Start eligible applications and links in the group.", ActionSchema),
        Create(StopGroupTool, "Stop active targets in the group.", ActionSchema)
    ];

    internal static async ValueTask<CallToolResult> CallAsync(
        Catalog catalog,
        ManagedApplications applications,
        RuntimeManager? runtime,
        CallToolRequestParams call,
        CancellationToken cancellationToken)
    {
        var arguments = call.Arguments;
        IReadOnlyDictionary<string, GroupCounters>? counters = null;
        if (call.Name == ListGroupsTool)
        {
            return CatalogTools.Result(
                JsonSerializer.Serialize(catalog.Groups.Select(Observe).ToArray(), GroupJson.Default.GroupObservationArray)
            );
        }

        if (call.Name == GetParentTool)
        {
            var kind = ReadString(ItemKindParameter);
            var resolved = AutomationCatalogIds.Resolve(catalog, ReadString(ItemIdParameter), kind);
            if (resolved.Error is { } error)
            {
                return CatalogTools.Result(error, true);
            }

            var id = resolved.Id;
            string? parent;
            if (kind == AutomationItemKinds.Group && catalog.Groups.FirstOrDefault(group => Ids.Equals(group.Id, id)) is { } item)
            {
                parent = item.GroupBehavior?.GroupId;
            }
            else if (kind is AutomationItemKinds.Application or AutomationItemKinds.Link &&
                     catalog.Applications.FirstOrDefault(entry => Ids.Equals(entry.Id, id)) is { } entry &&
                     (entry.TargetId is null) == (kind == AutomationItemKinds.Application))
            {
                parent = entry.GroupBehavior?.GroupId;
            }
            else
            {
                return CatalogTools.Result("Item was not found for the supplied ID and kind.", true);
            }

            var parentGroup = catalog.Groups.FirstOrDefault(group => Ids.Equals(group.Id, parent));
            return CatalogTools.Result(
                JsonSerializer.Serialize(
                    new ParentObservation(parentGroup is null ? null : Observe(parentGroup)),
                    GroupJson.Default.ParentObservation
                )
            );
        }

        var groupReference = AutomationCatalogIds.Resolve(catalog, ReadString(GroupIdParameter), AutomationItemKinds.Group);
        if (groupReference.Error is { } groupError)
        {
            return CatalogTools.Result(groupError, true);
        }

        var groupId = groupReference.Id;
        var selected = catalog.Groups.FirstOrDefault(group => Ids.Equals(group.Id, groupId));
        if (selected is null)
        {
            return CatalogTools.Result("Group was not found.", true);
        }

        if (call.Name == GetChildrenTool)
        {
            var groups = catalog.Groups.Where(group => Ids.Equals(group.GroupBehavior?.GroupId, selected.Id))
                .Select(Observe)
                .ToArray();
            var entries = CatalogTools.List(applications, catalog)
                .Where(entry => Ids.Equals(entry.GroupId, selected.Id))
                .ToArray();
            return CatalogTools.Result(
                JsonSerializer.Serialize(new GroupChildren(groups, entries), GroupJson.Default.GroupChildren)
            );
        }

        if (runtime is null)
        {
            return CatalogTools.Result("The runtime is unavailable.", true);
        }

        var wait = AutomationDefaults.WaitSeconds;
        if (arguments is not null && arguments.TryGetValue(AutomationParameterNames.Wait, out var value) &&
            (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out wait) || wait < 0))
        {
            return CatalogTools.Result($"wait must be an integer between 0 and {int.MaxValue}.", true);
        }

        var topology = new CatalogTopology(catalog);
        var starting = call.Name == StartGroupTool;
        var targets = starting
            ? Occurrences(topology.FolderStart(selected.Id)).ToArray()
            : topology.FolderStopTargets(selected.Id).Select(static entry => entry.Id).ToArray();

        var operation = ExecuteAsync();
        StartObservation[]? results = null;
        if (wait > 0)
        {
            try
            {
                results = await ActionWait.WaitAsync(operation, wait, cancellationToken);
            }
            catch (TimeoutException)
            {
                // The manager retains ownership of accepted work.
            }
        }

        var failures = results?.Where(static result => !result.Result.Succeeded)
            .Select(static result => new GroupFailure(result.Work.Occurrence.Id, result.Result.Detail, result.FailedPrerequisite))
            .ToArray() ?? [];
        var members = targets.Select(runtime.Get).OfType<RunSnapshot>().ToArray();
        return CatalogTools.Result(
            JsonSerializer.Serialize(
                new GroupAction(selected.Id, results is null, members, failures),
                GroupJson.Default.GroupAction
            ),
            failures.Length > 0
        );

        string? ReadString(string key) => arguments is not null && arguments.TryGetValue(key, out var field) &&
                                          field.ValueKind == JsonValueKind.String
            ? field.GetString()
            : null;

        GroupObservation Observe(Group group)
        {
            counters ??= GroupCounters.Build(
                catalog,
                catalog.Applications.Select(entry => applications.ReadRuntime(entry.Id)).OfType<RunSnapshot>()
            );
            var counts = counters[group.Id];
            return new(
                group.Id,
                group.Name,
                group.GroupBehavior ?? new(),
                counts.LifecycleTotals,
                new(
                    counts.Rows,
                    counts.Running,
                    counts.HasApplication ? counts.Stopped : null,
                    counts.Scheduled,
                    counts.GroupPreparation,
                    counts.ApplicationPreparation,
                    counts.ScriptsRunning,
                    counts.AwaitingReadiness,
                    counts.Stopping,
                    counts.Failed,
                    counts.Completed
                )
            );
        }

        async Task<StartObservation[]> ExecuteAsync()
        {
            if (starting)
            {
                return (await runtime.StartFolderAsync(selected.Id)).ToArray();
            }

            await runtime.StopFolderAsync(selected.Id);
            return [];
        }
    }

    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    private static IEnumerable<string> Occurrences(StartBranch branch)
        => branch.Work is { } work ? [work.Occurrence.Id] : branch.Children.SelectMany(Occurrences);

    private static Tool Create(string name, string description, string schema) => new()
    {
        Name = name,
        Description = description,
        InputSchema = JsonSerializer.Deserialize(schema, AutomationJson.Default.JsonElement)
    };
}

internal sealed record GroupObservation(
    string Id,
    string Name,
    Placement GroupBehavior,
    System.Collections.Immutable.ImmutableDictionary<ProcessState, int> LifecycleTotals,
    GroupPresentationCounters Counters);

internal sealed record GroupPresentationCounters(
    int Rows,
    int Running,
    int? Stopped,
    int Scheduled,
    int GroupPreparation,
    int ApplicationPreparation,
    int ScriptsRunning,
    int AwaitingReadiness,
    int Stopping,
    int Failed,
    int Completed);

internal sealed record GroupChildren(GroupObservation[] Groups, CatalogObservation[] Applications);

internal sealed record ParentObservation(GroupObservation? Parent);

internal sealed record GroupFailure(string Id, string? Detail, string? FailedPrerequisite);

internal sealed record GroupAction(string GroupId, bool Pending, RunSnapshot[] Members, GroupFailure[] Failures);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(GroupObservation[]))]
[JsonSerializable(typeof(GroupChildren))]
[JsonSerializable(typeof(ParentObservation))]
[JsonSerializable(typeof(GroupAction))]
internal partial class GroupJson : JsonSerializerContext;