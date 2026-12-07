using FileDownloadr.Core.Downloads;

namespace FileDownloadr.Core.Streams.Hls;

/// <summary>An HLS playlist: a master playlist (the qualities on offer) or a media playlist (one stream's segments).</summary>
public abstract record HlsPlaylist(Uri Uri)
{
    /// <summary>
    /// Reads a playlist downloaded from <paramref name="uri"/> (relative links are resolved against it). The
    /// content-protection check runs first: a protected playlist throws <see cref="ContentProtectedException"/> and
    /// nothing in it is read. A playlist that can't be read throws <see cref="HlsPlaylistException"/>.
    /// </summary>
    public static HlsPlaylist Parse(string text, Uri uri) => HlsPlaylistParser.Parse(text, uri);
}

/// <summary>The qualities on offer (variants) and the separate audio, subtitle and video tracks they use.</summary>
public sealed record HlsMasterPlaylist(Uri Uri, IReadOnlyList<HlsVariant> Variants, IReadOnlyList<HlsRendition> Renditions)
    : HlsPlaylist(Uri)
{
    /// <summary>The renditions of one type in a group, in playlist order.</summary>
    public IReadOnlyList<HlsRendition> Group(HlsRenditionType type, string? groupId) =>
        groupId is null ? [] : [.. Renditions.Where(r => r.Type == type && r.GroupId == groupId)];
}

/// <summary>One quality (<c>#EXT-X-STREAM-INF</c>).</summary>
public sealed record HlsVariant
{
    public required Uri Uri { get; init; }

    /// <summary>Peak bits per second.</summary>
    public long Bandwidth { get; init; }

    public long? AverageBandwidth { get; init; }

    public int? Width { get; init; }

    public int? Height { get; init; }

    public double? FrameRate { get; init; }

    public IReadOnlyList<string> Codecs { get; init; } = [];

    public string? AudioGroup { get; init; }

    public string? VideoGroup { get; init; }

    public string? SubtitlesGroup { get; init; }

    public long Pixels => (long)(Width ?? 0) * (Height ?? 0);

    public bool HasVideo => Height is not null || Codecs.Any(StreamCodecs.IsVideo);

    /// <summary>"1920×1080", or null when the playlist doesn't say.</summary>
    public string? Resolution => Width is { } w && Height is { } h ? $"{w}×{h}" : null;
}

public enum HlsRenditionType
{
    Audio,
    Video,
    Subtitles,
    ClosedCaptions,
}

/// <summary>An alternative track (<c>#EXT-X-MEDIA</c>): an audio language, subtitles, or another camera angle.</summary>
public sealed record HlsRendition
{
    public required HlsRenditionType Type { get; init; }

    public required string GroupId { get; init; }

    public required string Name { get; init; }

    public string? Language { get; init; }

    public bool IsDefault { get; init; }

    public bool AutoSelect { get; init; }

    /// <summary>Its own media playlist; null when the track is inside the variant's stream.</summary>
    public Uri? Uri { get; init; }

    public string? Channels { get; init; }

    /// <summary>FORCED=YES: subtitles shown only where the dialogue isn't in the main language.</summary>
    public bool IsForced { get; init; }

    /// <summary>CHARACTERISTICS, such as "public.accessibility.describes-music-and-sound" (captions for the deaf and hard of hearing).</summary>
    public string? Characteristics { get; init; }
}

public enum HlsPlaylistType
{
    Vod,
    Event,
}

/// <summary>One stream's segments, in order.</summary>
public sealed record HlsMediaPlaylist(Uri Uri, IReadOnlyList<HlsSegment> Segments) : HlsPlaylist(Uri)
{
    public TimeSpan TargetDuration { get; init; }

    /// <summary>The sequence number of the first segment.</summary>
    public long MediaSequence { get; init; }

    public HlsPlaylistType? Type { get; init; }

    /// <summary>True when the playlist is complete (<c>#EXT-X-ENDLIST</c>); otherwise it is live and still growing.</summary>
    public bool HasEnded { get; init; }

    public bool IsLive => !HasEnded;

    public TimeSpan Duration => TimeSpan.FromTicks(Segments.Sum(segment => segment.Duration.Ticks));
}

/// <summary>Part of a file: <paramref name="Length"/> bytes from <paramref name="Offset"/>.</summary>
/// <summary>An AES-128 key (the only kind the protection check lets through).</summary>
public sealed record HlsKey(Uri Uri, byte[]? Iv)
{
    /// <summary>The IV for a segment: the playlist's, or else the segment's sequence number (RFC 8216, 5.2).</summary>
    public byte[] IvFor(long sequenceNumber)
    {
        if (Iv is not null)
            return Iv;
        var iv = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(iv.AsSpan(8), sequenceNumber);
        return iv;
    }
}

/// <summary>The init segment (<c>#EXT-X-MAP</c>) of fragmented MP4 segments.</summary>
/// <param name="Key">The key it is encrypted with, if any; its IV is always given (RFC 8216, 4.3.2.5).</param>
public sealed record HlsInitSection(Uri Uri, StreamByteRange? ByteRange, HlsKey? Key = null);

public sealed record HlsSegment
{
    public required Uri Uri { get; init; }

    public required TimeSpan Duration { get; init; }

    public required long SequenceNumber { get; init; }

    public StreamByteRange? ByteRange { get; init; }

    /// <summary>The key to decrypt it with, or null when it isn't encrypted.</summary>
    public HlsKey? Key { get; init; }

    public HlsInitSection? InitSection { get; init; }

    /// <summary>The encoding changes from this segment (<c>#EXT-X-DISCONTINUITY</c>), such as after an advert.</summary>
    public bool Discontinuity { get; init; }

    /// <summary>The segment is missing on the server (<c>#EXT-X-GAP</c>) and must not be downloaded.</summary>
    public bool IsGap { get; init; }
}

/// <summary>A playlist that couldn't be read. Not retried: downloading it again would give the same text.</summary>
public sealed class HlsPlaylistException(string message) : DownloadException(message);
