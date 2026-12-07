using FileDownloadr.Core.Streams.Dash;

namespace FileDownloadr.Core.Downloads;

/// <summary>How a stream is described.</summary>
public enum StreamFormat
{
    /// <summary>HLS: playlists. The default, so streams saved before DASH was supported still load as HLS.</summary>
    Hls,

    /// <summary>DASH: a manifest (MPD).</summary>
    Dash,
}

/// <summary>
/// A stream download's saved state: which playlists to fetch (the quality chosen when it was added, so resuming fetches
/// the same one) and how far it has got. Its pieces are kept in a work folder until they are joined into one file.
/// </summary>
public sealed class StreamDownload
{
    public StreamFormat Format { get; set; }

    /// <summary>
    /// HLS: the chosen quality's media playlist (video, or everything when the audio is inside it). DASH: the manifest.
    /// </summary>
    public required Uri Playlist { get; set; }

    /// <summary>HLS: the separate audio track's media playlist, if it has one.</summary>
    public Uri? AudioPlaylist { get; set; }

    /// <summary>DASH: the chosen representation (the video, or the audio of an audio-only stream), to find it again.</summary>
    public DashRepresentationKey? Representation { get; set; }

    /// <summary>DASH: the separate audio's representation, if there is one.</summary>
    public DashRepresentationKey? AudioRepresentation { get; set; }

    /// <summary>The chosen quality's picture height, such as 720, when the playlist said.</summary>
    public int? Height { get; set; }

    public double? FrameRate { get; set; }

    /// <summary>The chosen quality has no video.</summary>
    public bool AudioOnly { get; set; }

    /// <summary>The stream is live: it is recorded until it ends or recording is stopped.</summary>
    public bool IsLive { get; set; }

    /// <summary>The user stopped the recording: the next run saves what has been recorded instead of recording more.</summary>
    public bool StopRecording { get; set; }

    /// <summary>Bytes of the pieces saved so far.</summary>
    public long SavedBytes { get; set; }

    /// <summary>Pieces saved so far, across every track.</summary>
    public int SegmentsDone { get; set; }

    /// <summary>Pieces the playlists list so far; a live stream adds more as it goes.</summary>
    public int SegmentsKnown { get; set; }

    public StreamDownload Clone() => (StreamDownload)MemberwiseClone();
}

/// <summary>What a running stream download is doing.</summary>
public enum StreamStage
{
    /// <summary>Fetching the pieces of a stream that has ended (a video on demand).</summary>
    Downloading,

    /// <summary>Recording a live stream, until it ends or recording is stopped.</summary>
    Recording,

    /// <summary>Joining the pieces into one file (remuxing, never re-encoding).</summary>
    Joining,
}
