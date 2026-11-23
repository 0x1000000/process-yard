using System.Collections.Immutable;
using ProcessYard.Core.Transitions;

namespace ProcessYard.Core.Runtime;

public sealed record GroupCounters(
    int Rows,
    int Running,
    int Stopped,
    int Scheduled,
    int Preparing,
    int Stopping,
    int Failed,
    int Completed)
{
    public static IReadOnlyDictionary<string, GroupCounters> Build(Catalog catalog, IEnumerable<RunSnapshot> observations)
        => Build(catalog, observations, out _);

    public static IReadOnlyDictionary<string, GroupCounters> Build(
        Catalog catalog,
        IEnumerable<RunSnapshot> observations,
        out GroupCounters root)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var states = observations.ToDictionary(static state => state.Id, comparer);
        var entries = catalog.Applications.ToDictionary(static entry => entry.Id, comparer);
        var groups = catalog.Groups.ToLookup(static group => group.GroupBehavior?.GroupId, comparer);
        var placements = catalog.Applications.ToLookup(static entry => entry.GroupBehavior?.GroupId, comparer);
        var results = new Dictionary<string, GroupCounters>(comparer);
        (root, _) = Count(null);
        return results;

        (GroupCounters Counts, bool HasApplication) Count(string? parent)
        {
            var rows = 0;
            var running = 0;
            var waitingAfterSuccess = 0;
            var stopped = 0;
            var scheduled = 0;
            var preparing = 0;
            var groupPreparation = 0;
            var scriptsRunning = 0;
            var awaitingReadiness = 0;
            var stopping = 0;
            var failed = 0;
            var completed = 0;
            var cancelled = 0;
            var notRun = 0;
            var hasApplication = false;
            var lifecycle = ImmutableDictionary.CreateBuilder<ProcessState, int>();
            foreach (var group in groups[parent])
            {
                var (child, supervised) = Count(group.Id);
                rows += child.Rows;
                running += child.Running;
                waitingAfterSuccess += child.WaitingAfterSuccess;
                stopped += child.Stopped;
                scheduled += child.Scheduled;
                preparing += child.Preparing;
                groupPreparation += child.GroupPreparation;
                scriptsRunning += child.ScriptsRunning;
                awaitingReadiness += child.AwaitingReadiness;
                stopping += child.Stopping;
                failed += child.Failed;
                completed += child.Completed;
                cancelled += child.Cancelled;
                notRun += child.NotRun;
                hasApplication |= supervised;
                foreach (var (state, count) in child.LifecycleTotals)
                {
                    AddLifecycle(state, count);
                }
            }

            foreach (var entry in placements[parent])
            {
                rows++;
                var target = entry.TargetId is { } targetId ? entries[targetId] : entry;
                hasApplication |= target.RunApplication;
                var snapshot = states.GetValueOrDefault(entry.Id);
                var state = snapshot?.State ?? ProcessState.Stopped;
                AddLifecycle(state, 1);
                if (snapshot?.Activity == "Preparing group")
                {
                    preparing++;
                    groupPreparation++;
                    continue;
                }

                if (snapshot?.IsScheduled == true)
                {
                    scheduled++;
                    continue;
                }

                if (!target.RunApplication && RunSnapshot.GetScriptStatus(snapshot) is { } scriptStatus)
                {
                    switch (scriptStatus)
                    {
                        case ScriptRunResult.Succeeded:
                            completed++;
                            break;
                        case ScriptRunResult.Failed:
                            failed++;
                            break;
                        case ScriptRunResult.Cancelled:
                            cancelled++;
                            break;
                        case ScriptRunResult.NotRun:
                            notRun++;
                            break;
                    }

                    continue;
                }

                switch (state)
                {
                    case ProcessState.Stopped:
                        if (target.RunApplication)
                        {
                            stopped++;
                        }

                        break;
                    case ProcessState.Preparing:
                        preparing++;
                        if (!target.RunApplication)
                        {
                            scriptsRunning++;
                        }

                        break;
                    case ProcessState.AwaitingStartupKeyword:
                        preparing++;
                        awaitingReadiness++;
                        break;
                    case ProcessState.Stopping:
                        stopping++;
                        break;
                    case ProcessState.Completed:
                        completed++;
                        break;
                    case ProcessState.Failed:
                        failed++;
                        break;
                    case ProcessState.Running:
                    case ProcessState.StartupTimedOut:
                    case ProcessState.Processing:
                    case ProcessState.WaitingAfterFailure:
                        running++;
                        break;
                    case ProcessState.WaitingAfterSuccess:
                        running++;
                        waitingAfterSuccess++;
                        break;
                }
            }

            var counts = new GroupCounters(
                rows,
                running,
                stopped,
                scheduled,
                preparing,
                stopping,
                failed,
                completed
            )
            {
                HasApplication = hasApplication,
                WaitingAfterSuccess = waitingAfterSuccess,
                GroupPreparation = groupPreparation,
                ScriptsRunning = scriptsRunning,
                AwaitingReadiness = awaitingReadiness,
                Cancelled = cancelled,
                NotRun = notRun,
                LifecycleTotals = lifecycle.ToImmutable()
            };
            if (parent is not null)
            {
                results.Add(parent, counts);
            }

            return (counts, hasApplication);

            void AddLifecycle(ProcessState state, int count)
            {
                lifecycle[state] = lifecycle.GetValueOrDefault(state) + count;
            }
        }
    }

    public bool HasApplication { get; private init; }

    public int WaitingAfterSuccess { get; private init; }

    public int GroupPreparation { get; private init; }

    public int ScriptsRunning { get; private init; }

    public int AwaitingReadiness { get; private init; }

    public int Cancelled { get; private init; }

    public int NotRun { get; private init; }

    public int ApplicationPreparation => this.Preparing - this.GroupPreparation - this.ScriptsRunning - this.AwaitingReadiness;

    public ImmutableDictionary<ProcessState, int> LifecycleTotals { get; private init; }
        = ImmutableDictionary<ProcessState, int>.Empty;
}
