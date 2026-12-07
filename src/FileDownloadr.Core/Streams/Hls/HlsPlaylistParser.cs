using System.Globalization;

namespace FileDownloadr.Core.Streams.Hls;

/// <summary>Reads HLS playlists (RFC 8216), after the content-protection check has let them through.</summary>
internal static class HlsPlaylistParser
{
    private readonly record struct Line(int Number, string Text)
    {
        public bool IsTag => Text.StartsWith("#EXT", StringComparison.OrdinalIgnoreCase);

        public bool IsUri => !Text.StartsWith('#');

        /// <summary>The tag name, upper case (tags are matched whatever their case, as the protection check does).</summary>
        public string Tag
        {
            get
            {
                int colon = Text.IndexOf(':');
                return (colon < 0 ? Text : Text[..colon]).TrimEnd().ToUpperInvariant();
            }
        }

        public string Value
        {
            get
            {
                int colon = Text.IndexOf(':');
                return colon < 0 ? "" : Text[(colon + 1)..].Trim();
            }
        }
    }

    public static HlsPlaylist Parse(string text, Uri uri)
    {
        // Nothing is read from a playlist that hasn't passed the check (CLAUDE.md, rule 1).
        ContentProtection.EnsureAllowed(ContentProtection.CheckHlsPlaylist(text));

        var lines = text.Split('\n')
            .Select((line, index) => new Line(index + 1, line.Trim()))
            .Where(line => line.Text.Length > 0)
            .ToList();
        var tags = lines.Where(line => line.IsTag).Select(line => line.Tag).ToHashSet();

        if (tags.Contains("#EXT-X-DEFINE"))
            throw Error(null, "it uses variables (#EXT-X-DEFINE), which aren't supported yet");
        if (tags.Contains("#EXT-X-I-FRAMES-ONLY"))
            throw Error(null, "it only has key frames, for previews (#EXT-X-I-FRAMES-ONLY)");

        bool isMaster = tags.Contains("#EXT-X-STREAM-INF");
        bool isMedia = tags.Contains("#EXTINF") || tags.Contains("#EXT-X-TARGETDURATION");
        if (isMaster && isMedia)
            throw Error(null, "it mixes qualities and segments");
        if (isMaster)
            return ParseMaster(lines, uri);
        if (isMedia)
            return ParseMedia(lines, uri);
        throw Error(null, "it has no streams");
    }

    private static HlsMasterPlaylist ParseMaster(List<Line> lines, Uri baseUri)
    {
        var variants = new List<HlsVariant>();
        var renditions = new List<HlsRendition>();
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            switch (line.Tag)
            {
                case "#EXT-X-STREAM-INF":
                {
                    var attributes = Attributes(line);
                    int next = lines.FindIndex(i + 1, candidate => candidate.IsUri || candidate.Tag == "#EXT-X-STREAM-INF");
                    if (next < 0 || !lines[next].IsUri)
                        throw Error(line, "a quality has no link");

                    var (width, height) = Resolution(line, attributes.GetValueOrDefault("RESOLUTION"));
                    variants.Add(new HlsVariant
                    {
                        Uri = Resolve(lines[next], baseUri, lines[next].Text),
                        Bandwidth = Integer(line, attributes, "BANDWIDTH") ?? 0,
                        AverageBandwidth = Integer(line, attributes, "AVERAGE-BANDWIDTH"),
                        Width = width,
                        Height = height,
                        FrameRate = Decimal(line, attributes, "FRAME-RATE"),
                        Codecs = StreamCodecs.Split(attributes.GetValueOrDefault("CODECS")),
                        AudioGroup = attributes.GetValueOrDefault("AUDIO"),
                        VideoGroup = attributes.GetValueOrDefault("VIDEO"),
                        SubtitlesGroup = attributes.GetValueOrDefault("SUBTITLES"),
                    });
                    i = next;
                    break;
                }

                case "#EXT-X-MEDIA":
                    renditions.Add(Rendition(line, baseUri));
                    break;
            }
        }

