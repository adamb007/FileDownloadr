using System.Text.Json.Serialization;

namespace FileDownloadr.Core.Downloads;

public enum DownloadStatus
{
    Queued,
    Downloading,
    Paused,
    Completed,
    Failed,
}

/// <summary>
/// Everything needed to continue a download later, including after the app restarts.
/// Persisted by an <see cref="Storage.IDownloadStateStore"/>.
/// </summary>
public sealed class DownloadState
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public required Uri Url { get; set; }

    /// <summary>Extra request headers (cookies, referrer, user agent) supplied by the caller, e.g. a browser.</summary>
    public Dictionary<string, string> Headers { get; set; } = [];

    public required string DestinationDirectory { get; set; }

    public required string FileName { get; set; }

    public required string TempFilePath { get; set; }

    public int MaxConnections { get; set; } = DownloadRequest.DefaultConnections;

    /// <summary>
    /// Speed limit for this download alone, in bytes per second; 0 means unlimited. Applied by
    /// <see cref="Queue.DownloadManager"/>, which keeps it across restarts.
    /// </summary>
    public long SpeedLimit { get; set; }

    /// <summary>Total size in bytes, or null when the server didn't say.</summary>
    public long? TotalLength { get; set; }

    /// <summary>True when the server honours byte-range requests, so the download can use several connections and be resumed.</summary>
    public bool SupportsRanges { get; set; }

    public string? ETag { get; set; }

    public DateTimeOffset? LastModified { get; set; }

    public string? ContentType { get; set; }

    public List<SegmentState> Segments { get; set; } = [];

    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;

    public string? FinalPath { get; set; }

    public string? Error { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// The user chose to replace a file already saved with this name. Otherwise (and if it can't be replaced) the
    /// download gets a new name, such as "report (1).pdf".
    /// </summary>
    public bool ReplaceExisting { get; set; }

    /// <summary>For a stream (an HLS link): what to download and how far it has got; null for a file.</summary>
    public StreamDownload? Stream { get; set; }

    /// <summary>Bytes saved so far: a file's segments, or a stream's saved pieces.</summary>
    [JsonIgnore]
    public long DownloadedBytes => Stream?.SavedBytes ?? Segments.Sum(s => s.Downloaded);

    public DownloadState Clone()
    {
        var copy = (DownloadState)MemberwiseClone();
        copy.Headers = new Dictionary<string, string>(Headers);
        copy.Segments = Segments.Select(s => s.Clone()).ToList();
        copy.Stream = Stream?.Clone();
        return copy;
    }
}

/// <summary>A contiguous byte range of the file, downloaded by one connection at a time.</summary>
public sealed class SegmentState
{
    public long Start { get; set; }

    /// <summary>Inclusive end offset. May shrink while downloading when the segment is split.</summary>
    public long End { get; set; }

    public long Downloaded { get; set; }

    [JsonIgnore]
    public long Length => End - Start + 1;

    [JsonIgnore]
    public long Remaining => Math.Max(0, Length - Downloaded);

    [JsonIgnore]
    public long NextOffset => Start + Downloaded;

    public SegmentState Clone() => new() { Start = Start, End = End, Downloaded = Downloaded };

    /// <summary>A single segment covering a whole (possibly unknown-length) stream.</summary>
    internal static SegmentState ForStream(long? length) => new() { Start = 0, End = (length ?? long.MaxValue) - 1 };
}
