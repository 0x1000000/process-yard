namespace ProcessYard.Core.Automation;

public sealed record McpInteraction(
    DateTimeOffset Timestamp,
    string RequestId,
    string Operation,
    string? Tool,
    string? Arguments,
    double DurationMilliseconds,
    bool Succeeded,
    string Result,
    bool Truncated);

public sealed class McpInteractionLog
{
    private const int MaximumFieldCharacters = 2000;
    private readonly int _maximumEntries;
    private readonly int _maximumCharacters;
    private readonly Lock _gate = new();
    private readonly Queue<McpInteraction> _entries = new();
    private long _retainedCharacters;

    public McpInteractionLog(int maximumEntries = 100, int maximumCharacters = 250_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumCharacters);
        this._maximumEntries = maximumEntries;
        this._maximumCharacters = maximumCharacters;
    }

    public McpInteraction[] Read()
    {
        lock (this._gate)
        {
            return this._entries.ToArray();
        }
    }

    public void Clear()
    {
        lock (this._gate)
        {
            this._entries.Clear();
            this._retainedCharacters = 0;
        }
    }

    public void Record(
        string requestId,
        string operation,
        string? tool,
        string? arguments,
        TimeSpan duration,
        bool succeeded,
        string result,
        string credential)
    {
        var truncated = false;
        var remaining = this._maximumCharacters;
        var escaped = System.Text.Encodings.Web.JavaScriptEncoder.Default.Encode(credential);
        var record = new McpInteraction(
            DateTimeOffset.UtcNow,
            Bound(requestId),
            Bound(operation),
            tool is null ? null : Bound(tool),
            arguments is null ? null : Bound(arguments),
            duration.TotalMilliseconds,
            succeeded,
            Bound(result),
            truncated
        );
        lock (this._gate)
        {
            this._entries.Enqueue(record);
            this._retainedCharacters += CharacterCount(record);
            while (this._entries.Count > this._maximumEntries || this._retainedCharacters > this._maximumCharacters)
            {
                this._retainedCharacters -= CharacterCount(this._entries.Dequeue());
            }
        }

        string Bound(string text)
        {
            if (!string.IsNullOrEmpty(credential))
            {
                text = text.Replace(credential, "[redacted]", StringComparison.Ordinal);
                if (!string.Equals(credential, escaped, StringComparison.Ordinal))
                {
                    text = text.Replace(escaped, "[redacted]", StringComparison.Ordinal);
                }
            }

            var length = Math.Min(text.Length, Math.Min(remaining, MaximumFieldCharacters));
            remaining -= length;
            if (length == text.Length)
            {
                return text;
            }

            truncated = true;
            return text[..length];
        }
    }

    private static int CharacterCount(McpInteraction entry) => entry.RequestId.Length + entry.Operation.Length +
                                                               (entry.Tool?.Length ?? 0) + (entry.Arguments?.Length ?? 0) +
                                                               entry.Result.Length;
}