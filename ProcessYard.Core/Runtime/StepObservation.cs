using ProcessYard.Core.Transitions;

namespace ProcessYard.Core.Runtime;

public sealed record StepObservation(
    string Id,
    string Name,
    bool IsLaunch,
    ProcessState State,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    int? ExitCode,
    bool HasOutput,
    bool OutputTruncated);