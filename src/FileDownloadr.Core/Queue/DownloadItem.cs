using FileDownloadr.Core.Downloads;

namespace FileDownloadr.Core.Queue;

/// <summary>A snapshot of one download in a <see cref="DownloadManager"/>, as shown in a download list.</summary>
public sealed record DownloadItem
{
    public required Guid Id { get; init; }

    public required Uri Url { get; init; }

    /// <summary>The planned file name. A finished file may have been given a numbered name; see <see cref="FinalPath"/>.</summary>
    public required string FileName { get; init; }

    public required string DestinationDirectory { get; init; }

    /// <summary>
    /// Queued (waiting for a free slot), Downloading, Paused, Completed or Failed. Pausing shows straight away,
    /// although the connections take a moment to close.
    /// </summary>
    public required DownloadStatus Status { get; init; }

    public long DownloadedBytes { get; init; }

    /// <summary>Total size, or null when the server didn't say.</summary>
    public long? TotalBytes { get; init; }

    /// <summary>Current speed; 0 unless downloading.</summary>
    public double BytesPerSecond { get; init; }

    public int ActiveConnections { get; init; }

    /// <summary>False when the server doesn't support resuming, so pausing means starting again from zero.</summary>
    public bool SupportsResume { get; init; }

    /// <summary>Speed limit for this download alone, in bytes per second; 0 means unlimited.</summary>
    public long SpeedLimit { get; init; }

    /// <summary>
    /// True when the app stopped unexpectedly (crashed or was killed) while this was downloading.
    /// Such downloads are paused on the next start rather than resumed automatically.
    /// </summary>
    public bool WasInterrupted { get; init; }

    public string? Error { get; init; }

    /// <summary>Where the finished file was saved.</summary>
    public string? FinalPath { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When it finished; null until then.</summary>
    public DateTimeOffset? CompletedAt { get; init; }

    public double? Fraction =>
        TotalBytes is long total && total > 0 ? Math.Min(1.0, (double)DownloadedBytes / total) : null;

    public TimeSpan? EstimatedTimeRemaining =>
        TotalBytes is long total && BytesPerSecond >= 1
            ? TimeSpan.FromSeconds(Math.Max(0, total - DownloadedBytes) / BytesPerSecond)
            : null;
}
