using System.Text.Json.Serialization;
using ProcessYard.Core.Logs;
using ProcessYard.Core.Transitions;

namespace ProcessYard.Core.Runtime;

public sealed record RunSnapshot(
    string Id,
    string TargetId,
    ProcessState State,
    int? ExitCode,
    string? Failure,
    long TransitionSequence)
{
    internal const string GroupPreparationFailedActivity = "Group preparation failed";

    public static ScriptRunResult? GetScriptStatus(RunSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return ScriptRunResult.NotRun;
        }

        if (!snapshot.CanStart)
        {
            return null;
        }

        return snapshot.Activity == GroupPreparationFailedActivity || snapshot.State == ProcessState.Failed
            ? ScriptRunResult.Failed
            : snapshot.ScriptResult;
    }

    public StepObservation[]? Steps { get; init; }

    public MonitoringMode OutputMonitoringMode { get; init; }

    public int? StartupTimeoutSeconds { get; init; }

    public LogObservation? LogWatch { get; init; }

    public ScriptRunResult ScriptResult { get; init; }

    public bool IsScheduled { get; init; }

    public string? Activity { get; init; }

    public string? StatusHint { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }

    [JsonIgnore] public int? ProcessId { get; init; }

    public bool CanStart
        => !this.IsScheduled && this.State is ProcessState.Stopped or ProcessState.Completed or ProcessState.Failed;

    public bool CanStop => this.State != ProcessState.Stopping && (this.IsScheduled || !this.CanStart);

    public bool CanRestart => !this.IsScheduled && this.State != ProcessState.Stopping;

    public bool CanOpenUrl => this.State is ProcessState.Running or ProcessState.StartupTimedOut or ProcessState.Processing
        or ProcessState.WaitingAfterSuccess or ProcessState.WaitingAfterFailure;
}