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
    public IReadOnlyList<Subtitles.StreamSubtitleTrack> Subtitles { get; init; } = [];

    /// <summary>The chosen quality; null when the link was a media playlist (one quality only).</summary>
    public HlsVariant? Variant { get; init; }

    /// <summary>The file to save as, from the codecs the master playlist gives (MP4 when it doesn't say).</summary>
    public StreamContainer Container { get; init; }
}
