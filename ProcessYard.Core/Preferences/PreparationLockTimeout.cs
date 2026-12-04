using System.Globalization;

namespace ProcessYard.Core.Preferences;

internal static class PreparationLockTimeout
{
    internal const int DefaultTenths = 60 * 60 * TenthsPerSecond;

    internal const string ValidationMessage
        = "Enter a preparation lock timeout from 00:00:00.100 to 99:00:00.000 in 100 ms increments (HH:mm:ss.fff).";

    private const int TenthsPerSecond = 10;
    private const int MillisecondsPerTenth = 100;
    private const int MaxHours = 99;
    private const int MaxTenths = MaxHours * 60 * 60 * TenthsPerSecond;
    private const string MinuteFormat = @"mm\:ss\.fff";

    internal static bool IsValid(int tenths) => tenths is > 0 and <= MaxTenths;

    internal static TimeSpan Duration(int tenths) => TimeSpan.FromMilliseconds((long)tenths * MillisecondsPerTenth);

    internal static string Format(int tenths)
    {
        var value = Duration(tenths);
        return FormattableString.Invariant(
            $"{value.Days * 24 + value.Hours:00}:{value.Minutes:00}:{value.Seconds:00}.{value.Milliseconds:000}"
        );
    }

    internal static bool TryParse(string? text, out int tenths)
    {
        var value = text.AsSpan().Trim();
        tenths = 0;
        if (value.Length != "00:00:00.000".Length || value[2] != ':' ||
            !int.TryParse(value[..2], NumberStyles.None, CultureInfo.InvariantCulture, out var hours) ||
            !TimeSpan.TryParseExact(value[3..], MinuteFormat, CultureInfo.InvariantCulture, out var remainder) ||
            remainder.Milliseconds % MillisecondsPerTenth != 0)
        {
            return false;
        }

        tenths = (int)((TimeSpan.FromHours(hours) + remainder).Ticks / (TimeSpan.TicksPerMillisecond * MillisecondsPerTenth));
        return IsValid(tenths);
    }
}