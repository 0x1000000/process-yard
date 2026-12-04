namespace ProcessYard.Core.Runtime;

internal sealed class StartPreparationOrder
{
    private readonly Dictionary<string, Item> _items = new(StringComparer.OrdinalIgnoreCase);

    internal StartPreparationOrder(IEnumerable<StartOccurrence> occurrences)
    {
        // Reserve future app steps in traversal order. The runtime-wide queue still handles
        // contention with shared group steps, cleanup, and other start operations.
        var locks = new PreparationLocks();
        var previousByTarget = new Dictionary<string, Task>(StringComparer.OrdinalIgnoreCase);
        foreach (var work in occurrences)
        {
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

    internal void Finish(StartOccurrence work)
    {
        if (this.GetItem(work) is { } item)
        {
            item.Finish();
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
