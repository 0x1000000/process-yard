namespace ProcessYard.Core.Runtime;

public sealed record OutputWaitResult(OutputWaitOutcome Outcome, OutputLine? Match = null);
