using System.Globalization;

namespace Services.Sync.Service;

/// <summary>The pinned v1 wire form, including real calendar dates and UTC millisecond precision.</summary>
public static class ClockTimestamp
{
    private const string Format = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static bool TryParse(string? value, out DateTime utc) =>
        DateTime.TryParseExact(value, Format, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out utc)
        && string.Equals(value, utc.ToString(Format, CultureInfo.InvariantCulture), StringComparison.Ordinal);

    public static DateTime Milliseconds(DateTime utc) =>
        new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
}
