using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;

namespace ProcessYard.App.Settings;

internal sealed record LifecycleNotice(string TargetId, string Message);

internal sealed class LifecycleNoticeTracker
{
    private readonly Dictionary<string, RunSnapshot> _previous = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _announcedStarts = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<LifecycleNotice> Observe(IEnumerable<RunSnapshot> observations, bool enabled)
    {
        var notices = new List<LifecycleNotice>();
        foreach (var target in observations.DistinctBy(static snapshot => snapshot.TargetId, StringComparer.OrdinalIgnoreCase))
        {
            this._previous.TryGetValue(target.TargetId, out var prior);
            if (prior is null || prior.StartedAt != target.StartedAt || prior.TransitionSequence > target.TransitionSequence)
            {
                this._announcedStarts.Remove(target.TargetId);
            }

            this._previous[target.TargetId] = target;

            // Initial observations are a baseline when a client attaches to an existing manager.
            if (prior is null)
            {
                if (IsStarted(target.State))
                {
                    this._announcedStarts.Add(target.TargetId);
                }

                continue;
            }

            if (target.TransitionSequence == prior.TransitionSequence && target.StartedAt == prior.StartedAt)
            {
                continue;
            }

            if (IsStarted(target.State) && this._announcedStarts.Add(target.TargetId))
            {
                if (enabled)
                {
                    notices.Add(new(target.TargetId, "Started"));
                }

                continue;
            }

            if (enabled && target.FinishedAt is not null && target.FinishedAt != prior.FinishedAt)
            {
                if (target.State == ProcessState.Failed)
                {
                    notices.Add(new(target.TargetId, "Failed"));
                }
                else if (target.State is ProcessState.Stopped or ProcessState.Completed &&
                         this._announcedStarts.Contains(target.TargetId))
                {
                    notices.Add(new(target.TargetId, "Stopped"));
                }
            }
        }

        return notices;
    }

    private static bool IsStarted(ProcessState state) => state is ProcessState.Running or ProcessState.Processing
        or ProcessState.WaitingAfterSuccess or ProcessState.WaitingAfterFailure;
}