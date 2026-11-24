using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ProcessYard.Core;
using ProcessYard.Core.Logs;
using ProcessYard.Core.Runtime;

namespace ProcessYard.Automation;

internal static class RuntimeRoutes
{
    internal static void MapRuntimeRoutes(this IEndpointRouteBuilder routes, RuntimeManager runtime)
    {
        var group = routes.MapGroup(AutomationPaths.ManagedApps);
        group.MapPost(AutomationPaths.Start, context => ExecuteAsync(context, runtime.StartAsync));
        group.MapPost(AutomationPaths.Restart, context => ExecuteAsync(context, runtime.RestartAsync));
        group.MapPost(
            AutomationPaths.Stop,
            context => ExecuteAsync(
                context,
                async entryId =>
                {
                    await runtime.StopAsync(entryId);
                    return new(true);
                }
            )
        );
        group.MapGet(
            AutomationPaths.StepOutput,
            async context =>
            {
                var id = RouteValue(context, AutomationParameterNames.Id);
                var stepId = RouteValue(context, AutomationParameterNames.StepId);
                if (!TryReadNumber(
                        context,
                        AutomationParameterNames.Limit,
                        OutputReadLimits.DefaultStepLines,
                        OutputReadLimits.MinLines,
                        OutputReadLimits.MaxStepLines,
                        out var limit
                    ) || !TryReadNumber(
                        context,
                        AutomationParameterNames.After,
                        -1,
                        0,
                        long.MaxValue,
                        out var after
                    ))
                {
                    await Error(
                            $"Limit must be between {OutputReadLimits.MinLines} and {OutputReadLimits.MaxStepLines} and after must be nonnegative.",
                            StatusCodes.Status400BadRequest
                        )
                        .ExecuteAsync(context);
                    return;
                }

                var page = runtime.ReadOutput(id, stepId, after < 0 ? null : after, (int)limit);
                var response = page is null
                    ? Error("Application or step was not found.", StatusCodes.Status404NotFound)
                    : Results.Json(page, RuntimeJson.Default.OutputPage);
                await response.ExecuteAsync(context);
            }
        );

        group.MapGet(AutomationPaths.LogOutput, context => WriteLogAsync(context, pathOnly: false));
        group.MapGet(AutomationPaths.LogFilePath, context => WriteLogAsync(context, pathOnly: true));

        Task WriteLogAsync(HttpContext context, bool pathOnly)
        {
            if (!pathOnly && !TryReadNumber(
                    context,
                    AutomationParameterNames.MaxLines,
                    AutomationDefaults.LogLines,
                    OutputReadLimits.MinLines,
                    OutputReadLimits.MaxLogLines,
                    out _
                ))
            {
                return Error(
                        $"maxLines must be between {OutputReadLimits.MinLines} and {OutputReadLimits.MaxLogLines}.",
                        StatusCodes.Status400BadRequest
                    )
                    .ExecuteAsync(context);
            }

            TryReadNumber(
                context,
                AutomationParameterNames.MaxLines,
                AutomationDefaults.LogLines,
                OutputReadLimits.MinLines,
                OutputReadLimits.MaxLogLines,
                out var maxLines
            );
            var observation = runtime.ReadLog(RouteValue(context, AutomationParameterNames.Id), pathOnly ? 1 : (int)maxLines);
            IResult response = observation is null ? Error("Application was not found.", StatusCodes.Status404NotFound) :
                pathOnly ? Results.Json(LogPathObservation.From(observation), RuntimeJson.Default.LogPathObservation) :
                Results.Json(observation, RuntimeJson.Default.LogObservation);
            return response.ExecuteAsync(context);
        }

        async Task ExecuteAsync(HttpContext context, Func<string, Task<WorkResult>> command)
        {
            var result = await RunAsync(context, runtime, RouteValue(context, AutomationParameterNames.Id), command);
            await result.ExecuteAsync(context);
        }
    }

    private static string RouteValue(HttpContext context, string name) => (string)context.Request.RouteValues[name]!;

    private static async Task<IResult> RunAsync(
        HttpContext context,
        RuntimeManager runtime,
        string id,
        Func<string, Task<WorkResult>> command)
    {
        if (!TryReadNumber(
                context,
                AutomationParameterNames.Wait,
                AutomationDefaults.WaitSeconds,
                0,
                int.MaxValue,
                out var wait
            ))
        {
            return Error("Wait must be a nonnegative number of seconds.", StatusCodes.Status400BadRequest);
        }

        if (runtime.Get(id) is not { } initial)
        {
            return Error("Application was not found.", StatusCodes.Status404NotFound);
        }

        var operation = command(id);
        if (wait == 0)
        {
            return Pending();
        }

        try
        {
            var result = await ActionWait.WaitAsync(operation, wait, context.RequestAborted);
            return Results.Json(
                new ActionObservation(runtime.Describe(id) ?? initial, result.Detail),
                RuntimeJson.Default.ActionObservation,
                statusCode: result.Succeeded ? StatusCodes.Status200OK : StatusCodes.Status409Conflict
            );
        }
        catch (TimeoutException)
        {
            return Pending();
        }

        IResult Pending()
        {
            context.Response.Headers.Location = $"{AutomationPaths.ManagedApps}/{Uri.EscapeDataString(initial.Id)}";
            return Results.Json(
                new ActionObservation(runtime.Describe(id) ?? initial, null),
                RuntimeJson.Default.ActionObservation,
                statusCode: StatusCodes.Status202Accepted
            );
        }
    }

    private static bool TryReadNumber(
        HttpContext context,
        string key,
        long defaultValue,
        long minimum,
        long maximum,
        out long value)
    {
        if (!context.Request.Query.TryGetValue(key, out var supplied))
        {
            value = defaultValue;
            return true;
        }

        value = defaultValue;
        return supplied.Count == 1 && long.TryParse(supplied[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out value) &&
               value >= minimum && value <= maximum;
    }

    internal static IResult Error(string message, int status) => Results.Json(
        new RuntimeError(message),
        RuntimeJson.Default.RuntimeError,
        statusCode: status
    );
}

internal sealed record ActionObservation(RunSnapshot Snapshot, string? Failure);

internal sealed record RuntimeError(string Error);

internal sealed record LogPathObservation(string Status, string? Path, long Revision, DateTimeOffset? RefreshedAt)
{
    internal static LogPathObservation From(LogObservation observation) => new(
        observation.Status,
        observation.Path,
        observation.Revision,
        observation.RefreshedAt
    );
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ActionObservation))]
[JsonSerializable(typeof(RuntimeError))]
[JsonSerializable(typeof(OutputPage))]
[JsonSerializable(typeof(LogObservation))]
[JsonSerializable(typeof(LogPathObservation))]
internal partial class RuntimeJson : JsonSerializerContext;