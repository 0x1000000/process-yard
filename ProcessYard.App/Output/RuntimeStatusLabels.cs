using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;

namespace ProcessYard.App.Output;

internal static class RuntimeStatusLabels
{
    internal static bool HasLiveElapsedTime(RunSnapshot snapshot, bool runApplication)
        => snapshot.State != ProcessState.WaitingForLock && (runApplication
            ? snapshot.IsScheduled || snapshot.State == ProcessState.Preparing
            : !snapshot.IsScheduled && !snapshot.CanStart && snapshot.StartedAt.HasValue && !snapshot.FinishedAt.HasValue);

    internal static string? ElapsedText(RuntimeManager? runtime, RunSnapshot? snapshot, bool runApplication)
    {
        if (snapshot is null)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        if (runApplication)
        {
            return HasLiveElapsedTime(snapshot, true) && runtime?.GetPreparationElapsed(snapshot.Id, now) is { } total
                ? RunElapsedTime.Format(total)
                : null;
        }

        if (snapshot.IsScheduled || snapshot.Activity == RunSnapshot.GroupPreparationFailedActivity ||
            snapshot.StartedAt is not { } started)
        {
            return null;
        }

        var result = RunSnapshot.GetScriptStatus(snapshot);
        DateTimeOffset? end = HasLiveElapsedTime(snapshot, false) ? now :
            result is ScriptRunResult.Succeeded or ScriptRunResult.Failed ? snapshot.FinishedAt : null;
        return end is { } finished ? RunElapsedTime.Format(RunElapsedTime.Between(started, finished)) : null;
    }

#pragma warning disable CS8524 // Runtime snapshots contain only defined process states.
    internal static string GetLabel(ProcessState state) => state switch
    {
        ProcessState.Stopped => "Stopped",
        ProcessState.CleaningUp => "Cleaning up",
        ProcessState.PreparationTimedOut => "Timed out",
        ProcessState.WaitingForLock => "Waiting for lock",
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
