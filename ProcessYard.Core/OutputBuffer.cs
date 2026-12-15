using System.Collections.Immutable;
using ProcessYard.Core.Runtime;

namespace ProcessYard.Core;

public sealed record OutputLine(
    long Sequence,
    DateTimeOffset Timestamp,
    OutputStream Stream,
    string TargetId,
    string StepId,
    string Text);

public sealed record OutputPage(ImmutableArray<OutputLine> Entries, long? OldestSequence, long? NewestSequence, bool Truncated);

internal sealed class OutputBuffer(string targetId, string stepId, int lineLimit, int characterLimit)
{
    private readonly Lock _gate = new();
    private readonly Queue<OutputLine> _lines = new();
    private readonly int _lineLimit = RequirePositive(lineLimit);
    private readonly int _characterLimit = RequirePositive(characterLimit);
    private readonly List<LineWaiter> _waiters = [];
    private bool _completed;
    private long _characters;
    private long _sequence;
    private bool _truncated;
    private (int? Limit, OutputPage Page)? _tail;

    public void Append(OutputStream stream, string text, DateTimeOffset timestamp)
    {
        lock (this._gate)
        {
            this._tail = null;
            var line = new OutputLine(
                ++this._sequence,
                timestamp,
                stream,
                targetId,
                stepId,
                text
            );
            this._lines.Enqueue(line);
            foreach (var waiter in this._waiters)
            {
                if (waiter.Matches(line))
                {
                    waiter.Completion.TrySetResult(new(OutputWaitOutcome.Matched, line));
                }
            }

            this._characters += text.Length;
            while (this._lines.Count > this._lineLimit || this._characters > this._characterLimit)
            {
                this._characters -= this._lines.Dequeue().Text.Length;
                this._truncated = true;
            }
        }
    }

    internal async Task<OutputWaitResult> WaitForLineAsync(
        string text,
        long afterSequence,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var waiter = new LineWaiter(text, afterSequence);
        lock (this._gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (this._lines.FirstOrDefault(waiter.Matches) is { } match)
            {
                return new(OutputWaitOutcome.Matched, match);
            }

            if (this._completed)
            {
                return new(OutputWaitOutcome.ProcessExited);
            }

            if (timeout == TimeSpan.Zero)
            {
                return new(OutputWaitOutcome.TimedOut);
            }

            this._waiters.Add(waiter);
        }

        try
        {
            return await waiter.Completion.Task.WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            return new(OutputWaitOutcome.TimedOut);
        }
        finally
        {
            lock (this._gate)
            {
                this._waiters.Remove(waiter);
            }
        }
    }

    internal void Complete()
    {
        lock (this._gate)
        {
            this._completed = true;
            foreach (var waiter in this._waiters)
            {
                waiter.Completion.TrySetResult(new(OutputWaitOutcome.ProcessExited));
            }
        }
    }

    public OutputPage Read(long? after = null, int? limit = OutputReadLimits.DefaultStepLines)
    {
        if (limit is < OutputReadLimits.MinLines or > OutputReadLimits.MaxStepLines)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }

        lock (this._gate)
        {
            if (after is null && this._tail is { } tail && tail.Limit == limit)
            {
                return tail.Page;
            }

            var entries = limit is not { } count ? this._lines.AsEnumerable() :
                after is { } cursor ? this._lines.Where(line => line.Sequence > cursor).Take(count) :
                this._lines.Skip(Math.Max(0, this._lines.Count - count));
            var page = new OutputPage(
                entries.ToImmutableArray(),
                this._lines.FirstOrDefault()?.Sequence,
                this._lines.LastOrDefault()?.Sequence,
                this._truncated
            );
            if (after is null)
            {
                this._tail = (limit, page);
            }

            return page;
        }
    }

    public void Clear()
    {
        lock (this._gate)
        {
            this._lines.Clear();
            this._tail = null;
            this._characters = 0;
            this._truncated = false;
        }
    }

    private static int RequirePositive(int value) => value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));

    private sealed class LineWaiter(string text, long afterSequence)
    {
        internal TaskCompletionSource<OutputWaitResult> Completion { get; }
            = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool Matches(OutputLine line)
            => line.Sequence > afterSequence && line.Stream is OutputStream.Stdout or OutputStream.Stderr &&
               string.Equals(line.Text, text, StringComparison.Ordinal);
    }
}