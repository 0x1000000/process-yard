using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;

namespace ProcessYard.Automation;

internal static class RuntimeTools
{
    private const string StartTool = "start_managed_app";
    private const string StopTool = "stop_managed_app";
    private const string RestartTool = "restart_managed_app";
    private const string GetStepOutputTool = "get_step_output";
    private const string ClearStepOutputTool = "clear_step_output";
    private const string GetLogOutputTool = "get_log_output";
    private const string GetLogFilePathTool = "get_log_file_path";
    private const string WaitForStatusTool = "wait_for_managed_app_status";
    private const string StatusesParameter = "statuses";
    private const string AfterSequenceParameter = "afterSequence";
    private const string AfterTransitionParameter = "afterTransition";
    private const string TimeoutSecondsParameter = "timeoutSeconds";
    private const int DefaultStatusTimeoutSeconds = 60;
    private const int MaxWaitSeconds = 2_147_483;

    private static readonly string ActionWaitSchema = "{" + AutomationToolSchemas.WaitProperty + "}";

    internal static IReadOnlyList<Tool> Tools { get; } =
    [
        Create(StartTool, "Start an application or link.", ActionWaitSchema),
        Create(StopTool, "Stop an application or link.", ActionWaitSchema),
        Create(RestartTool, "Restart an application or link.", ActionWaitSchema),
        Create(
            GetStepOutputTool,
            "Read a page of output from a step.",
            FormattableString.Invariant(
                $$$"""{"{{{AutomationParameterNames.StepId}}}":{"type":"string"},"{{{AfterSequenceParameter}}}":{"type":"integer","minimum":0},"{{{AutomationParameterNames.Limit}}}":{"type":"integer","minimum":{{{OutputReadLimits.MinLines}}},"maximum":{{{OutputReadLimits.MaxStepLines}}}}}"""
            ),
            AutomationParameterNames.StepId
        ),
        Create(
            ClearStepOutputTool,
            "Clear retained output from a step.",
            $$$"""{"{{{AutomationParameterNames.StepId}}}":{"type":"string"}}""",
            AutomationParameterNames.StepId
        ),
        Create(
            GetLogOutputTool,
            "Read the current watched log tail.",
            FormattableString.Invariant(
                $$$"""{"{{{AutomationParameterNames.MaxLines}}}":{"type":"integer","minimum":{{{OutputReadLimits.MinLines}}},"maximum":{{{OutputReadLimits.MaxLogLines}}}}}"""
            )
        ),
        Create(GetLogFilePathTool, "Read the selected log path and watch status.", "{}"),
        Create(
            WaitForStatusTool,
            "Wait for the first matching lifecycle transition.",
            FormattableString.Invariant(
                $$$"""{"{{{StatusesParameter}}}":{"type":"array","items":{"type":"string"},"minItems":1},"{{{AfterTransitionParameter}}}":{"type":"integer","minimum":0},"{{{TimeoutSecondsParameter}}}":{"type":"integer","minimum":0,"maximum":{{{MaxWaitSeconds}}}}}"""
            ),
            StatusesParameter
        )
    ];

