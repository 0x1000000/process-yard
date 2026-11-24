using System.Collections.Immutable;

namespace ProcessYard.Core.Transitions;

internal sealed class TransitionHistory<T>
{
    private readonly Lock _gate = new();
    private readonly Queue<Transition<T>> _history = new();
    private TaskCompletionSource _published = NewSignal();
    private long _sequence;

    public Transition<T> Publish(ProcessState state, T snapshot, bool exited = false)
    {
        TaskCompletionSource signal;
        Transition<T> transition;
        lock (this._gate)
        {
            transition = new(++this._sequence, state, snapshot, exited);
            this._history.Enqueue(transition);
            if (this._history.Count > MaxRetainedTransitions)
            {
                this._history.Dequeue();
            }

            signal = this._published;
            this._published = NewSignal();
        }

        signal.TrySetResult();
        return transition;
    }

    public async Task<TransitionResult<T>> WaitAsync(
        IEnumerable<ProcessState> states,
        long? after,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var wanted = states.ToImmutableHashSet();
        if (wanted.Count == 0 || wanted.Any(static state => !Enum.IsDefined(state)))
        {
            throw new ArgumentException("Supply valid process states.", nameof(states));
        }

        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        cancellationToken.ThrowIfCancellationRequested();
        long cursor;
        lock (this._gate)
        {
            cursor = after ?? this._sequence;
            this.ValidateCursor(cursor);
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task published;
            lock (this._gate)
            {
                this.ValidateCursor(cursor);
                foreach (var observation in this._history)
                {
                    if (observation.Sequence <= cursor)
                    {
                        continue;
                    }

                    cursor = observation.Sequence;
                    if (wanted.Contains(observation.State))
                    {
                        return new(WaitOutcome.Matched, observation);
                    }

                    if (observation.Exited)
                    {
                        return new(WaitOutcome.Exited, observation);
                    }
                }

                published = this._published.Task;
            }

            var remaining = timeout - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                return new(WaitOutcome.TimedOut, null);
            }

            try
            {
                await published.WaitAsync(remaining, cancellationToken);
            }
            catch (TimeoutException)
            {
                return new(WaitOutcome.TimedOut, null);
            }
        }
    }

    private void ValidateCursor(long cursor)
    {
        var oldestCursor = this._history.Count == 0 ? 0 : this._history.Peek().Sequence - 1;
        if (cursor < oldestCursor || cursor > this._sequence)
        {
            throw new ArgumentOutOfRangeException(nameof(cursor), "Cursor is expired or out of range.");
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private const int MaxRetainedTransitions = 256;
}