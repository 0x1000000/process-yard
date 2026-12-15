namespace ProcessYard.Core.Runtime;

internal sealed class StartPreparationOrder
{
    private readonly Lock _groupGate = new();

    private readonly Dictionary<string, List<(string OccurrenceId, PreparationLocks.Request Request)>> _groups = new(
        StringComparer.OrdinalIgnoreCase
    );

    private readonly Dictionary<string, Item> _items = new(StringComparer.OrdinalIgnoreCase);

    internal StartPreparationOrder(IEnumerable<StartOccurrence> occurrences)
    {
        // Reserve group preparations and future app steps in traversal order. The runtime-wide
        // queue still handles actual contention with cleanup and other start operations.
        var locks = new PreparationLocks();
        var previousByTarget = new Dictionary<string, Task>(StringComparer.OrdinalIgnoreCase);
        var groupKeys = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var work in occurrences)
        {
            foreach (var group in work.Prerequisites)
            {
                if (!groupKeys.TryGetValue(group.Id, out var keys))
                {
                    keys = group.PreparationSteps.Where(static step => step.Enabled)
                        .SelectMany(static step => step.GetLockKeys())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    groupKeys.Add(group.Id, keys);
                }

                if (keys.Length != 0)
                {
                    if (!this._groups.TryGetValue(group.Id, out var candidates))
                    {
                        candidates = [];
                        this._groups.Add(group.Id, candidates);
                    }

                    // A group is one script for this start, including when its peers are
                    // top-level apps. Keep a fallback position for each eligible consumer.
                    candidates.Add((work.Occurrence.Id, locks.Enqueue(null, keys, ready: false)));
                }
            }

            if (work.Target.PreparationSteps.IsDefaultOrEmpty)
            {
                continue;
            }

            var requests = new Dictionary<string, PreparationLocks.Request>(StringComparer.OrdinalIgnoreCase);
            foreach (var step in work.Target.PreparationSteps)
            {
                if (step.Enabled && step.GetLockKeys() is { Length: > 0 } keys)
                {
                    requests.Add(step.Id, locks.Enqueue(work.LockScope, keys, ready: false));
                }
            }

            if (requests.Count == 0)
            {
                continue;
            }

            var previous = previousByTarget.GetValueOrDefault(work.Target.Id, Task.CompletedTask);
            var item = new Item(requests, previous);
            this._items.Add(work.Occurrence.Id, item);
            previousByTarget[work.Target.Id] = Task.WhenAll(previous, item.Completion.Task);
        }
    }

    internal Item? GetItem(StartOccurrence work) => this._items.GetValueOrDefault(work.Occurrence.Id);

    internal PreparationLocks.Request? BeginGroup(Group group)
    {
        lock (this._groupGate)
        {
            if (!this._groups.Remove(group.Id, out var candidates))
            {
                return null;
            }

            var request = candidates[0].Request;
            for (var index = 1; index < candidates.Count; index++)
            {
                candidates[index].Request.Dispose();
            }

            request.Activate();
            return request;
        }
    }

    internal void Finish(StartOccurrence work)
    {
        this.GetItem(work)?.Finish();
        lock (this._groupGate)
        {
            foreach (var group in work.Prerequisites)
            {
                if (!this._groups.TryGetValue(group.Id, out var candidates))
                {
                    continue;
                }

                var index = candidates.FindIndex(candidate
                    => StringComparer.OrdinalIgnoreCase.Equals(candidate.OccurrenceId, work.Occurrence.Id)
                );
                candidates[index].Request.Dispose();
                candidates.RemoveAt(index);
                if (candidates.Count == 0)
                {
                    this._groups.Remove(group.Id);
                }
            }
        }
    }

    internal sealed class Item(IReadOnlyDictionary<string, PreparationLocks.Request> requests, Task previous)
    {
        internal IReadOnlyDictionary<string, PreparationLocks.Request> Requests { get; } = requests;

        internal Task Previous { get; } = previous;

        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Finish()
        {
            foreach (var request in this.Requests.Values)
            {
                request.Dispose();
            }

            this.Completion.TrySetResult();
        }
    }
}