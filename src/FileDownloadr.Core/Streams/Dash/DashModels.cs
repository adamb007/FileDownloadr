using FileDownloadr.Core.Downloads;

namespace FileDownloadr.Core.Streams.Dash;

/// <summary>
/// A DASH manifest (MPD): its periods, and in each the adaptation sets (video, audio...) and their representations
/// (qualities), with everything inherited from higher levels already applied and every link resolved.
/// </summary>
public sealed record DashManifest
{
    /// <summary>
    /// Reads a manifest downloaded from <paramref name="uri"/> (where it really came from, after redirects: relative
    /// links are resolved against it). The content-protection check runs first: a protected manifest throws
    /// <see cref="ContentProtectedException"/> and nothing in it is read. A manifest that can't be read throws
    /// <see cref="DashManifestException"/>.
    /// </summary>
    public static DashManifest Parse(string xml, Uri uri) => DashManifestParser.Parse(xml, uri);

    /// <summary>Where the manifest came from.</summary>
    public required Uri Uri { get; init; }

    /// <summary>type="dynamic": a live stream, whose manifest is reloaded and which is recorded until it ends.</summary>
    public bool IsDynamic { get; init; }

    public TimeSpan? MediaPresentationDuration { get; init; }

    /// <summary>How often a live manifest should be reloaded.</summary>
    public TimeSpan? MinimumUpdatePeriod { get; init; }

    /// <summary>When a live stream's timeline started (its time zero), for working out which pieces exist yet.</summary>
    public DateTimeOffset? AvailabilityStartTime { get; init; }

    /// <summary>How far back a live stream's pieces stay available.</summary>
    public TimeSpan? TimeShiftBufferDepth { get; init; }

    public TimeSpan? SuggestedPresentationDelay { get; init; }

    /// <summary>Where to reload the manifest from, when it says (<c>Location</c>).</summary>
    public Uri? Location { get; init; }

    /// <summary>Where the right time can be found (UTCTiming: scheme and value), so live pieces are asked for only once they exist.</summary>
    public IReadOnlyList<DashUtcTiming> UtcTimings { get; init; } = [];

    public required IReadOnlyList<DashPeriod> Periods { get; init; }

    /// <summary>When the whole presentation ends, if the manifest says.</summary>
    public TimeSpan? End => MediaPresentationDuration ?? (Periods.Count > 0 ? Periods[^1].End : null);
}

/// <summary>A part of the presentation (programme, advert...), on the manifest's timeline.</summary>
public sealed record DashPeriod
{
    public string? Id { get; init; }

    /// <summary>Its position in the manifest, from 0.</summary>
    public int Index { get; init; }

    public TimeSpan Start { get; init; }

    /// <summary>How long it lasts, when known (its own duration, or up to the next period or the presentation's end).</summary>
    public TimeSpan? Duration { get; init; }

    public TimeSpan? End => Start + Duration;

    public required IReadOnlyList<DashAdaptationSet> AdaptationSets { get; init; }
}

public enum DashContentType
{
    Other,
    Video,
    Audio,
    Text,
    Image,
}

/// <summary>One kind of content (a video, an audio language...) in the representations it is offered in.</summary>
public sealed record DashAdaptationSet
{
    /// <summary>Its position in the period, from 0.</summary>
    public int Index { get; init; }

    public string? Id { get; init; }

    public DashContentType ContentType { get; init; }

    public string? Language { get; init; }

    /// <summary>Role values, such as "main" or "commentary".</summary>
    public IReadOnlyList<string> Roles { get; init; } = [];

    /// <summary>Key frames only, for fast-forwarding (not something to download).</summary>
    public bool IsTrickMode { get; init; }

    public required IReadOnlyList<DashRepresentation> Representations { get; init; }
}

/// <summary>One quality of an adaptation set.</summary>
public sealed record DashRepresentation
{
    public string? Id { get; init; }

    /// <summary>Its position in the adaptation set, from 0.</summary>
    public int Index { get; init; }

    public DashContentType ContentType { get; init; }

    /// <summary>Bits per second.</summary>
    public long Bandwidth { get; init; }

    public int? Width { get; init; }

    public int? Height { get; init; }

    public double? FrameRate { get; init; }

    public IReadOnlyList<string> Codecs { get; init; } = [];

    public string? MimeType { get; init; }

    public int? AudioSamplingRate { get; init; }

    public int? AudioChannels { get; init; }

    /// <summary>Its base link, resolved through every level's BaseURL.</summary>
    public required Uri BaseUrl { get; init; }

    /// <summary>Where its pieces are.</summary>
    public required DashAddressing Segments { get; init; }

    public long Pixels => (long)(Width ?? 0) * (Height ?? 0);

    public bool HasVideo => ContentType == DashContentType.Video || Height is not null || Codecs.Any(StreamCodecs.IsVideo);
}

/// <summary>A UTCTiming element: how to find the time the stream goes by.</summary>
public sealed record DashUtcTiming(string Scheme, string Value);

/// <summary>An init segment: a link, and part of it when it is in the same file as the media.</summary>
public sealed record DashInit(Uri Uri, StreamByteRange? Range);

/// <summary>One <c>S</c> element of a SegmentTimeline: <paramref name="Repeat"/> more pieces of the same duration
/// follow the first (-1: up to the next entry, the period's end or, live, now).</summary>
public sealed record DashTimelineEntry(ulong? Time, ulong Duration, long Repeat, long? Number);

/// <summary>Where a representation's pieces are. Times are in <see cref="Timescale"/> units.</summary>
public abstract record DashAddressing
{
    public ulong Timescale { get; init; } = 1;

    /// <summary>The media time that plays at the start of the period.</summary>
    public ulong PresentationTimeOffset { get; init; }
}

/// <summary>SegmentTemplate: pieces named by a pattern, numbered ($Number$) or timed ($Time$).</summary>
public sealed record DashTemplateAddressing : DashAddressing
{
    /// <summary>The media pattern, as the manifest gives it (substituted and resolved against <see cref="DashRepresentation.BaseUrl"/>).</summary>
    public required string Media { get; init; }

    public DashInit? Init { get; init; }

    public long StartNumber { get; init; } = 1;

    public long? EndNumber { get; init; }

    /// <summary>Every piece's duration, without a timeline.</summary>
    public ulong? Duration { get; init; }

    public IReadOnlyList<DashTimelineEntry>? Timeline { get; init; }

    /// <summary>For $RepresentationID$ and $Bandwidth$.</summary>
    public string? RepresentationId { get; init; }

    public long Bandwidth { get; init; }
}

/// <summary>SegmentList: every piece listed.</summary>
public sealed record DashListAddressing : DashAddressing
{
    public DashInit? Init { get; init; }

    public required IReadOnlyList<DashInit> Segments { get; init; }

    public long StartNumber { get; init; } = 1;

    public ulong? Duration { get; init; }

    public IReadOnlyList<DashTimelineEntry>? Timeline { get; init; }
}

/// <summary>SegmentBase (or nothing at all): one file, its init and index found by byte range.</summary>
public sealed record DashBaseAddressing : DashAddressing
{
    public required Uri Uri { get; init; }

    /// <summary>The init segment's link and bytes, when given.</summary>
    public DashInit? Init { get; init; }

    /// <summary>The index (an MP4 sidx box, or WebM Cues) listing the file's pieces.</summary>
    public StreamByteRange? IndexRange { get; init; }
}

/// <summary>A DASH manifest couldn't be read, or offers nothing that can be downloaded.</summary>
public sealed class DashManifestException(string message) : DownloadException(message);
