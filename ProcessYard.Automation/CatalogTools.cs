using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ProcessYard.Core;
using ProcessYard.Core.Automation;
using ProcessYard.Core.Runtime;

namespace ProcessYard.Automation;

internal sealed record CatalogObservation(
    string Id,
    string Name,
    string Kind,
    string? TargetId,
    string? GroupId,
    bool RunApplication,
    RunSnapshot? Runtime);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(CatalogObservation))]
[JsonSerializable(typeof(CatalogObservation[]))]
internal partial class AutomationJson : JsonSerializerContext;

internal static class CatalogTools
{
    private const string ListToolsMethod = "tools/list";
    private const string CallToolMethod = "tools/call";

    private static readonly Tool ListTool = new()
    {
        Name = "list_managed_apps",
        Description = "List application and link definitions in catalog order.",
        InputSchema = JsonSerializer.Deserialize(
            AutomationToolSchemas.NoArguments,
            AutomationJson.Default.JsonElement
        )
    };

    private static readonly Tool GetTool = new()
    {
        Name = "get_managed_app",
        Description = "Get an application or link by ID.",
        InputSchema = JsonSerializer.Deserialize(
            $$$"""{"type":"object","required":["{{{AutomationParameterNames.Id}}}"],"properties":{"{{{AutomationParameterNames.Id}}}":{"type":"string"}},"additionalProperties":false}""",
            AutomationJson.Default.JsonElement
        )
    };

    private static readonly Tool ShutdownTool = new()
    {
        Name = "shutdown",
        Description = "Acknowledge and gracefully shut down the owning manager.",
        InputSchema = ListTool.InputSchema
    };

    public static void Register(
        IServiceCollection services,
        CatalogStore store,
        ManagedApplications applications,
        RuntimeManager? runtime,
        Func<bool> scheduleShutdown,
        bool canShutdown,
        McpInteractionLog? log,
        string credential)
    {
        Tool[] tools = runtime is null
            ? [ListTool, GetTool, .. GroupTools.CatalogToolsList]
            : [ListTool, GetTool, .. GroupTools.CatalogToolsList, .. RuntimeTools.Tools, .. GroupTools.LifecycleTools];
        tools = [.. tools, .. DefinitionTools.Tools, GroupFileTools.AddTool];
        if (canShutdown)
        {
            tools = [.. tools, ShutdownTool];
        }

        services.AddMcpServer()
            .WithHttpTransport(options => options.Stateless = true)
            .WithListToolsHandler((request, _) =>
                {
                    var start = Stopwatch.GetTimestamp();
                    var result = new ListToolsResult { Tools = tools };
                    log?.Record(
                        request.JsonRpcRequest.Id.ToString(),
                        ListToolsMethod,
                        null,
                        null,
                        Stopwatch.GetElapsedTime(start),
                        true,
                        SerializeResult(result),
                        credential
                    );
                    return ValueTask.FromResult(result);
                }
            )
            .WithCallToolHandler(async (request, cancellationToken) =>
                {
                    var start = Stopwatch.GetTimestamp();
                    var call = request.Params;
                    var definitionCall = DefinitionTools.Handles(call?.Name) || call?.Name == GroupFileTools.AddTool.Name;
                    var requestId = request.JsonRpcRequest.Id.ToString();
                    var arguments = definitionCall || log is null || request.JsonRpcRequest.Params is not { } raw
                        ? null
                        : raw["arguments"]?.ToJsonString();
                    try
                    {
                        var result = await InvokeAsync(call, cancellationToken);
                        log?.Record(
                            requestId,
                            CallToolMethod,
                            call?.Name,
                            arguments,
                            Stopwatch.GetElapsedTime(start),
                            result.IsError != true,
                            definitionCall ? "" : SerializeResult(result),
                            credential
                        );
                        return result;
                    }
                    catch (Exception exception)
                    {
                        log?.Record(
                            requestId,
                            CallToolMethod,
                            call?.Name,
                            arguments,
                            Stopwatch.GetElapsedTime(start),
                            false,
                            definitionCall ? "" : exception.Message,
                            credential
                        );
                        throw;
                    }
                }
            );

        ValueTask<CallToolResult> InvokeAsync(CallToolRequestParams? call, CancellationToken cancellationToken)
        {
            if (call is not null && DefinitionTools.Handles(call.Name))
            {
                return DefinitionTools.CallAsync(store, runtime, call, cancellationToken);
            }

            if (call is not null && call.Name == GroupFileTools.AddTool.Name)
            {
                return GroupFileTools.AddAsync(store, call, cancellationToken);
            }

            var catalog = store.Current;
            if (call?.Name == ShutdownTool.Name && canShutdown)
            {
                return ValueTask.FromResult(
                    call.Arguments is { Count: > 0 } ? Result("The shutdown tool takes no arguments.", true) :
                    scheduleShutdown() ? Result("""{"accepted":true}""") :
                    Result("The manager cannot schedule shutdown for this request.", true)
                );
            }

            if (call?.Name == ListTool.Name)
                return ValueTask.FromResult(
                    Result(JsonSerializer.Serialize(List(applications, catalog), AutomationJson.Default.CatalogObservationArray))
                );

            if (call?.Name == GetTool.Name && call.Arguments is { } arguments && arguments.TryGetValue(AutomationParameterNames.Id, out var id) &&
                id.ValueKind == JsonValueKind.String)
            {
                var resolved = AutomationCatalogIds.Resolve(catalog, id.GetString());
                if (resolved.Error is { } error)
                {
                    return ValueTask.FromResult(Result(error, true));
                }

                var item = Get(applications, resolved.Id);
                return ValueTask.FromResult(
                    item is null
                        ? Result(AutomationMessages.ManagedAppNotFound, true)
                        : Result(JsonSerializer.Serialize(item, AutomationJson.Default.CatalogObservation))
                );
            }

            if (call is not null && (GroupTools.CatalogToolsList.Any(tool => tool.Name == call.Name) ||
                                     runtime is not null && GroupTools.LifecycleTools.Any(tool => tool.Name == call.Name)))
            {
                return GroupTools.CallAsync(catalog, applications, runtime, call, cancellationToken);
            }

            return runtime is not null && call is not null
                ? RuntimeTools.CallAsync(catalog, runtime, call, cancellationToken)
                : ValueTask.FromResult(Result("Unknown tool or invalid arguments.", true));
        }
    }

    public static CatalogObservation[] List(ManagedApplications applications, Catalog catalog)
        => applications.List(catalog).Select(row => Observe(row, applications)).ToArray();

    public static CatalogObservation? Get(ManagedApplications applications, string? id)
        => applications.Get(id) is { } row ? Observe(row, applications) : null;

    private static string SerializeResult<T>(T result) => JsonSerializer.Serialize(
        result,
        (JsonTypeInfo<T>)McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(T))
    );

    private static CatalogObservation Observe(ManagedApplicationRow row, ManagedApplications applications) => new(
        row.Occurrence.Id,
        row.Name,
        row.Occurrence.TargetId is null ? AutomationItemKinds.Application : AutomationItemKinds.Link,
        row.Occurrence.TargetId,
        row.Occurrence.GroupBehavior?.GroupId,
        row.Target.RunApplication,
        applications.ReadRuntime(row.Occurrence.Id, includeDetails: true)
    );

    internal static CallToolResult Result(string text, bool error = false)
        => new() { IsError = error, Content = [new TextContentBlock { Text = text }] };
}
