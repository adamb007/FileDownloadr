using FileDownloadr.Core.Streams.Dash;

namespace FileDownloadr.Core.Streams.Subtitles;

/// <summary>How a stream's subtitles are saved, beside the video. Never re-encodes anything (CLAUDE.md, rule 2).</summary>
public enum SubtitleOutput
{
    /// <summary>Not saved. The default.</summary>
    None,

    /// <summary>In the format they were sent in: WebVTT as <c>.vtt</c>, TTML as <c>.ttml</c>.</summary>
    AsSent,

    /// <summary>Converted to SubRip (<c>.srt</c>), which more players read; positions and most styling are lost.</summary>
    Srt,
}

/// <summary>A subtitle track to save alongside: its language and where it is.</summary>
public sealed record StreamSubtitleTrack
{
    /// <summary>Its language tag (such as "en" or "pt-BR"), when the playlist or manifest gives one.</summary>
    public string? Language { get; init; }

    public string? Name { get; init; }

    /// <summary>Only shown where the dialogue isn't in the main language (signs, foreign speech).</summary>
    public bool IsForced { get; init; }

    /// <summary>Captions for the deaf and hard of hearing (sounds described as well as speech).</summary>
    public bool IsForHearingImpaired { get; init; }

    /// <summary>HLS: its media playlist.</summary>
    public Uri? Playlist { get; init; }

    /// <summary>DASH: its representation.</summary>
    public DashRepresentationKey? Representation { get; init; }
}

/// <summary>A subtitle track's pieces, saved and checked.</summary>
public sealed record SavedSubtitles(StreamSubtitleTrack Track, IReadOnlyList<SavedSegment> Segments);

/// <summary>One cue: text shown from <paramref name="Start"/> to <paramref name="End"/>.</summary>
/// <param name="Text">WebVTT cue text: lines, with &lt;i&gt;, &lt;b&gt; and similar tags and &amp;amp; style escapes.</param>
/// <param name="Settings">WebVTT cue settings (position, line, align...), or empty.</param>
internal sealed record SubtitleCue(TimeSpan Start, TimeSpan End, string Text, string Settings = "", string? Id = null);

/// <summary>A subtitle file written and ready to go beside the video, and the ending its name gets (such as ".en.vtt").</summary>
public sealed record SubtitleFile(string Path, string Suffix);
