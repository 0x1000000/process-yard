using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;

namespace ProcessYard.Automation;

internal static class RuntimeTools
{
    internal const string SendAppInputTool = "send_app_input";
    private const string WaitForOutputTool = "wait_for_output";
    private const string TextParameter = "text";
    internal const string StartTool = "start_managed_app";
    private const string StopTool = "stop_managed_app";
    internal const string RestartTool = "restart_managed_app";
    internal const string EnvironmentParameter = "environment";
    internal const string AdditionalArgumentsParameter = "additionalArguments";
    private const string GetStepOutputTool = "get_step_output";
    private const string ClearStepOutputTool = "clear_step_output";
    private const string GetLogOutputTool = "get_log_output";
    private const string SearchOutputTool = "search_output";
    private const string GetLogFilePathTool = "get_log_file_path";
    private const string WaitForStatusTool = "wait_for_managed_app_status";
    private const string StatusesParameter = "statuses";
    private const string AfterSequenceParameter = "afterSequence";
    private const string ThroughSequenceParameter = "throughSequence";
    private const string LineRegexParameter = "lineRegex";
    private const string PatternParameter = "pattern";
    private const string ExistsOnlyParameter = "existsOnly";
    private const string MaxMatchesParameter = "maxMatches";
    private const string WatchingLogStatus = "watching";
    private const string AfterTransitionParameter = "afterTransition";
    private const string TimeoutSecondsParameter = "timeoutSeconds";
    private const int DefaultStatusTimeoutSeconds = 60;
    private const int MaxWaitSeconds = 2_147_483;

    private static readonly string ActionWaitSchema = "{" + AutomationToolSchemas.WaitProperty + "}";

    private static readonly string LaunchActionSchema = $$$"""
                                                           { {{{AutomationToolSchemas.WaitProperty}}},
                                                             "{{{EnvironmentParameter}}}":{"type":"object","additionalProperties":{"type":"string"},"description":"Per-run environment overrides for the application and its own scripts."},
                                                             "{{{AdditionalArgumentsParameter}}}":{"type":"array","items":{"type":"string"},"description":"Arguments appended to the configured main launch arguments."} }
                                                           """;

    private static readonly string RegexSchema = FormattableString.Invariant(
        $$$"""{"type":"string","maxLength":{{{OutputRegex.MaxPatternCharacters}}},"description":"{{{OutputRegex.DialectDescription}}}"}"""
    );