    internal static async ValueTask<CallToolResult> CallAsync(
        Catalog catalog,
        RuntimeManager runtime,
        CallToolRequestParams call,
        CancellationToken cancellationToken)
    {
        var arguments = call.Arguments;
        if (arguments is null || !arguments.TryGetValue(AutomationParameterNames.Id, out var idValue) ||
            idValue.ValueKind != JsonValueKind.String || idValue.GetString() is not { } requested)
        {
            return CatalogTools.Result("A valid application or link ID is required.", true);
        }

        var resolved = AutomationCatalogIds.Resolve(catalog, requested);
        if (resolved.Error is { } error)
        {
            return CatalogTools.Result(error, true);
        }

        if (resolved.Id is not { } id || runtime.Get(id) is not { } initial)
        {
            return CatalogTools.Result("A valid application or link ID is required.", true);
        }

        try
        {
            switch (call.Name)
            {
                case StartTool:
                    return await RunAsync(() => runtime.StartAsync(id));
                case RestartTool:
                    return await RunAsync(() => runtime.RestartAsync(id));
                case StopTool:
                    return await RunAsync(async () =>
                        {
                            await runtime.StopAsync(id);
                            return new(true);
                        }
                    );
                case GetLogOutputTool:
                    var log = runtime.ReadLog(
                        id,
                        (int)(Number(
                            AutomationParameterNames.MaxLines,
                            OutputReadLimits.MaxLogLines,
                            OutputReadLimits.MinLines
                        ) ?? AutomationDefaults.LogLines)
                    );
                    return log is null
                        ? CatalogTools.Result(AutomationMessages.ManagedAppNotFound, true)
                        : CatalogTools.Result(JsonSerializer.Serialize(log, RuntimeJson.Default.LogObservation));
                case GetLogFilePathTool:
                    var path = runtime.ReadLog(id, 1);
                    return path is null
                        ? CatalogTools.Result(AutomationMessages.ManagedAppNotFound, true)
                        : CatalogTools.Result(
                            JsonSerializer.Serialize(LogPathObservation.From(path), RuntimeJson.Default.LogPathObservation)
                        );
                case GetStepOutputTool:
                    var page = runtime.ReadOutput(
                        id,
                        RequiredString(AutomationParameterNames.StepId),
                        Number(AfterSequenceParameter, long.MaxValue),
                        (int)(Number(AutomationParameterNames.Limit, OutputReadLimits.MaxStepLines, OutputReadLimits.MinLines) ??
                              OutputReadLimits.DefaultStepLines)
                    );
                    return page is null
                        ? MissingStep()
                        : CatalogTools.Result(JsonSerializer.Serialize(page, RuntimeJson.Default.OutputPage));
                case ClearStepOutputTool:
                    return runtime.ClearOutput(id, RequiredString(AutomationParameterNames.StepId))
                        ? CatalogTools.Result("""{"cleared":true}""")
                        : MissingStep();
                case WaitForStatusTool:
                    if (!arguments.TryGetValue(StatusesParameter, out var supplied) || supplied.ValueKind != JsonValueKind.Array)
                    {
                        throw new ArgumentException("Supply a nonempty array of lifecycle state names.");
                    }

                    var states = supplied.EnumerateArray()
                        .Select(static value =>
                            {
                                if (value.ValueKind == JsonValueKind.String && Enum.GetNames<ProcessState>()
                                        .FirstOrDefault(name => string.Equals(
                                            name,
                                            value.GetString(),
                                            StringComparison.OrdinalIgnoreCase
                                        )
                                        ) is { } name)
                                {
                                    return Enum.Parse<ProcessState>(name);
                                }

                                throw new ArgumentException("Unknown lifecycle state.");
                            }
                        )
                        .ToArray();
                    var result = await runtime.WaitForStatusAsync(
                        id,
                        states,
                        Number(AfterTransitionParameter, long.MaxValue),
                        TimeSpan.FromSeconds(Number(TimeoutSecondsParameter, MaxWaitSeconds) ?? DefaultStatusTimeoutSeconds),
                        cancellationToken
                    );
                    return result is null
                        ? CatalogTools.Result(AutomationMessages.ManagedAppNotFound, true)
                        : CatalogTools.Result(
                            JsonSerializer.Serialize(
                                new WaitObservation(result.Outcome, result.Observation?.Snapshot ?? runtime.Get(id) ?? initial),
                                ToolJson.Default.WaitObservation
                            )
                        );
                default:
                    return CatalogTools.Result("Unknown tool.", true);
            }
        }
        catch (ArgumentException exception)
        {
            return CatalogTools.Result(exception.Message, true);
        }

        string RequiredString(string name)
            => arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String &&
               value.GetString() is { Length: > 0 } text
                ? text
                : throw new ArgumentException($"Supply {name}.");

        long? Number(string name, long maximum, long minimum = 0)
        {
            if (!arguments.TryGetValue(name, out var value))
            {
                return null;
            }

            return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= minimum &&
                   number <= maximum
                ? number
                : throw new ArgumentException($"{name} must be an integer between {minimum} and {maximum}.");
        }

        async Task<CallToolResult> RunAsync(Func<Task<WorkResult>> command)
        {
            var wait = Number(AutomationParameterNames.Wait, int.MaxValue) ?? AutomationDefaults.WaitSeconds;
            var operation = command();
            WorkResult? result = null;
            if (wait != 0)
            {
                try
                {
                    result = await ActionWait.WaitAsync(operation, wait, cancellationToken);
                }
                catch (TimeoutException)
                {
                    // The runtime owns the accepted action.
                }
            }

            return CatalogTools.Result(
                JsonSerializer.Serialize(
                    new ToolActionObservation(result is null, runtime.Describe(id) ?? initial, result?.Detail),
                    ToolJson.Default.ToolActionObservation
                ),
                result is { Succeeded: false }
            );
        }
    }

    private static CallToolResult MissingStep() => CatalogTools.Result("Application step was not found.", true);

    private static Tool Create(string name, string description, string fields, string? required = null)
    {
        var requiredFields = required is null
            ? $"\"{AutomationParameterNames.Id}\""
            : $"\"{AutomationParameterNames.Id}\",\"{required}\"";
        var optionalProperties = fields.Length == 2 ? "" : "," + fields[1..^1];
        var schema = $$"""
                       {"type":"object","required":[{{requiredFields}}],"properties":{"{{AutomationParameterNames.Id}}":{"type":"string"}{{optionalProperties}}},"additionalProperties":false}
                       """;
        return new()
        {
            Name = name,
            Description = description,
            InputSchema = JsonSerializer.Deserialize(schema, AutomationJson.Default.JsonElement)
        };
    }
}

internal sealed record ToolActionObservation(bool Pending, RunSnapshot Snapshot, string? Failure);

internal sealed record WaitObservation(WaitOutcome Outcome, RunSnapshot Snapshot);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ToolActionObservation))]
[JsonSerializable(typeof(WaitObservation))]
internal partial class ToolJson : JsonSerializerContext;