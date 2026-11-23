namespace ProcessYard.Core.Transitions;

public sealed record Transition<T>(long Sequence, ProcessState State, T Snapshot, bool Exited);

public sealed record TransitionResult<T>(WaitOutcome Outcome, Transition<T>? Observation);