    internal static IReadOnlyList<Tool> Tools { get; } =
    [
        Create(
            SendAppInputTool,
            "Send one line to a running managed app with stdin enabled. A newline is appended automatically. Returns true when written or false when stdin is unavailable.",
            $$$"""{"{{{TextParameter}}}":{"type":"string"}}""",
            TextParameter
        ),
        Create(
            WaitForOutputTool,
            "Wait for an exact, case-sensitive stdout or stderr line from a managed app's launch. Searches retained output first. For a shell command, have the command emit a unique completion marker on its own line, then wait for that marker. Include the exit status in the marker if needed.",
            FormattableString.Invariant(
                $$$"""{"{{{TextParameter}}}":{"type":"string"},"{{{TimeoutSecondsParameter}}}":{"type":"integer","minimum":0,"maximum":{{{MaxWaitSeconds}}}},"{{{AfterSequenceParameter}}}":{"type":"integer","minimum":0}}"""
            ),
            TextParameter,
            TimeoutSecondsParameter
        ),
        Create(StartTool, "Start an application or link.", LaunchActionSchema),
        Create(StopTool, "Stop an application or link.", ActionWaitSchema),
        Create(RestartTool, "Restart an application or link.", LaunchActionSchema),
        Create(
            GetStepOutputTool,
            "Read a page of retained preparation, launch, or cleanup step output. With lineRegex, scan from oldest to newest and return each matching line once. Continue with nextAfterSequence as afterSequence and newestSequence as throughSequence. An empty page can include a continuation cursor.",
            FormattableString.Invariant(
                $$$"""{"{{{AutomationParameterNames.StepId}}}":{"type":"string"},"{{{AfterSequenceParameter}}}":{"type":"integer","minimum":0},"{{{ThroughSequenceParameter}}}":{"type":"integer","minimum":0,"description":"Optional inclusive endpoint for a filtered scan."},"{{{AutomationParameterNames.Limit}}}":{"type":"integer","minimum":{{{OutputReadLimits.MinLines}}},"maximum":{{{OutputReadLimits.MaxStepLines}}}},"{{{LineRegexParameter}}}":{{{RegexSchema}}}}"""
            ),
            AutomationParameterNames.StepId
        ),
        Create(
            ClearStepOutputTool,
            "Clear retained output from a preparation, launch, or cleanup step.",
            $$$"""{"{{{AutomationParameterNames.StepId}}}":{"type":"string"}}""",
            AutomationParameterNames.StepId
        ),
        Create(
            GetLogOutputTool,
            "Read the current watched log tail. With lineRegex, return up to maxLines of the newest matching lines in chronological order. Each matching line appears once.",
            FormattableString.Invariant(
                $$$"""{"{{{AutomationParameterNames.MaxLines}}}":{"type":"integer","minimum":{{{OutputReadLimits.MinLines}}},"maximum":{{{OutputReadLimits.MaxLogLines}}}},"{{{LineRegexParameter}}}":{{{RegexSchema}}}}"""
            )
        ),
        Create(
            SearchOutputTool,
            "Search retained step output or the watched log tail as one text joined by LF. Matches can span lines and include zero-based UTF-16 offsets and bounded excerpts. Use existsOnly to stop at the first match and return no excerpts. complete is false if a limit prevents returning all requested results. found is null if the search cannot determine whether a match exists. sourceTruncated indicates that earlier text was omitted before the search.",
            FormattableString.Invariant(
                $$$"""{"{{{AutomationParameterNames.StepId}}}":{"type":"string","description":"Step to search. Omit to search the watched log tail."},"{{{PatternParameter}}}":{{{RegexSchema}}},"{{{ExistsOnlyParameter}}}":{"type":"boolean","default":false},"{{{MaxMatchesParameter}}}":{"type":"integer","minimum":1,"maximum":{{{OutputRegex.MaxMatches}}},"default":{{{OutputRegex.MaxMatches}}}}}"""
            ),
            PatternParameter
        ),
        Create(GetLogFilePathTool, "Read the selected log path and watch status.", "{}"),
        Create(
            WaitForStatusTool,
            "Wait for the first matching lifecycle transition, including CleaningUp.",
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

        if (call.Name is SendAppInputTool or WaitForOutputTool)
        {
            if (!arguments.TryGetValue(TextParameter, out var suppliedText) || suppliedText.ValueKind != JsonValueKind.String ||
                suppliedText.GetString() is not { } text || text.Contains('\r') || text.Contains('\n'))
            {
                return CatalogTools.Result("text must be a single line.", true);
            }

            var appId = resolved.Id ?? requested;
            try
            {
                if (call.Name == SendAppInputTool)
                {
                    var written = await runtime.SendAppInputAsync(appId, text, cancellationToken);
                    return CatalogTools.Result(written ? "true" : "false");
                }

                if (Number(TimeoutSecondsParameter, MaxWaitSeconds) is not { } timeoutSeconds)
                {
                    return CatalogTools.Result("timeoutSeconds is required.", true);
                }

                var result = await runtime.WaitForOutputAsync(
                    appId,
                    text,
                    Number(AfterSequenceParameter, long.MaxValue) ?? 0,
                    TimeSpan.FromSeconds(timeoutSeconds),
                    cancellationToken
                );
                return CatalogTools.Result(JsonSerializer.Serialize(result, ToolJson.Default.OutputWaitResult));
            }
            catch (TimeoutException exception)
            {
                return CatalogTools.Result(exception.Message, true);
            }
            catch (ArgumentException exception)
            {
                return CatalogTools.Result(exception.Message, true);
            }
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
                case RestartTool:
                    if (!TryReadRunOptions(arguments, out var options, out var invalidOptions))
                    {
                        return CatalogTools.Result(invalidOptions, true);
                    }

                    return await RunAsync(
                        () => call.Name == StartTool ? runtime.StartAsync(id, options) : runtime.RestartAsync(id, options),
                        observeImmediateFailure: options is not null
                    );
                case StopTool:
                    return await RunAsync(async () =>
                        {
                            await runtime.StopAsync(id);
                            return new(true);
                        }
                    );
                case GetLogOutputTool:
                    var maxLines = (int)(Number(
                        AutomationParameterNames.MaxLines,
                        OutputReadLimits.MaxLogLines,
                        OutputReadLimits.MinLines
                    ) ?? AutomationDefaults.LogLines);
                    if (arguments.ContainsKey(LineRegexParameter))
                    {
                        if (!OutputRegex.TryCreate(
                                Pattern(LineRegexParameter),
                                cancellationToken,
                                out var filter,
                                out var filterError
                            ))
                        {
                            return CatalogTools.Result(filterError, true);
                        }

                        var retained = runtime.ReadRetainedLog(id);
                        return retained is null
                            ? CatalogTools.Result(AutomationMessages.ManagedAppNotFound, true)
                            :
                            filter.Filter(retained, maxLines) is { } filteredLog
                                ?
                                CatalogTools.Result(JsonSerializer.Serialize(filteredLog, RuntimeJson.Default.LogObservation))
                                : CatalogTools.Result(OutputRegex.ScanLimitMessage, true);
                    }

                    var log = runtime.ReadLog(id, maxLines);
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
                    var stepId = RequiredString(AutomationParameterNames.StepId);
                    var after = Number(AfterSequenceParameter, long.MaxValue);
                    var limit = (int)(Number(
                        AutomationParameterNames.Limit,
                        OutputReadLimits.MaxStepLines,
                        OutputReadLimits.MinLines
                    ) ?? OutputReadLimits.DefaultStepLines);
                    var through = Number(ThroughSequenceParameter, long.MaxValue);
                    if (arguments.ContainsKey(LineRegexParameter))
                    {
                        if (!OutputRegex.TryCreate(
                                Pattern(LineRegexParameter),
                                cancellationToken,
                                out var filter,
                                out var filterError
                            ))
                        {
                            return CatalogTools.Result(filterError, true);
                        }

                        var retained = runtime.ReadRetainedOutput(id, stepId);
                        return retained is null
                            ? MissingStep()
                            :
                            filter.Filter(retained, after, through, limit) is { } filteredPage
                                ?
                                CatalogTools.Result(JsonSerializer.Serialize(filteredPage, ToolJson.Default.FilteredOutputPage))
                                : CatalogTools.Result(OutputRegex.ScanLimitMessage, true);
                    }

                    if (through is not null)
                    {
                        return CatalogTools.Result("throughSequence requires lineRegex.", true);
                    }

                    var page = runtime.ReadOutput(id, stepId, after, limit);
                    return page is null
                        ? MissingStep()
                        : CatalogTools.Result(JsonSerializer.Serialize(page, RuntimeJson.Default.OutputPage));
                case SearchOutputTool:
                    return SearchOutput();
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
        catch (RegexMatchTimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return CatalogTools.Result(OutputRegex.ScanLimitMessage, true);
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

        string Pattern(string name)
            => arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String &&
               value.GetString() is { } pattern
                ? pattern
                : throw new ArgumentException($"Supply {name} as a string.");

        CallToolResult SearchOutput()
        {
            var existsOnly = arguments.TryGetValue(ExistsOnlyParameter, out var value) && (value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new ArgumentException($"Supply {ExistsOnlyParameter} as a boolean.")
            });
            var maxMatches = (int)(Number(MaxMatchesParameter, OutputRegex.MaxMatches, 1) ?? OutputRegex.MaxMatches);
            if (!OutputRegex.TryCreate(Pattern(PatternParameter), cancellationToken, out var search, out var error))
            {
                return CatalogTools.Result(error, true);
            }

            OutputRegexSearch result;
            if (arguments.ContainsKey(AutomationParameterNames.StepId))
            {
                var output = runtime.ReadRetainedOutput(id, RequiredString(AutomationParameterNames.StepId));
                if (output is null)
                {
                    return MissingStep();
                }

                result = search.Search(output.Entries.Select(static line => line.Text), output.Truncated, existsOnly, maxMatches);
            }
            else
            {
                var log = runtime.ReadRetainedLog(id);
                if (log is not { Status: WatchingLogStatus })
                {
                    return CatalogTools.Result("The watched log is unavailable.", true);
                }

                result = search.Search(log.Lines, log.Truncated, existsOnly, maxMatches);
            }

            return CatalogTools.Result(JsonSerializer.Serialize(result, ToolJson.Default.OutputRegexSearch));
        }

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

        async Task<CallToolResult> RunAsync(Func<Task<WorkResult>> command, bool observeImmediateFailure = false)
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
            else if (observeImmediateFailure && operation.IsCompletedSuccessfully &&
                     operation.Result is { Succeeded: false } failure)
            {
                // Report preflight failures even when the caller only asked for submission.
                result = failure;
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

    private static bool TryReadRunOptions(
        IDictionary<string, JsonElement> arguments,
        out RunOptions? options,
        [NotNullWhen(false)] out string? error)
    {
        options = null;
        error = null;
        var environment = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        if (arguments.TryGetValue(EnvironmentParameter, out var variables))
        {
            if (variables.ValueKind != JsonValueKind.Object)
            {
                error = "environment must be an object with string values.";
                return false;
            }

            foreach (var variable in variables.EnumerateObject())
            {
                if (!TryAddVariable(variable, environment))
                {
                    error = "environment requires unique nonempty names without '=' or NUL, and string values without NUL.";
                    return false;
                }
            }
        }

        var additionalArguments = ImmutableArray.CreateBuilder<string>();
        if (arguments.TryGetValue(AdditionalArgumentsParameter, out var supplied))
        {
            if (supplied.ValueKind != JsonValueKind.Array)
            {
                error = "additionalArguments must be an array of strings.";
                return false;
            }

            foreach (var item in supplied.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } value || value.Contains('\0'))
                {
                    error = "additionalArguments must contain only strings without NUL.";
                    return false;
                }

                additionalArguments.Add(value);
            }
        }

        if (environment.Count != 0 || additionalArguments.Count != 0)
        {
            options = new(environment.ToImmutable(), additionalArguments.ToImmutable());
        }

        return true;

        static bool TryAddVariable(JsonProperty variable, ImmutableDictionary<string, string>.Builder environment)
            => variable.Name.Length != 0 && variable.Name.AsSpan().IndexOfAny('=', '\0') < 0 &&
               variable.Value.ValueKind == JsonValueKind.String && variable.Value.GetString() is { } value &&
               !value.Contains('\0') && environment.TryAdd(variable.Name, value);
    }

    private static CallToolResult MissingStep() => CatalogTools.Result("Application step was not found.", true);

    private static Tool Create(string name, string description, string fields, params string[] required)
    {
        var requiredFields = string.Join(
            ",",
            required.Prepend(AutomationParameterNames.Id).Select(static field => $"\"{field}\"")
        );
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
[JsonSerializable(typeof(OutputWaitResult))]
[JsonSerializable(typeof(FilteredOutputPage))]
[JsonSerializable(typeof(OutputRegexSearch))]
internal partial class ToolJson : JsonSerializerContext;