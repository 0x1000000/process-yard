namespace ProcessYard.Core.Runtime;

internal sealed class PreparationLocks
{
    private readonly Lock _gate = new();
    private readonly List<Request> _queue = [];
    private readonly List<Request> _held = [];
    private int _dispatches;

    internal IDisposable BeginDispatch()
    {
        lock (this._gate)
        {
            this._dispatches++;
        }

        return new Dispatch(this);
    }

    internal Request Enqueue(string? scope, string[] keys, bool ready = true)
    {
        lock (this._gate)
        {
            var request = new Request(this, scope, keys, ready);
            this._queue.Add(request);
            this.Grant();
            return request;
        }
    }

    private void EndDispatch()
    {
        lock (this._gate)
        {
            this._dispatches--;
            this.Grant();
        }
    }

    private void Release(Request request)
    {
        lock (this._gate)
        {
            this._queue.Remove(request);
            this._held.Remove(request);
            this.Grant();
        }
    }

    private void CancelPending(Request request)
    {
        lock (this._gate)
        {
            if (this._queue.Remove(request))
            {
                request.Granted.SetCanceled();
                this.Grant();
            }
        }
    }

    private void Grant()
    {
        if (this._dispatches > 0)
        {
            return;
        }

        for (var index = 0; index < this._queue.Count;)
        {
            var request = this._queue[index];
            if (!request.Ready || this.Blockers(request, index).Any())
            {
                index++;
                continue;
            }

            this._queue.RemoveAt(index);
            this._held.Add(request);
            request.Granted.SetResult();
        }
    }

    private IEnumerable<string> Blockers(Request request, int index)
        => request.Keys.Where(key
            => this._held.Concat(this._queue.Take(index))
                .Any(other => (request.Scope is null || other.Scope is null ||
                               StringComparer.OrdinalIgnoreCase.Equals(request.Scope, other.Scope)) &&
                              other.Keys.Contains(key, StringComparer.OrdinalIgnoreCase)
                )
        );

    internal sealed class Request(PreparationLocks owner, string? scope, string[] keys, bool ready) : IDisposable
    {
        internal string? Scope { get; } = scope;

        internal string[] Keys { get; } = keys;

        internal bool Ready { get; private set; } = ready;

        internal TaskCompletionSource Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal string? GetBlockingKeys()
        {
            lock (owner._gate)
            {
                var index = owner._queue.IndexOf(this);
                return index < 0 ? null : string.Join(", ", owner.Blockers(this, index));
            }
        }

        internal void Activate()
        {
            lock (owner._gate)
            {
                this.Ready = true;
                owner.Grant();
            }
        }

        internal void CancelPending() => owner.CancelPending(this);

        public void Dispose() => owner.Release(this);
    }

    private sealed class Dispatch(PreparationLocks owner) : IDisposable
    {
        public void Dispose() => owner.EndDispatch();
    }
}