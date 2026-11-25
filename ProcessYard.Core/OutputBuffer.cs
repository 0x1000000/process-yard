using System.Collections.Immutable;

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
    private long _characters;
    private long _sequence;
    private bool _truncated;
    private (int? Limit, OutputPage Page)? _tail;

    public void Append(OutputStream stream, string text, DateTimeOffset timestamp)
    {
        lock (this._gate)
        {
            this._tail = null;
            this._lines.Enqueue(
                new(
                    ++this._sequence,
                    timestamp,
                    stream,
                    targetId,
                    stepId,
                    text
                )
            );
            this._characters += text.Length;
            while (this._lines.Count > this._lineLimit || this._characters > this._characterLimit)
            {
                this._characters -= this._lines.Dequeue().Text.Length;
                this._truncated = true;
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

            var entries = limit is not { } count ? this._lines.AsEnumerable() : after is { } cursor
                ? this._lines.Where(line => line.Sequence > cursor).Take(count)
                : this._lines.Skip(Math.Max(0, this._lines.Count - count));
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
}