        return new HlsMasterPlaylist(baseUri, variants, renditions);
    }

    private static HlsRendition Rendition(Line line, Uri baseUri)
    {
        var attributes = Attributes(line);
        var type = attributes.GetValueOrDefault("TYPE") switch
        {
            "AUDIO" => HlsRenditionType.Audio,
            "VIDEO" => HlsRenditionType.Video,
            "SUBTITLES" => HlsRenditionType.Subtitles,
            "CLOSED-CAPTIONS" => HlsRenditionType.ClosedCaptions,
            var other => throw Error(line, $"a track has an unknown type \"{other}\""),
        };
        return new HlsRendition
        {
            Type = type,
            GroupId = attributes.GetValueOrDefault("GROUP-ID") ?? throw Error(line, "a track has no group"),
            Name = attributes.GetValueOrDefault("NAME") ?? throw Error(line, "a track has no name"),
            Language = attributes.GetValueOrDefault("LANGUAGE"),
            IsDefault = attributes.GetValueOrDefault("DEFAULT") == "YES",
            AutoSelect = attributes.GetValueOrDefault("AUTOSELECT") == "YES",
            Uri = attributes.TryGetValue("URI", out string? uri) ? Resolve(line, baseUri, uri) : null,
            Channels = attributes.GetValueOrDefault("CHANNELS"),
            IsForced = attributes.GetValueOrDefault("FORCED") == "YES",
            Characteristics = attributes.GetValueOrDefault("CHARACTERISTICS"),
        };
    }

    private static HlsMediaPlaylist ParseMedia(List<Line> lines, Uri baseUri)
    {
        var segments = new List<HlsSegment>();
        TimeSpan targetDuration = default;
        long mediaSequence = 0;
        HlsPlaylistType? type = null;
        bool hasEnded = false;

        // What applies to the next segment, or to every segment from here on (keys and init sections).
        TimeSpan? duration = null;
        (long Length, long? Offset)? byteRange = null;
        bool discontinuity = false, gap = false;
        HlsKey? key = null;
        HlsInitSection? init = null;

        foreach (var line in lines)
        {
            if (line.IsUri)
            {
                if (duration is null)
                    throw Error(line, "a segment has no duration (#EXTINF)");

                var uri = Resolve(line, baseUri, line.Text);
                segments.Add(new HlsSegment
                {
                    Uri = uri,
                    Duration = duration.Value,
                    SequenceNumber = mediaSequence + segments.Count,
                    ByteRange = byteRange is { } range ? ContinueRange(line, range, uri, segments) : null,
                    Key = key,
                    InitSection = init,
                    Discontinuity = discontinuity,
                    IsGap = gap,
                });
                duration = null;
                byteRange = null;
                discontinuity = gap = false;
                continue;
            }

            switch (line.Tag)
            {
                case "#EXT-X-TARGETDURATION":
                    targetDuration = TimeSpan.FromSeconds(ParseInteger(line, line.Value));
                    break;
                case "#EXT-X-MEDIA-SEQUENCE":
                    if (segments.Count > 0)
                        throw Error(line, "the first segment's number comes after a segment");
                    mediaSequence = ParseInteger(line, line.Value);
                    break;
                case "#EXT-X-PLAYLIST-TYPE":
                    type = line.Value switch
                    {
                        "VOD" => HlsPlaylistType.Vod,
                        "EVENT" => HlsPlaylistType.Event,
                        _ => throw Error(line, $"the playlist type \"{line.Value}\" is unknown"),
                    };
                    break;
                case "#EXT-X-ENDLIST":
                    hasEnded = true;
                    break;
                case "#EXTINF":
                {
                    string value = line.Value;
                    int comma = value.IndexOf(',');
                    double seconds = ParseDecimal(line, comma < 0 ? value : value[..comma]);
                    duration = TimeSpan.FromSeconds(seconds);
                    break;
                }

                case "#EXT-X-BYTERANGE":
                    byteRange = ParseByteRange(line, line.Value);
                    break;
                case "#EXT-X-DISCONTINUITY":
                    discontinuity = true;
                    break;
                case "#EXT-X-GAP":
                    gap = true;
                    break;
                case "#EXT-X-KEY":
                    key = Key(line, baseUri);
                    break;
                case "#EXT-X-MAP":
                {
                    var attributes = Attributes(line);
                    if (!attributes.TryGetValue("URI", out string? uri))
                        throw Error(line, "the init segment has no link");
                    StreamByteRange? range = null;
                    if (attributes.TryGetValue("BYTERANGE", out string? text))
                    {
                        var (length, offset) = ParseByteRange(line, text);
                        range = new StreamByteRange(offset ?? 0, length);
                    }

                    if (key is { Iv: null })
                        throw Error(line, "the init segment is encrypted but its key has no IV");
                    init = new HlsInitSection(Resolve(line, baseUri, uri), range, key);
                    break;
                }
            }
        }

        if (duration is not null)
            throw Error(lines[^1], "the last segment has no link");

        return new HlsMediaPlaylist(baseUri, segments)
        {
            TargetDuration = targetDuration,
            MediaSequence = mediaSequence,
            Type = type,
            HasEnded = hasEnded,
        };
    }

    /// <summary>A byte range without an offset carries on from the previous segment, which must be the same file.</summary>
    private static StreamByteRange ContinueRange(Line line, (long Length, long? Offset) range, Uri uri, List<HlsSegment> segments)
    {
        if (range.Offset is { } offset)
            return new StreamByteRange(offset, range.Length);
        if (segments.Count > 0 && segments[^1] is { ByteRange: { } previous } last && last.Uri == uri)
            return new StreamByteRange(previous.End, range.Length);
        throw Error(line, "a segment's byte range has no start");
    }

    /// <summary>The key for the segments that follow. The protection check has already refused anything but AES-128.</summary>
    private static HlsKey? Key(Line line, Uri baseUri)
    {
        var attributes = Attributes(line);
        return attributes.GetValueOrDefault("METHOD") switch
        {
            "NONE" => null,
            "AES-128" => new HlsKey(
                Resolve(line, baseUri, attributes["URI"], allowData: true),
                attributes.TryGetValue("IV", out string? iv) ? ParseIv(line, iv) : null),
            _ => throw new ContentProtectedException(ProtectionCheck.Uncertain($"Line {line.Number}: the key's method is unexpected.")),
        };
    }

    private static byte[] ParseIv(Line line, string text)
    {
        if (!text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || text.Length is <= 2 or > 34)
            throw Error(line, "the key's IV isn't a 128-bit hexadecimal number");
        try
        {
            return Convert.FromHexString(text[2..].PadLeft(32, '0'));
        }
        catch (FormatException)
        {
            throw Error(line, "the key's IV isn't a 128-bit hexadecimal number");
        }
    }

    private static (long Length, long? Offset) ParseByteRange(Line line, string text)
    {
        int at = text.IndexOf('@');
        long length = ParseInteger(line, at < 0 ? text : text[..at]);
        long? offset = at < 0 ? null : ParseInteger(line, text[(at + 1)..]);
        if (length <= 0)
            throw Error(line, "a byte range is empty");
        return (length, offset);
    }

    private static (int? Width, int? Height) Resolution(Line line, string? text)
    {
        if (text is null)
            return (null, null);
        var parts = text.Split('x', 'X');
        if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int width)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int height))
        {
            throw Error(line, $"the resolution \"{text}\" can't be read");
        }

        return (width, height);
    }

    private static Dictionary<string, string> Attributes(Line line) =>
        HlsAttributes.TryParse(line.Value, out var attributes) ? attributes : throw Error(line, $"{line.Tag} can't be read");

    private static long? Integer(Line line, Dictionary<string, string> attributes, string name) =>
        attributes.TryGetValue(name, out string? text) ? ParseInteger(line, text) : null;

    private static double? Decimal(Line line, Dictionary<string, string> attributes, string name) =>
        attributes.TryGetValue(name, out string? text) ? ParseDecimal(line, text) : null;

    private static long ParseInteger(Line line, string text) =>
        long.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long value)
            ? value
            : throw Error(line, $"\"{text}\" isn't a whole number");

    private static double ParseDecimal(Line line, string text) =>
        double.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double value)
            ? value
            : throw Error(line, $"\"{text}\" isn't a number");

    /// <summary>A link relative to the playlist. Keys may also be inline (<c>data:</c>).</summary>
    private static Uri Resolve(Line line, Uri baseUri, string text, bool allowData = false) =>
        Uri.TryCreate(baseUri, text.Trim(), out var uri) && (uri.Scheme is "http" or "https" || (allowData && uri.Scheme == "data"))
            ? uri
            : throw Error(line, $"the link \"{text}\" can't be used");

    private static HlsPlaylistException Error(Line? line, string problem) =>
        new($"The stream's playlist couldn't be read: {(line is { } l ? $"line {l.Number}, " : "")}{problem}.");
}
