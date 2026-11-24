using System.Collections.Immutable;
using System.Text;

namespace ProcessYard.Core;

internal sealed record LogTail(ImmutableArray<string> Lines, bool Truncated);

internal static class LogTailReader
{
    public static async Task<LogTail> ReadAsync(
        string path,
        int maxLines,
        int maxCharacters,
        CancellationToken cancellationToken = default)
    {
        await using var file = Open(path);
        return await ReadAsync(file, maxLines, maxCharacters, cancellationToken);
    }

    internal static FileStream Open(string path) => new(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete,
        4096,
        FileOptions.Asynchronous
    );

    internal static async Task<LogTail> ReadAsync(
        FileStream file,
        int maxLines,
        int maxCharacters,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLines);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCharacters);
        var length = file.Length;
        var prefix = new byte[(int)Math.Min(length, 3)];
        await file.ReadExactlyAsync(prefix, cancellationToken);
        var (encoding, bomLength, unit) = DetectEncoding(prefix);
        var contentLength = length - bomLength;
        if (contentLength == 0)
        {
            return new([], false);
        }

        // Enough bytes for every character that could fit, plus line separators and one boundary.
        var budget = (long)maxCharacters * 4 + ((long)maxLines + 2) * 2 * unit;
        var bytesToRead = Math.Min(contentLength, budget);
        var skip = contentLength - bytesToRead;
        skip -= skip % unit;
        var tail = new byte[checked((int)(contentLength - skip))];
        file.Position = bomLength + skip;
        await file.ReadExactlyAsync(tail, cancellationToken);

        var first = 0;
        var truncated = skip != 0;
        if (truncated)
        {
            var previousUnit = new byte[unit];
            file.Position = bomLength + skip - unit;
            await file.ReadExactlyAsync(previousUnit, cancellationToken);
            if (encoding.GetString(previousUnit) != "\n")
            {
                first = FindLineFeed(tail, encoding, unit);
                if (first < 0)
                {
                    return new([], true);
                }

                first += unit;
            }
        }

        var text = encoding.GetString(tail.AsSpan(first));
        var end = text.Length;
        var newestFirst = new List<string>();
        var characters = 0;
        var terminated = end != 0 && text[end - 1] == '\n';
        if (terminated)
        {
            end--;
        }

        while (end >= 0 && text.Length != 0)
        {
            var separator = end == 0 ? -1 : text.LastIndexOf('\n', end - 1);
            var start = separator + 1;
            var count = end - start;
            if (terminated && count > 0 && text[end - 1] == '\r')
            {
                count--;
            }

            if (newestFirst.Count == maxLines || count > maxCharacters - characters)
            {
                truncated = true;
                break;
            }

            newestFirst.Add(text.Substring(start, count));
            characters += count;
            end = separator;
            terminated = true;
        }

        newestFirst.Reverse();
        return new(newestFirst.ToImmutableArray(), truncated);
    }

    private static (Encoding Encoding, int BomLength, int Unit) DetectEncoding(byte[] prefix)
    {
        if (prefix.AsSpan().StartsWith(Encoding.UTF8.Preamble))
        {
            return (Encoding.UTF8, 3, 1);
        }

        if (prefix.AsSpan().StartsWith(Encoding.Unicode.Preamble))
        {
            return (Encoding.Unicode, 2, 2);
        }

        if (prefix.AsSpan().StartsWith(Encoding.BigEndianUnicode.Preamble))
        {
            return (Encoding.BigEndianUnicode, 2, 2);
        }

        return (Encoding.UTF8, 0, 1);
    }

    private static int FindLineFeed(byte[] bytes, Encoding encoding, int unit)
    {
        var lineFeed = encoding.GetBytes("\n");
        for (var index = 0; index <= bytes.Length - unit; index += unit)
            if (bytes.AsSpan(index, unit).SequenceEqual(lineFeed))
            {
                return index;
            }

        return -1;
    }
}