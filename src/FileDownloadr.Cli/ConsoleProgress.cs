using System.Globalization;
using FileDownloadr.Core.Downloads;

namespace FileDownloadr.Cli;

/// <summary>Draws a single, self-overwriting progress line.</summary>
internal sealed class ConsoleProgress : IProgress<DownloadProgress>
{
    private const int BarWidth = 30;
    private readonly Lock _lock = new();
    private int _lastLength;

    public void Report(DownloadProgress value)
    {
        string bar = value.Fraction is double fraction
            ? $"[{new string('#', (int)(fraction * BarWidth)).PadRight(BarWidth, '-')}] {fraction * 100,5:0.0}%"
            : "[size unknown]";

        string size = value.TotalBytes is long total
            ? $"{FormatBytes(value.DownloadedBytes)} / {FormatBytes(total)}"
            : FormatBytes(value.DownloadedBytes);

        string eta = value.EstimatedTimeRemaining is TimeSpan remaining
            ? remaining.ToString(remaining.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture)
            : "--:--";

        string line = $"{bar}  {size}  {FormatBytes(value.BytesPerSecond)}/s  ETA {eta}  {value.ActiveConnections} conn";

        lock (_lock)
        {
            int width = Console.IsOutputRedirected ? int.MaxValue : Math.Max(20, Console.WindowWidth - 1);
            if (line.Length > width)
                line = line[..width];
            Console.Write("\r" + line.PadRight(_lastLength));
            _lastLength = line.Length;
        }
    }

    public static string FormatBytes(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int unit = 0;
        while (bytes >= 1024 && unit < units.Length - 1)
        {
            bytes /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes:0} {units[unit]}"
            : string.Create(CultureInfo.CurrentCulture, $"{bytes:0.0} {units[unit]}");
    }
}
