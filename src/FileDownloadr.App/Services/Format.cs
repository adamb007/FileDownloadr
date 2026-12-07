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

    /// <summary>A bit rate: "800 kbit/s" or "5.2 Mbit/s".</summary>
    public static string BitRate(long bitsPerSecond) => bitsPerSecond >= 1_000_000
        ? string.Create(CultureInfo.CurrentCulture, $"{bitsPerSecond / 1_000_000.0:0.0} Mbit/s")
        : string.Create(CultureInfo.CurrentCulture, $"{Math.Max(1, bitsPerSecond / 1000)} kbit/s");

    /// <summary>A stream's quality: "1080p", "720p60" (above 30 frames a second), "Audio only", or null when unknown.</summary>
    public static string? StreamQuality(int? height, double? frameRate, bool audioOnly)
    {
        if (audioOnly)
            return "Audio only";
        if (height is not { } h)
            return null;
        return frameRate is > 30.5 and var rate
            ? string.Create(CultureInfo.CurrentCulture, $"{h}p{Math.Round(rate):0}")
            : string.Create(CultureInfo.CurrentCulture, $"{h}p");
    }

    /// <summary>When something happened, in local time: "Today, 14:32", "Yesterday, 09:10" or "3 Dec 2026, 18:05".</summary>
    public static string When(DateTimeOffset when, DateTimeOffset now)
    {
        var local = when.ToLocalTime();
        var today = now.ToLocalTime().Date;
        string time = local.ToString("t", CultureInfo.CurrentCulture);
        if (local.Date == today)
            return "Today, " + time;
        if (local.Date == today.AddDays(-1))
            return "Yesterday, " + time;
        return local.ToString("d MMM yyyy", CultureInfo.CurrentCulture) + ", " + time;
    }
}
