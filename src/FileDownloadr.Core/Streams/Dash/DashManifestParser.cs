using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace FileDownloadr.Core.Streams.Dash;

/// <summary>Reads DASH manifests (ISO/IEC 23009-1), after the content-protection check has let them through.</summary>
internal static class DashManifestParser
{
    private static readonly string[] AudioCodecs = ["mp4a", "ac-3", "ec-3", "ac-4", "mp3", "opus", "vorbis", "flac", "dtsc", "dtse", "dtsh", "dtsl", "alac"];
    private static readonly string[] TextCodecs = ["stpp", "wvtt", "tx3g", "c608", "c708"];
    private const string TrickModeScheme = "http://dashif.org/guidelines/trickmode";
    private const char ByteOrderMark = (char)0xFEFF;

    public static DashManifest Parse(string xml, Uri uri)
    {
        ArgumentNullException.ThrowIfNull(xml);
        ArgumentNullException.ThrowIfNull(uri);

        // Nothing is read from a manifest that hasn't passed the check (CLAUDE.md, rule 1). A byte order mark, as text
        // decoded from UTF-8 keeps it, isn't part of the XML.
        xml = xml.TrimStart(ByteOrderMark);
        ContentProtection.EnsureAllowed(ContentProtection.CheckDashManifest(xml));

        var mpd = Load(xml).Root!;
        bool dynamic = string.Equals(Attr(mpd, "type"), "dynamic", StringComparison.OrdinalIgnoreCase);
        var presentationDuration = Duration(mpd, "mediaPresentationDuration");
        var mpdBase = BaseUrl(mpd, uri);

        var periodElements = Children(mpd, "Period").ToList();
        if (periodElements.Count == 0)
            throw Error("it has no periods");

        // When each period starts: its own start, or where the one before ends.
        var starts = new List<TimeSpan?>();
        for (int i = 0; i < periodElements.Count; i++)
        {
            TimeSpan? start = Duration(periodElements[i], "start");
            if (start is null)
            {
                if (i == 0)
                    start = TimeSpan.Zero;
                else if (starts[i - 1] is { } previous && Duration(periodElements[i - 1], "duration") is { } length)
                    start = previous + length;
            }

            starts.Add(start);
        }

        var periods = new List<DashPeriod>();
        for (int i = 0; i < periodElements.Count; i++)
        {
            if (starts[i] is not { } start)
            {
                if (dynamic)
                    continue; // An "early available" period, not yet placed on the timeline.
                throw Error($"there's no telling when period {i + 1} starts");
            }

            TimeSpan? duration = Duration(periodElements[i], "duration");
            if (duration is null && i + 1 < periodElements.Count && starts[i + 1] is { } next)
                duration = next - start;
            if (duration is null && i == periodElements.Count - 1 && presentationDuration is { } total)
                duration = total - start;
            periods.Add(ReadPeriod(periodElements[i], i, start, duration is { } d && d < TimeSpan.Zero ? TimeSpan.Zero : duration, mpdBase));
        }

        return new DashManifest
        {
            Uri = uri,
            IsDynamic = dynamic,
            MediaPresentationDuration = presentationDuration,
            MinimumUpdatePeriod = Duration(mpd, "minimumUpdatePeriod"),
            AvailabilityStartTime = Date(mpd, "availabilityStartTime"),
            TimeShiftBufferDepth = Duration(mpd, "timeShiftBufferDepth"),
            SuggestedPresentationDelay = Duration(mpd, "suggestedPresentationDelay"),
            Location = Children(mpd, "Location").Select(l => l.Value.Trim()).FirstOrDefault(l => l.Length > 0) is { } location
                ? Resolve(uri, location)
                : null,
            Periods = periods,
            UtcTimings = [.. Children(mpd, "UTCTiming").Select(t => new DashUtcTiming(Attr(t, "schemeIdUri") ?? "", Attr(t, "value") ?? ""))],
        };
    }

