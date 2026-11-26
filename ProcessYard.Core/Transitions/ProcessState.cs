namespace ProcessYard.Core.Transitions;

public enum ProcessState
{
    Stopped,
    Preparing,
    AwaitingStartupKeyword,
    StartupTimedOut,
    Running,
    Processing,
    WaitingAfterSuccess,
    WaitingAfterFailure,
    Stopping,
    Completed,
    Failed,
    WaitingForLock,
    PreparationTimedOut,
    CleaningUp
}