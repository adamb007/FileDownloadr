using System.Globalization;

namespace FileDownloadr.App.Services;

/// <summary>Human-readable sizes, speeds and durations.</summary>
public static class Format
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string Bytes(double bytes)
    {
        int unit = 0;
        while (bytes >= 1024 && unit < Units.Length - 1)
        {
            bytes /= 1024;
            unit++;
        }

        return unit == 0
            ? string.Create(CultureInfo.CurrentCulture, $"{bytes:0} {Units[unit]}")
            : string.Create(CultureInfo.CurrentCulture, $"{bytes:0.0} {Units[unit]}");
    }

    public static string Speed(double bytesPerSecond) => Bytes(bytesPerSecond) + "/s";

    /// <summary>For example "45 s", "3 min 05 s", "2 h 07 min" or "3 days".</summary>
    public static string Duration(TimeSpan duration)
    {
        if (duration < TimeSpan.FromMinutes(1))
            return string.Create(CultureInfo.CurrentCulture, $"{Math.Max(1, (int)Math.Ceiling(duration.TotalSeconds))} s");
        if (duration < TimeSpan.FromHours(1))
            return string.Create(CultureInfo.CurrentCulture, $"{duration.Minutes} min {duration.Seconds:00} s");
        if (duration < TimeSpan.FromDays(2))
            return string.Create(CultureInfo.CurrentCulture, $"{(int)duration.TotalHours} h {duration.Minutes:00} min");
        return string.Create(CultureInfo.CurrentCulture, $"{(int)duration.TotalDays} days");
    }
}
