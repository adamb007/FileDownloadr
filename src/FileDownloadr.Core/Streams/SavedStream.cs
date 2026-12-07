namespace FileDownloadr.Core.Streams;

/// <summary>A byte range: <paramref name="Length"/> bytes from <paramref name="Offset"/>.</summary>
public sealed record StreamByteRange(long Offset, long Length)
{
    public long End => Offset + Length;
}

public enum StreamTrackKind
{
    /// <summary>The chosen quality: the video, and the audio too unless it is separate.</summary>
    Main,

    /// <summary>A separate audio track.</summary>
    Audio,
}

/// <summary>A segment saved to disk, decrypted and checked, ready for remuxing.</summary>
/// <param name="InitPath">The init segment it needs (fragmented MP4 or WebM), saved once and shared.</param>
/// <param name="Discontinuity">The encoding changes here (or segments are missing before it).</param>
public sealed record SavedSegment(long SequenceNumber, string Path, string? InitPath, TimeSpan Duration, bool Discontinuity);

public sealed record SavedTrack(StreamTrackKind Kind, IReadOnlyList<SavedSegment> Segments)
{
    public TimeSpan Duration => TimeSpan.FromTicks(Segments.Sum(segment => segment.Duration.Ticks));
}

/// <param name="BytesDownloaded">Bytes received during this run (segments already saved by an earlier run aren't fetched again).</param>
/// <param name="WasLive">The stream was live: it was recorded until it ended or recording was stopped.</param>
public sealed record SavedStream(IReadOnlyList<SavedTrack> Tracks, long BytesDownloaded, bool WasLive)
{
    /// <summary>Subtitle tracks saved alongside, to be written beside the video (never into it).</summary>
    public IReadOnlyList<Subtitles.SavedSubtitles> Subtitles { get; init; } = [];
}

/// <param name="SegmentsDone">Segments saved, across every track (including ones saved by an earlier run).</param>
/// <param name="SegmentsKnown">Segments listed so far; a live stream adds more as it goes.</param>
/// <param name="BytesDownloaded">Bytes received during this run.</param>
public readonly record struct StreamFetchProgress(int SegmentsDone, int SegmentsKnown, long BytesDownloaded, bool IsLive)
{
    public double? Fraction => IsLive || SegmentsKnown == 0 ? null : (double)SegmentsDone / SegmentsKnown;
}
