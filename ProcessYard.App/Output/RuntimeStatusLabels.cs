using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;

namespace ProcessYard.App.Output;

internal static class RuntimeStatusLabels
{
#pragma warning disable CS8524 // Runtime snapshots contain only defined process states.
    internal static string GetLabel(ProcessState state) => state switch
    {
        ProcessState.Stopped => "Stopped",
        ProcessState.Preparing => "Preparing",
        ProcessState.AwaitingStartupKeyword => "Awaiting startup keyword",
        ProcessState.Running => "Running",
        ProcessState.StartupTimedOut => "Startup timed out",
        ProcessState.Processing => "Processing",
        ProcessState.WaitingAfterSuccess => "Waiting after success",
        ProcessState.WaitingAfterFailure => "Waiting after failure",
        ProcessState.Stopping => "Stopping",
        ProcessState.Failed => "Failed",
        ProcessState.Completed => "Completed"
    };
#pragma warning restore CS8524

#pragma warning disable CS8524 // Runtime snapshots contain only defined script results.
    internal static string GetLabel(ScriptRunResult result) => result switch
    {
        ScriptRunResult.NotRun => "Not run yet",
        ScriptRunResult.Succeeded => "Succeeded",
        ScriptRunResult.Failed => "Failed",
        ScriptRunResult.Cancelled => "Cancelled"
    };
#pragma warning restore CS8524
}