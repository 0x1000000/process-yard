using System.Diagnostics;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ProcessYard.Core;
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

internal static partial class CatalogTools
{
    private const string ListToolsMethod = "tools/list";
    private const string CallToolMethod = "tools/call";

    private static readonly Tool ListTool = new()
    {
        Name = "list_managed_apps",
        Description = "List application and link definitions in catalog order.",
        InputSchema = JsonSerializer.Deserialize(AutomationToolSchemas.NoArguments, AutomationJson.Default.JsonElement)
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

    [LoggerMessage(Level = LogLevel.Debug, Message = "Dispatching MCP tool {ToolName}")]
    private static partial void LogToolDispatch(ILogger logger, string toolName);

    [LoggerMessage(Message = "MCP tool {ToolName} completed with success {Succeeded} in {ElapsedMilliseconds:F1} ms")]
    private static partial void LogToolOutcome(
        ILogger logger,
        LogLevel level,
        string toolName,
        bool succeeded,
        double elapsedMilliseconds);

    public static void Register(
        IServiceCollection services,
        CatalogStore store,
        ManagedApplications applications,
        RuntimeManager? runtime,
        Func<bool> scheduleShutdown,
        bool canShutdown,
        McpInteractionLog? log,
        string credential,
        ILogger? logger,
        Action markFailureLogged,
        Action? countRequest = null)
    {
        Tool[] tools = runtime is null
            ? [ListTool, GetTool, .. GroupTools.CatalogToolsList]
            : [ListTool, GetTool, .. GroupTools.CatalogToolsList, .. RuntimeTools.Tools, .. GroupTools.LifecycleTools];
        tools = [.. tools, .. DefinitionTools.Tools, GroupFileTools.AddTool];
        if (canShutdown)
        {
            tools = [.. tools, ShutdownTool];
        }

        var registeredNames = tools.Select(static tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        services.AddMcpServer()
            .WithHttpTransport(options => options.Stateless = true)
            .WithMessageFilters(filters => filters.AddIncomingFilter(next => (context, cancellationToken) =>
                    {
                        if (context.JsonRpcMessage is JsonRpcRequest)
                        {
                            countRequest?.Invoke();
                        }

                        return next(context, cancellationToken);
                    }
                )
            )
            .WithListToolsHandler((request, _) =>
                {
                    var start = Stopwatch.GetTimestamp();
                    var result = new ListToolsResult { Tools = tools };
                    logger?.LogDebug("MCP discovery returned {ToolCount} tools", tools.Length);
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
                    var toolName = call?.Name is { } name && registeredNames.Contains(name) ? name : "unknown";
                    if (logger is not null)
                    {
                        LogToolDispatch(logger, toolName);
                    }

                    var definitionCall = DefinitionTools.Handles(call?.Name) || call?.Name == GroupFileTools.AddTool.Name;
                    var requestId = request.JsonRpcRequest.Id.ToString();
                    var omitArguments = definitionCall || call?.Name == RuntimeTools.SendAppInputTool;
                    var arguments = omitArguments || log is null
                        ? null
                        : LoggedArguments(toolName, call?.Arguments, request.JsonRpcRequest.Params?["arguments"]);
                    try
                    {
                        var result = await InvokeAsync(call, cancellationToken);
                        if (logger is not null)
                        {
                            if (result.IsError == true)
                            {
                                markFailureLogged();
                            }

                            LogToolOutcome(
                                logger,
                                result.IsError == true ? LogLevel.Warning : LogLevel.Information,
                                toolName,
                                result.IsError != true,
                                Stopwatch.GetElapsedTime(start).TotalMilliseconds
                            );
                        }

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
                        if (logger is not null)
                        {
                            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                            {
                                logger.LogDebug("MCP tool {ToolName} was cancelled", toolName);
                            }
                            else
                            {
                                markFailureLogged();
                                logger.LogError(
                                    "MCP tool {ToolName} failed unexpectedly ({ErrorType}, {ErrorCode})",
                                    toolName,
                                    exception.GetType().Name,
                                    exception.HResult
                                );
                            }
                        }

                        log?.Record(
                            requestId,
                            CallToolMethod,
                            call?.Name,
                            arguments,
                            Stopwatch.GetElapsedTime(start),
                            false,
                            omitArguments ? "" : exception.Message,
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
            {
                return ValueTask.FromResult(
                    Result(JsonSerializer.Serialize(List(applications, catalog), AutomationJson.Default.CatalogObservationArray))
                );
            }

            if (call?.Name == GetTool.Name && call.Arguments is { } arguments &&
                arguments.TryGetValue(AutomationParameterNames.Id, out var id) && id.ValueKind == JsonValueKind.String)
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

    private static string? LoggedArguments(
        string tool,
        IDictionary<string, JsonElement>? arguments,
        JsonNode? rawArguments)
    {
        if (tool is not (RuntimeTools.StartTool or RuntimeTools.RestartTool))
        {
            return rawArguments?.ToJsonString();
        }

        if (arguments is null)
        {
            return null;
        }

        // Keep lifecycle diagnostics without retaining environment values or command-line arguments.
        var logged = new JsonObject();
        foreach (var (name, value) in arguments)
        {
            if (name is AutomationParameterNames.Id or AutomationParameterNames.Wait)
            {
                logged.Add(name, JsonNode.Parse(value.GetRawText()));
            }
        }

        return logged.ToJsonString();
    }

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
