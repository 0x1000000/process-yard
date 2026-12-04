namespace ProcessYard.Core.Runtime;

internal readonly record struct LifecycleAvailability(int StartCount, int RestartCount, int StopCount)
{
    public static LifecycleAvailability ForEntry(RunSnapshot? snapshot)
        => snapshot is null
            ? default
            : new(snapshot.CanStart ? 1 : 0, snapshot.CanStop && snapshot.CanRestart ? 1 : 0, snapshot.CanStop ? 1 : 0);
}