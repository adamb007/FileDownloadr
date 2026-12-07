namespace FileDownloadr.Core.Streams.Hls;

/// <summary>What to download from an HLS link: decided once (by <see cref="HlsDownloader.PlanAsync"/>), then kept so
/// a resumed download fetches the same quality.</summary>
public sealed record HlsStreamPlan
{
    /// <summary>The media playlist of the chosen quality (video, or everything when the audio is inside it).</summary>
    public required Uri Playlist { get; init; }

    /// <summary>The separate audio track's media playlist, if it has one.</summary>
    public Uri? AudioPlaylist { get; init; }

    /// <summary>Subtitle tracks, to save alongside.</summary>
    public IReadOnlyList<HlsRendition> Subtitles { get; init; } = [];

    /// <summary>The chosen quality; null when the link was a media playlist (one quality only).</summary>
    public HlsVariant? Variant { get; init; }

    /// <summary>The file to save as, from the codecs the master playlist gives (MP4 when it doesn't say).</summary>
    public StreamContainer Container { get; init; }
}

public enum HlsTrackKind
{
    /// <summary>The chosen quality's own playlist: the video, and the audio too unless it is separate.</summary>
    Main,

    /// <summary>A separate audio track.</summary>
    Audio,
}

/// <summary>A segment saved to disk, decrypted and checked, ready for remuxing.</summary>
/// <param name="InitPath">The init segment it needs (fragmented MP4), saved once and shared.</param>
/// <param name="Discontinuity">The encoding changes here (or segments are missing before it).</param>
public sealed record HlsSavedSegment(long SequenceNumber, string Path, string? InitPath, TimeSpan Duration, bool Discontinuity);

public sealed record HlsSavedTrack(HlsTrackKind Kind, IReadOnlyList<HlsSavedSegment> Segments)
{
    public TimeSpan Duration => TimeSpan.FromTicks(Segments.Sum(segment => segment.Duration.Ticks));
}

/// <param name="BytesDownloaded">Bytes received during this run (segments already saved by an earlier run aren't fetched again).</param>
/// <param name="WasLive">The stream was live: it was recorded until it ended or recording was stopped.</param>
public sealed record HlsDownloadResult(IReadOnlyList<HlsSavedTrack> Tracks, long BytesDownloaded, bool WasLive);

/// <param name="SegmentsDone">Segments saved, across every track (including ones saved by an earlier run).</param>
/// <param name="SegmentsKnown">Segments listed so far; a live stream adds more as it goes.</param>
/// <param name="BytesDownloaded">Bytes received during this run.</param>
public readonly record struct HlsProgress(int SegmentsDone, int SegmentsKnown, long BytesDownloaded, bool IsLive)
{
    public double? Fraction => IsLive || SegmentsKnown == 0 ? null : (double)SegmentsDone / SegmentsKnown;
}
