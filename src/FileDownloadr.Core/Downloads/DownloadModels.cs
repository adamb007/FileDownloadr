namespace FileDownloadr.Core.Downloads;

public sealed record DownloadRequest
{
    public const int DefaultConnections = 8;
    public const int MaxAllowedConnections = 32;

    public required Uri Url { get; init; }

    public required string DestinationDirectory { get; init; }

    /// <summary>Optional file name; otherwise taken from the server response or URL.</summary>
    public string? FileName { get; init; }

    /// <summary>
    /// Optional: given the file name, once the server has been checked, the subfolder of
    /// <see cref="DestinationDirectory"/> to save it in (such as "Video" to sort by type), or null for the folder itself.
    /// It must be a single folder name.
    /// </summary>
    public Func<string, string?>? ChooseSubfolder { get; init; }

    /// <summary>
    /// Optional: asked, with its path, when a file with the download's name is already where it will be saved (known
    /// once the server has been checked). Throw <see cref="OperationCanceledException"/> to not add the download.
    /// Without it, the download gets a new name such as "report (1).pdf" and the file already there is kept.
    /// </summary>
    public Func<string, CancellationToken, Task<FileExistsAction>>? WhenFileExists { get; init; }

    /// <summary>
    /// Optional, for a stream offered in several qualities: given them, best first, returns the one to download. Throw
    /// <see cref="OperationCanceledException"/> to not add the download. Without it, the best quality is downloaded.
    /// </summary>
    public Func<IReadOnlyList<Streams.StreamQuality>, CancellationToken, Task<Streams.StreamQuality>>? ChooseStreamQuality { get; init; }

    /// <summary>For a stream: remuxed into one file (the default), or saved in its own format, its pieces joined as they are.</summary>
    public StreamOutput StreamOutput { get; init; }

    /// <summary>For a stream: whether its subtitles are saved beside it, and how (by default, not at all).</summary>
    public Streams.Subtitles.SubtitleOutput Subtitles { get; init; }

    public int MaxConnections { get; init; } = DefaultConnections;

    /// <summary>Extra request headers such as Cookie, Referer or User-Agent.</summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
}

/// <summary>What to do when a download's file name is already taken where it's saved.</summary>
public enum FileExistsAction
{
    /// <summary>Keep the file already there and save the download with a new name, such as "report (1).pdf".</summary>
    Rename,

    /// <summary>Replace the file already there once the download has finished.</summary>
    Replace,
}

public readonly record struct DownloadProgress(
    Guid DownloadId,
    long DownloadedBytes,
    long? TotalBytes,
    double BytesPerSecond,
    int ActiveConnections)
{
    /// <summary>For a stream: what it is doing. Null for a file.</summary>
    public StreamStage? Stage { get; init; }

    /// <summary>While a stream is being joined into one file: how far along that is.</summary>
    public double? JoinedFraction { get; init; }

    public double? Fraction =>
        TotalBytes is long total && total > 0 ? Math.Min(1.0, (double)DownloadedBytes / total) : null;

    public TimeSpan? EstimatedTimeRemaining =>
        TotalBytes is long total && BytesPerSecond >= 1
            ? TimeSpan.FromSeconds(Math.Max(0, total - DownloadedBytes) / BytesPerSecond)
            : null;
}

public sealed record DownloadResult(Guid DownloadId, DownloadStatus Status, string? FinalPath, string? Error)
{
    /// <summary>
    /// Bytes received during this run only, not earlier sessions. Includes any a single-connection
    /// download had to fetch again after its connection broke.
    /// </summary>
    public long BytesDownloaded { get; init; }

    /// <summary>How long this run took, including checking the file on the server.</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>Average speed over this run, or null if nothing was downloaded.</summary>
    public double? AverageBytesPerSecond =>
        BytesDownloaded > 0 && Elapsed > TimeSpan.Zero ? BytesDownloaded / Elapsed.TotalSeconds : null;
}

public sealed record DownloadEngineOptions
{
    /// <summary>Segments are never split below this size.</summary>
    public long MinSegmentSize { get; init; } = 1024 * 1024;

    public int BufferSize { get; init; } = 64 * 1024;

    /// <summary>Consecutive failures without progress before a segment gives up.</summary>
    public int MaxRetries { get; init; } = 5;

    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>A connection that receives no data for this long is dropped and retried.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan StateSaveInterval { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    internal void Validate()
    {
        if (BufferSize <= 0)
            throw new ArgumentException("BufferSize must be positive.");
        // A split always leaves at least MinSegmentSize/2 ahead of the reader, so an in-flight
        // read of BufferSize bytes can never cross into the new segment.
        if (BufferSize * 2L > MinSegmentSize)
            throw new ArgumentException("MinSegmentSize must be at least twice BufferSize.");
        if (MaxRetries < 0)
            throw new ArgumentException("MaxRetries cannot be negative.");
    }
}

public class DownloadException(string message, Exception? innerException = null, bool isTransient = false)
    : Exception(message, innerException)
{
    /// <summary>True when retrying the same request may succeed.</summary>
    public bool IsTransient { get; } = isTransient;

    public int? StatusCode { get; init; }

    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>The file on the server no longer matches the partially downloaded data.</summary>
public sealed class ResourceChangedException(string message) : DownloadException(message);