    private static XDocument Load(string xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            var document = XDocument.Load(reader);
            if (document.Root?.Name.LocalName != "MPD")
                throw Error("it isn't a DASH manifest");
            return document;
        }
        catch (XmlException ex)
        {
            throw Error($"it isn't valid XML ({ex.Message.TrimEnd('.')})");
        }
    }

    private static DashPeriod ReadPeriod(XElement period, int index, TimeSpan start, TimeSpan? duration, Uri parentBase)
    {
        var periodBase = BaseUrl(period, parentBase);
        var sets = Children(period, "AdaptationSet")
            .Select((set, i) => ReadAdaptationSet(set, i, period, periodBase))
            .ToList();
        return new DashPeriod
        {
            Id = Attr(period, "id"),
            Index = index,
            Start = start,
            Duration = duration,
            AdaptationSets = sets,
        };
    }

    private static DashAdaptationSet ReadAdaptationSet(XElement set, int index, XElement period, Uri parentBase)
    {
        var setBase = BaseUrl(set, parentBase);
        var representations = Children(set, "Representation")
            .Select((rep, i) => ReadRepresentation(rep, i, set, period, setBase))
            .ToList();

        var setCodecs = StreamCodecs.Split(Attr(set, "codecs"));
        var type = TypeOf(Attr(set, "contentType"), setCodecs, Attr(set, "mimeType"));
        if (type == DashContentType.Other && representations.Count > 0 && representations.All(r => r.ContentType == representations[0].ContentType))
            type = representations[0].ContentType;

        return new DashAdaptationSet
        {
            Index = index,
            Id = Attr(set, "id"),
            ContentType = type,
            Language = Attr(set, "lang"),
            Roles = [.. Children(set, "Role").Select(r => Attr(r, "value")).OfType<string>()],
            IsTrickMode = Children(set, "EssentialProperty").Concat(Children(set, "SupplementalProperty"))
                .Any(p => string.Equals(Attr(p, "schemeIdUri"), TrickModeScheme, StringComparison.OrdinalIgnoreCase)),
            Representations = representations,
        };
    }

    private static DashRepresentation ReadRepresentation(XElement rep, int index, XElement set, XElement period, Uri parentBase)
    {
        var baseUrl = BaseUrl(rep, parentBase);
        string? Inherited(string name) => Attr(rep, name) ?? Attr(set, name);

        var codecs = StreamCodecs.Split(Inherited("codecs"));
        string? mimeType = Inherited("mimeType");
        var type = TypeOf(Attr(rep, "contentType") ?? Attr(set, "contentType"), codecs, mimeType);
        string? id = Attr(rep, "id");
        long bandwidth = Long(rep, "bandwidth") ?? 0;

        var channels = Children(rep, "AudioChannelConfiguration").Concat(Children(set, "AudioChannelConfiguration"))
            .Select(c => Attr(c, "value")).FirstOrDefault();

        return new DashRepresentation
        {
            Id = id,
            Index = index,
            ContentType = type,
            Bandwidth = bandwidth,
            Width = Int(rep, "width") ?? Int(set, "width"),
            Height = Int(rep, "height") ?? Int(set, "height"),
            FrameRate = FrameRate(Inherited("frameRate")),
            Codecs = codecs,
            MimeType = mimeType,
            AudioSamplingRate = ParseInt(Inherited("audioSamplingRate")?.Split(' ')[0]),
            AudioChannels = ParseInt(channels),
            BaseUrl = baseUrl,
            Segments = Addressing([rep, set, period], baseUrl, id, bandwidth),
        };
    }

    /// <summary>
    /// The representation's addressing: the most specific of SegmentBase, SegmentList and SegmentTemplate, its
    /// attributes and children inherited from the same element at higher levels (representation first).
    /// </summary>
    private static DashAddressing Addressing(XElement[] levels, Uri baseUrl, string? id, long bandwidth)
    {
        string[] kinds = ["SegmentBase", "SegmentList", "SegmentTemplate"];
        string? kind = levels.Select(level => kinds.FirstOrDefault(k => Child(level, k) is not null)).FirstOrDefault(k => k is not null);
        if (kind is null)
            return new DashBaseAddressing { Uri = baseUrl }; // Just a file.

        var elements = levels.Select(level => Child(level, kind)).OfType<XElement>().ToList();
        string? Get(string name) => elements.Select(e => Attr(e, name)).FirstOrDefault(v => v is not null);
        XElement? Inner(string name) => elements.Select(e => Child(e, name)).FirstOrDefault(c => c is not null);

        ulong timescale = ParseULong(Get("timescale"), "timescale") ?? 1;
        if (timescale == 0)
            throw Error("a timescale is 0");
        ulong offset = ParseULong(Get("presentationTimeOffset"), "presentationTimeOffset") ?? 0;
        var init = Inner("Initialization") is { } initialization
            ? new DashInit(Attr(initialization, "sourceURL") is { } source ? Resolve(baseUrl, source) : baseUrl, Range(Attr(initialization, "range")))
            : null;

        switch (kind)
        {
            case "SegmentBase":
                return new DashBaseAddressing
                {
                    Uri = baseUrl,
                    Init = init,
                    IndexRange = Range(Get("indexRange")),
                    Timescale = timescale,
                    PresentationTimeOffset = offset,
                };

            case "SegmentList":
                var urls = elements.Select(e => Children(e, "SegmentURL").ToList()).FirstOrDefault(list => list.Count > 0) ?? [];
                return new DashListAddressing
                {
                    Init = init,
                    Segments = [.. urls.Select(u => new DashInit(Attr(u, "media") is { } media ? Resolve(baseUrl, media) : baseUrl, Range(Attr(u, "mediaRange"))))],
                    StartNumber = ParseLong(Get("startNumber"), "startNumber") ?? 1,
                    Duration = ParseULong(Get("duration"), "duration"),
                    Timeline = Timeline(Inner("SegmentTimeline")),
                    Timescale = timescale,
                    PresentationTimeOffset = offset,
                };

            default:
                string media = Get("media") ?? throw Error("a SegmentTemplate has no media pattern");
                if (Get("initialization") is { } pattern)
                    init = new DashInit(Resolve(baseUrl, DashTemplate.Format(pattern, id, bandwidth, number: null, time: null)), null);
                return new DashTemplateAddressing
                {
                    Media = media,
                    Init = init,
                    StartNumber = ParseLong(Get("startNumber"), "startNumber") ?? 1,
                    EndNumber = ParseLong(Get("endNumber"), "endNumber"),
                    Duration = ParseULong(Get("duration"), "duration"),
                    Timeline = Timeline(Inner("SegmentTimeline")),
                    RepresentationId = id,
                    Bandwidth = bandwidth,
                    Timescale = timescale,
                    PresentationTimeOffset = offset,
                };
        }
    }

    private static List<DashTimelineEntry>? Timeline(XElement? timeline) =>
        timeline is null
            ? null
            : [.. Children(timeline, "S").Select(s => new DashTimelineEntry(
                ParseULong(Attr(s, "t"), "t"),
                ParseULong(Attr(s, "d"), "d") is { } d and > 0 ? d : throw Error("a SegmentTimeline entry has no duration"),
                ParseLong(Attr(s, "r"), "r") ?? 0,
                ParseLong(Attr(s, "n"), "n")))];

    private static DashContentType TypeOf(string? contentType, IReadOnlyList<string> codecs, string? mimeType)
    {
        switch (contentType?.Trim().ToLowerInvariant())
        {
            case "video": return DashContentType.Video;
            case "audio": return DashContentType.Audio;
            case "text": return DashContentType.Text;
            case "image": return DashContentType.Image;
        }

        var families = codecs.Select(StreamCodecs.Family).ToList();
        if (families.Count > 0)
        {
            if (codecs.Any(StreamCodecs.IsVideo))
                return DashContentType.Video;
            if (families.All(f => AudioCodecs.Contains(f)))
                return DashContentType.Audio;
            if (families.All(f => TextCodecs.Contains(f)))
                return DashContentType.Text;
        }

        string mime = mimeType?.Trim().ToLowerInvariant() ?? "";
        if (mime.StartsWith("video/", StringComparison.Ordinal))
            return DashContentType.Video;
        if (mime.StartsWith("audio/", StringComparison.Ordinal))
            return DashContentType.Audio;
        if (mime.StartsWith("text/", StringComparison.Ordinal) || mime == "application/ttml+xml")
            return DashContentType.Text;
        if (mime.StartsWith("image/", StringComparison.Ordinal))
            return DashContentType.Image;
        return DashContentType.Other;
    }

    /// <summary>This level's base link: its first BaseURL resolved against the level above, or the level above's.</summary>
    private static Uri BaseUrl(XElement element, Uri parent) =>
        Children(element, "BaseURL").Select(b => b.Value.Trim()).FirstOrDefault() is { Length: > 0 } text
            ? Resolve(parent, text)
            : parent;

    private static Uri Resolve(Uri baseUri, string link) =>
        Uri.TryCreate(baseUri, link.Trim(), out var uri) && uri.Scheme is "http" or "https"
            ? uri
            : throw Error($"the link \"{link}\" can't be used");

    /// <summary>"first-last", both included.</summary>
    private static StreamByteRange? Range(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        string[] parts = text.Split('-');
        if (parts.Length == 2
            && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long first)
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long last)
            && last >= first)
        {
            return new StreamByteRange(first, last - first + 1);
        }

        throw Error($"the byte range \"{text}\" can't be read");
    }

    /// <summary>"25", "29.97" or "30000/1001".</summary>
    private static double? FrameRate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        string[] parts = text.Split('/');
        var invariant = CultureInfo.InvariantCulture;
        if (parts.Length == 1 && double.TryParse(parts[0], NumberStyles.Float, invariant, out double rate) && rate > 0)
            return rate;
        if (parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, invariant, out double frames)
            && double.TryParse(parts[1], NumberStyles.Float, invariant, out double per) && per > 0 && frames > 0)
        {
            return frames / per;
        }

        return null; // Only used to rank qualities, so an odd value is left out rather than refused.
    }

    private static TimeSpan? Duration(XElement element, string name)
    {
        string? text = Attr(element, name);
        if (text is null)
            return null;
        try
        {
            return XmlConvert.ToTimeSpan(text.Trim());
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw Error($"the {name} \"{text}\" can't be read");
        }
    }

    private static DateTimeOffset? Date(XElement element, string name)
    {
        string? text = Attr(element, name);
        if (text is null)
            return null;
        return DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : throw Error($"the {name} \"{text}\" can't be read");
    }

    private static long? Long(XElement element, string name) => ParseLong(Attr(element, name), name);

    private static int? Int(XElement element, string name) => ParseInt(Attr(element, name));

    private static int? ParseInt(string? text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : null;

    private static long? ParseLong(string? text, string name) =>
        text is null ? null
        : long.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value) ? value
        : throw Error($"the {name} \"{text}\" isn't a number");

    private static ulong? ParseULong(string? text, string name) =>
        text is null ? null
        : ulong.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) ? value
        : throw Error($"the {name} \"{text}\" isn't a number");

    private static string? Attr(XElement element, string name) => element.Attribute(name)?.Value;

    private static IEnumerable<XElement> Children(XElement element, string name) => element.Elements().Where(e => e.Name.LocalName == name);

    private static XElement? Child(XElement element, string name) => Children(element, name).FirstOrDefault();

    internal static DashManifestException Error(string problem) => new($"The stream's manifest couldn't be read: {problem}.");
}
