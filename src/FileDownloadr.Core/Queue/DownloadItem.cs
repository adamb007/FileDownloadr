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

    /// <summary>
    /// Total size, or null when the server didn't say. For a stream, an estimate from the pieces saved so far (null while
    /// recording a live one), until it is finished.
    /// </summary>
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

    /// <summary>For a stream (an HLS link): its quality and what it is doing; null for a file.</summary>
    public StreamDetails? Stream { get; init; }

    /// <summary>How far along it is, when that is known: while a stream is being joined, how far the joining is.</summary>
    public double? Fraction => Stream?.Stage == StreamStage.Joining
        ? Stream.JoinedFraction
        : TotalBytes is long total && total > 0 ? Math.Min(1.0, (double)DownloadedBytes / total) : null;

    public TimeSpan? EstimatedTimeRemaining =>
        TotalBytes is long total && BytesPerSecond >= 1
            ? TimeSpan.FromSeconds(Math.Max(0, total - DownloadedBytes) / BytesPerSecond)
            : null;
}

/// <summary>What a download list shows about a stream download.</summary>
public sealed record StreamDetails
{
    /// <summary>The chosen quality's picture height, such as 720, when the playlist said.</summary>
    public int? Height { get; init; }

    public double? FrameRate { get; init; }

    /// <summary>The chosen quality has no video.</summary>
    public bool AudioOnly { get; init; }

    /// <summary>A live stream: recorded until it ends or recording is stopped (<see cref="DownloadManager.StopRecordingAsync"/>).</summary>
    public bool IsLive { get; init; }

    /// <summary>What it is doing while it runs; null otherwise.</summary>
    public StreamStage? Stage { get; init; }

    /// <summary>While joining: how far along that is.</summary>
    public double? JoinedFraction { get; init; }

    /// <summary>Recording was stopped: what has been recorded is being (or will be, once resumed) saved.</summary>
    public bool RecordingStopped { get; init; }

    /// <summary>How it is saved: remuxed into one file, or joined as it was sent.</summary>
    public StreamOutput Output { get; init; }
}
