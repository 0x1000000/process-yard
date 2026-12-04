using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;
using ProcessYard.Core;
using ProcessYard.Core.Logs;

namespace ProcessYard.Automation;

internal sealed class OutputRegex(Regex regex, long startedAt, CancellationToken cancellationToken)
{
    internal const int MaxPatternCharacters = 512;
    internal const int MaxMatches = 100;

    internal const string DialectDescription
        = "Uses standard .NET regex syntax with RegexOptions.NonBacktracking. Lookaround and backreferences are unsupported. Invalid or unsupported patterns return a tool error.";

    internal const string ScanLimitMessage = "The regex scan reached its resource limit.";

    private const int MatchTimeoutMilliseconds = 50;
    private const int RequestTimeoutMilliseconds = 500;
    private const int MaxScanCharacters = 512_000;
    private const int MaxReturnedLineCharacters = 128_000;
    private const int MaxExcerptCharacters = 512;

    internal static bool TryCreate(
        string pattern,
        CancellationToken cancellationToken,
        [NotNullWhen(true)] out OutputRegex? search,
        [NotNullWhen(false)] out string? error)
    {
        cancellationToken.ThrowIfCancellationRequested();
        search = null;
        if (pattern.Length > MaxPatternCharacters)
        {
            error = $"Regex patterns can contain at most {MaxPatternCharacters} characters.";
            return false;
        }

        try
        {
            var startedAt = Stopwatch.GetTimestamp();
            search = new(
                new Regex(
                    pattern,
                    RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(MatchTimeoutMilliseconds)
                ),
                startedAt,
                cancellationToken
            );
        }
        catch (RegexParseException)
        {
            error = "The regex pattern is invalid.";
            return false;
        }
        catch (NotSupportedException)
        {
            error = "The regex pattern is unsupported in .NET non-backtracking mode.";
            return false;
        }

        error = null;
        return true;
    }

    internal FilteredOutputPage? Filter(OutputPage page, long? after, long? through, int limit)
    {
        var entries = ImmutableArray.CreateBuilder<OutputLine>();
        long? scannedThrough = null;
        var endpoint = through ?? page.NewestSequence;
        var scanCharacters = 0;
        var returnedCharacters = 0;
        foreach (var line in page.Entries)
        {
            if (line.Sequence <= after || line.Sequence > endpoint)
            {
                continue;
            }

            var size = (long)line.Text.Length + 1;
            if (entries.Count == limit || this.Expired() || size > MaxScanCharacters - scanCharacters)
            {
                return scannedThrough is null ? null : Result(scannedThrough);
            }

            scanCharacters += (int)size;
            if (regex.IsMatch(line.Text))
            {
                if (size > MaxReturnedLineCharacters - returnedCharacters)
                {
                    return scannedThrough is null ? null : Result(scannedThrough);
                }

                entries.Add(line);
                returnedCharacters += (int)size;
            }

            scannedThrough = line.Sequence;
        }

        return Result(null);

        FilteredOutputPage Result(long? next) => new(entries.ToImmutable(), page.OldestSequence, endpoint, page.Truncated, next);
    }

    internal LogObservation? Filter(LogObservation log, int limit)
    {
        var matches = ImmutableArray.CreateBuilder<string>();
        var scanCharacters = 0;
        var returnedCharacters = 0;
        for (var index = log.Lines.Length - 1; index >= 0 && matches.Count < limit; index--)
        {
            var line = log.Lines[index];
            var size = (long)line.Length + 1;
            if (this.Expired() || size > MaxScanCharacters - scanCharacters)
            {
                return null;
            }

            scanCharacters += (int)size;
            if (regex.IsMatch(line))
            {
                if (size > MaxReturnedLineCharacters - returnedCharacters)
                {
                    return null;
                }

                matches.Add(line);
                returnedCharacters += (int)size;
            }
        }

        matches.Reverse();
        return log with { Lines = matches.ToImmutable() };
    }

    internal OutputRegexSearch Search(IEnumerable<string> lines, bool sourceTruncated, bool existsOnly, int maxMatches)
    {
        var matches = ImmutableArray.CreateBuilder<OutputRegexMatch>();
        var text = new StringBuilder();
        var separator = "";
        try
        {
            foreach (var line in lines)
            {
                if (this.Expired() || line.Length > MaxScanCharacters - text.Length - separator.Length)
                {
                    return Result(false, null);
                }

                text.Append(separator).Append(line);
                separator = "\n";
            }

            if (this.Expired())
            {
                return Result(false, null);
            }

            var input = text.ToString();
            if (existsOnly)
            {
                var found = regex.IsMatch(input);
                return found || !this.Expired() ? Result(true, found) : Result(false, null);
            }

            var enumerator = regex.EnumerateMatches(input.AsSpan());
            while (!this.Expired())
            {
                if (!enumerator.MoveNext())
                {
                    return this.Expired() ? Result(false, FoundSoFar()) : Result(true, matches.Count != 0);
                }

                if (matches.Count == maxMatches)
                {
                    return Result(false, true);
                }

                var match = enumerator.Current;
                matches.Add(
                    new(match.Index, match.Length, input.Substring(match.Index, Math.Min(match.Length, MaxExcerptCharacters)))
                );
            }
        }
        catch (RegexMatchTimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return Result(false, FoundSoFar());

        bool? FoundSoFar() => matches.Count != 0 ? true : null;

        OutputRegexSearch Result(bool complete, bool? found) => new(found, complete, sourceTruncated, matches.ToImmutable());
    }

    private bool Expired()
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Stopwatch.GetElapsedTime(startedAt) >= TimeSpan.FromMilliseconds(RequestTimeoutMilliseconds);
    }
}

internal sealed record FilteredOutputPage(
    ImmutableArray<OutputLine> Entries,
    long? OldestSequence,
    long? NewestSequence,
    bool Truncated,
    long? NextAfterSequence);

internal sealed record OutputRegexSearch(
    bool? Found,
    bool Complete,
    bool SourceTruncated,
    ImmutableArray<OutputRegexMatch> Matches);

internal sealed record OutputRegexMatch(int Index, int Length, string Excerpt);