using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Validation;

namespace ProcessYard.Automation;

internal static class DefinitionTools
{
    private const string List = "list_definitions";
    private const string Get = "get_definition";

    private const string StepFieldsDescription
        = " Group and app preparationSteps and app cleanupSteps accept runCondition (OnSuccess, OnFailure, Always) and lockKeys (comma-separated identifiers matching [A-Za-z_][A-Za-z0-9_]*, acquired in Wait mode)." +
          " Launch, preparation, and cleanup steps accept inheritElevation (boolean, default false). When true, the step runs elevated if ProcessYard is elevated.";

    private const string Create = "create_definition";
    private const string Update = "update_definition";
    private const string Move = "move_definition";
    private const string Delete = "delete_definition";
    private const string KindParameter = "kind";
    private const string DefinitionParameter = "definition";
    private const string PatchParameter = "patch";
    private const string ParentIdParameter = "parentId";
    private const string SiblingIndexParameter = "siblingIndex";

    private const string KindSchema
        = $$$""" "{{{KindParameter}}}":{"enum":["{{{AutomationItemKinds.Application}}}","{{{AutomationItemKinds.Link}}}","{{{AutomationItemKinds.Group}}}"]} """;

    private const string IdentitySchema = KindSchema + $$$""" ,"{{{AutomationParameterNames.Id}}}":{"type":"string"} """;
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    private static readonly ProcessYardJson InputJson = new(
        new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectNullableAnnotations = true
        }
    );

    public static Tool[] Tools { get; } =
    [
        Describe(List, "List saved groups and entries in catalog order.", "", ""),
        Describe(
            Get,
            "Read a saved definition by kind and ID." + StepFieldsDescription,
            $$$""" "{{{KindParameter}}}","{{{AutomationParameterNames.Id}}}" """,
            IdentitySchema
        ),
        Describe(
            Create,
            "Create a saved definition." + StepFieldsDescription,
            $$$""" "{{{KindParameter}}}","{{{DefinitionParameter}}}" """,
            KindSchema + $$$""" ,"{{{DefinitionParameter}}}":{"type":"object"} """
        ),
        Describe(
            Update,
            "Merge a partial update into the current saved definition. Supplied step arrays replace the saved arrays." +
            StepFieldsDescription,
            $$$""" "{{{KindParameter}}}","{{{AutomationParameterNames.Id}}}","{{{PatchParameter}}}" """,
            IdentitySchema + $$$""" ,"{{{PatchParameter}}}":{"type":"object"} """
        ),
        Describe(
            Move,
            "Move to a zero-based position among destination siblings of the same catalog collection.",
            $$$""" "{{{KindParameter}}}","{{{AutomationParameterNames.Id}}}","{{{ParentIdParameter}}}","{{{SiblingIndexParameter}}}" """,
            IdentitySchema +
            $$$""" ,"{{{ParentIdParameter}}}":{"type":["string","null"]},"{{{SiblingIndexParameter}}}":{"type":"integer","minimum":0} """
        ),
        Describe(
            Delete,
            "Delete a saved definition. Group deletion removes all descendants. Deleting a linked root removes its catalog registration and keeps the source file.",
            $$$""" "{{{KindParameter}}}","{{{AutomationParameterNames.Id}}}" """,
            IdentitySchema
        )
    ];

    public static bool Handles(string? name) => Tools.Any(tool => tool.Name == name);

    public static async ValueTask<CallToolResult> CallAsync(
        CatalogStore store,
        RuntimeManager? runtime,
        CallToolRequestParams call,
        CancellationToken cancellationToken)
    {
        var args = call.Arguments;
        var catalog = store.Current;
        if (call.Name == List)
        {
            if (args is { Count: > 0 })
            {
                return CatalogTools.Result("This tool takes no arguments.", true);
            }

            var groups = catalog.Groups.Select(static group => Wrap(AutomationItemKinds.Group, Serialize(group)));
            var entries = catalog.Applications.Select(static entry => Wrap(KindOf(entry), Serialize(entry)));
            return CatalogTools.Result($"[{string.Join(",", groups.Concat(entries))}]");
        }

        if (args is null || !args.TryGetValue(KindParameter, out var kindArg) || kindArg.ValueKind != JsonValueKind.String ||
            kindArg.GetString() is not { } kind ||
            kind is not (AutomationItemKinds.Application or AutomationItemKinds.Link or AutomationItemKinds.Group))
        {
            return CatalogTools.Result("Kind must be application, link, or group.", true);
        }

        var id = "";
        if (call.Name != Create)
        {
            if (!args.TryGetValue(AutomationParameterNames.Id, out var idArg) || idArg.ValueKind != JsonValueKind.String ||
                idArg.GetString() is not { } suppliedId || !CatalogValidation.IsValidCatalogId(suppliedId))
            {
                return CatalogTools.Result("Supply a valid catalog ID.", true);
            }

            var resolved = AutomationCatalogIds.Resolve(catalog, suppliedId, kind);
            if (resolved.Error is { } error)
            {
                return CatalogTools.Result(error, true);
            }

            id = resolved.Id ?? suppliedId;
        }

        var expectedCount = call.Name switch { Move => 4, Update => 3, _ => 2 };
        if (args.Count != expectedCount)
        {
            return CatalogTools.Result("Unexpected or missing tool arguments.", true);
        }

        if (call.Name == Get)
        {
            return Find(store.Current, kind, id) is { } saved
                ? CatalogTools.Result(Wrap(kind, saved))
                : CatalogTools.Result("Definition was not found.", true);
        }

        if (call.Name == Delete && kind == AutomationItemKinds.Group)
        {
            return await WriteAsync(() => runtime is null
                ? store.DeleteGroupAsync(id, cancellationToken)
                : runtime.DeleteGroupAsync(id, cancellationToken)
            );
        }

        if (call.Name == Delete && runtime is not null)
        {
            return await WriteAsync(() => runtime.DeleteEntryAsync(id, kind == AutomationItemKinds.Link, cancellationToken));
        }

        if (call.Name == Move)
        {
            if (!args.TryGetValue(ParentIdParameter, out var parentArg) ||
                parentArg.ValueKind is not (JsonValueKind.String or JsonValueKind.Null) ||
                !args.TryGetValue(SiblingIndexParameter, out var position) || position.ValueKind != JsonValueKind.Number ||
                !position.TryGetInt32(out var index) || index < 0)
            {
                return CatalogTools.Result("Supply a parent ID or null and a nonnegative sibling index.", true);
            }

            var parentReference = AutomationCatalogIds.Resolve(catalog, parentArg.GetString(), AutomationItemKinds.Group);
            if (parentReference.Error is { } parentError)
            {
                return CatalogTools.Result(parentError, true);
            }

            return await WriteAsync(() => store.CommitAsync(
                    id,
                    document =>
                    {
                        RequireDefinition(document, kind, id);
                        var destination = parentReference.Id;
                        if (destination is not null && !document.Groups.Any(group => Ids.Equals(group.Id, destination)))
                        {
                            throw new InvalidOperationException("The destination group must be in the same document.");
                        }

                        return kind == AutomationItemKinds.Group
                            ? CatalogEdits.MoveGroup(document, id, destination, index)
                            : CatalogEdits.MoveEntry(document, id, destination, index);
                    },
                    cancellationToken
                )
            );
        }

        if (call.Name == Delete)
        {
            return await WriteAsync(() => store.CommitAsync(
                    id,
                    document =>
                    {
                        RequireDefinition(document, kind, id);
                        return CatalogEdits.DeleteEntry(document, id, static _ => false);
                    },
                    cancellationToken
                )
            );
        }

        var creating = call.Name == Create;
        if (!args.TryGetValue(creating ? DefinitionParameter : PatchParameter, out var body) ||
            body.ValueKind != JsonValueKind.Object)
        {
            return CatalogTools.Result("Supply a JSON object for the definition or patch.", true);
        }

        var parentId = body.TryGetProperty("groupBehavior", out var placement) && placement.ValueKind == JsonValueKind.Object &&
                       placement.TryGetProperty("groupId", out var parent) && parent.ValueKind == JsonValueKind.String
            ? parent.GetString()
            : null;
        var requestedParent = AutomationCatalogIds.Resolve(catalog, parentId, AutomationItemKinds.Group);
        if (requestedParent.Error is { } placementError)
        {
            return CatalogTools.Result(placementError, true);
        }

        var owner = creating ? requestedParent.Id : id;
        return await WriteAsync(() => store.CommitAsync(
                owner,
                document =>
                {
                    var json = creating ? body.GetRawText() : Merge(RequireDefinition(document, kind, id), body);
                    var replacing = creating ? null : id;
                    if (kind == AutomationItemKinds.Group)
                    {
                        var group = JsonSerializer.Deserialize(json, InputJson.Group)!;
                        if (parentId is not null && group.GroupBehavior is { } behavior)
                        {
                            group = group with { GroupBehavior = behavior with { GroupId = requestedParent.Id } };
                        }

                        CheckIdentity(document.Groups.Select(static item => item.Id), group.Id, replacing);
                        return CatalogEdits.SaveGroup(document, group, replacing);
                    }

                    var entry = JsonSerializer.Deserialize(json, InputJson.Entry)!;
                    if (parentId is not null && entry.GroupBehavior is { } entryBehavior)
                    {
                        entry = entry with { GroupBehavior = entryBehavior with { GroupId = requestedParent.Id } };
                    }

                    if (body.TryGetProperty("targetId", out _) && entry.TargetId is { } target)
                    {
                        var targetReference = AutomationCatalogIds.Resolve(catalog, target, AutomationItemKinds.Application);
                        if (targetReference.Error is { } targetError)
                        {
                            throw new JsonException(targetError);
                        }

                        entry = entry with { TargetId = targetReference.Id };
                    }

                    if (KindOf(entry) != kind)
                    {
                        throw new JsonException("A link requires a target ID and an application cannot have one.");
                    }

                    CheckIdentity(document.Applications.Select(static item => item.Id), entry.Id, replacing);
                    return CatalogEdits.SaveEntry(document, entry, replacing);
                },
                cancellationToken
            )
        );
    }

    private static Tool Describe(string name, string description, string required, string properties) => new()
    {
        Name = name,
        Description = description,
        InputSchema = JsonSerializer.Deserialize(
            $$"""{"type":"object","required":[{{required}}],"properties":{ {{properties}} },"additionalProperties":false}""",
            AutomationJson.Default.JsonElement
        )
    };

    private static string? Find(Catalog catalog, string kind, string id)
    {
        if (kind == AutomationItemKinds.Group)
        {
            return catalog.Groups.FirstOrDefault(group => Ids.Equals(group.Id, id)) is { } group ? Serialize(group) : null;
        }

        return catalog.Applications.FirstOrDefault(entry => Ids.Equals(entry.Id, id) && KindOf(entry) == kind) is { } entry
            ? Serialize(entry)
            : null;
    }

    private static string RequireDefinition(Catalog catalog, string kind, string id)
        => Find(catalog, kind, id) ?? throw new KeyNotFoundException("Definition was not found.");

    private static string KindOf(Entry entry)
        => entry.TargetId is null ? AutomationItemKinds.Application : AutomationItemKinds.Link;

    private static string Serialize(Group group) => JsonSerializer.Serialize(group, ProcessYardJson.Default.Group);

    private static string Serialize(Entry entry) => JsonSerializer.Serialize(entry, ProcessYardJson.Default.Entry);

    private static string Wrap(string kind, string definition)
        => $$$"""{"{{{KindParameter}}}":"{{{kind}}}","{{{DefinitionParameter}}}":{{{definition}}}}""";

    private static void CheckIdentity(IEnumerable<string> ids, string? id, string? replacing)
    {
        if (id is null || !CatalogValidation.IsValidCatalogId(id))
        {
            throw new JsonException("Supply a valid catalog ID.");
        }

        if (!Ids.Equals(id, replacing) && ids.Contains(id, Ids))
        {
            throw new InvalidOperationException("The catalog ID is already in use.");
        }
    }

    private static string Merge(string current, JsonElement patch)
    {
        var target = JsonNode.Parse(current)!.AsObject();
        Apply(target, patch);
        return target.ToJsonString();

        static void Apply(JsonObject destination, JsonElement changes)
        {
            foreach (var property in changes.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Object && destination[property.Name] is JsonObject nested)
                {
                    Apply(nested, property.Value);
                }
                else
                {
                    destination[property.Name] = JsonNode.Parse(property.Value.GetRawText());
                }
            }
        }
    }

    private static async ValueTask<CallToolResult> WriteAsync(Func<Task> write)
    {
        try
        {
            await write();
            return CatalogTools.Result("""{"accepted":true}""");
        }
        catch (Exception exception) when (exception is CatalogValidationException or JsonException or KeyNotFoundException
                                              or ArgumentOutOfRangeException or InvalidOperationException or InvalidDataException
                                              or GroupFileChangedException)
        {
            return CatalogTools.Result(
                exception is ArgumentOutOfRangeException
                    ? "The sibling index is outside the destination's bounds."
                    : exception.Message,
                true
            );
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return CatalogTools.Result("The catalog could not be saved.", true);
        }
    }
}