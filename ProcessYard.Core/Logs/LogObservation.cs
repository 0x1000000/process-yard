using System.Collections.Immutable;

namespace ProcessYard.Core.Logs;

public sealed record LogObservation(
    string Status,
    string? Path,
    long Revision,
    DateTimeOffset? RefreshedAt,
    ImmutableArray<string> Lines,
    int RetainedCount,
    bool Truncated);