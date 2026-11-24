namespace ProcessYard.Core.Runtime;

internal static class RunElapsedTime
{
    internal static TimeSpan Between(DateTimeOffset start, DateTimeOffset end)
        => end >= start ? end - start : TimeSpan.Zero;

    internal static string Format(TimeSpan elapsed)
        => elapsed.TotalHours >= 1
            ? FormattableString.Invariant($"{(long)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}")
            : FormattableString.Invariant($"{elapsed.Minutes}:{elapsed.Seconds:00}");
}
