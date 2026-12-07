using System.Globalization;
using System.Text;

namespace FileDownloadr.Core.Streams.Dash;

/// <summary>
/// A piece of a representation. <paramref name="Key"/> names it in the saved list and its file: its start on the
/// manifest's timeline in ticks, which stays the same every time the manifest is read and grows from piece to piece,
/// across periods too (where numbers and media times may start again).
/// </summary>
public sealed record DashSegment(long Key, Uri Uri, StreamByteRange? Range, TimeSpan Start, TimeSpan Duration)
{
    public TimeSpan End => Start + Duration;
}

/// <summary>Fills in SegmentTemplate patterns: <c>$RepresentationID$</c>, <c>$Number$</c>, <c>$Time$</c>,
/// <c>$Bandwidth$</c> (the last three optionally with a width, <c>$Number%05d$</c>) and <c>$$</c>.</summary>
internal static class DashTemplate
{
    public static string Format(string pattern, string? representationId, long bandwidth, long? number, ulong? time)
    {
        var text = new StringBuilder(pattern.Length + 16);
        int i = 0;
        while (i < pattern.Length)
        {
            int open = pattern.IndexOf('$', i);
            if (open < 0)
            {
                text.Append(pattern, i, pattern.Length - i);
                break;
            }

            text.Append(pattern, i, open - i);
            int close = pattern.IndexOf('$', open + 1);
            if (close < 0)
                throw DashManifestParser.Error($"the pattern \"{pattern}\" has an unclosed $");
            string name = pattern[(open + 1)..close];
            i = close + 1;
            if (name.Length == 0)
            {
                text.Append('$');
                continue;
            }

            int percent = name.IndexOf('%');
            string identifier = percent < 0 ? name : name[..percent];
            int width = percent < 0 ? 1 : Width(name[percent..], pattern);
            string value = identifier switch
            {
                "RepresentationID" when percent < 0 => representationId ?? throw DashManifestParser.Error("a representation has no id for its pattern"),
                "Number" => Padded(number ?? throw Unusable(pattern), width),
                "Time" => Padded(time ?? throw Unusable(pattern), width),
                "Bandwidth" => Padded(bandwidth, width),
                _ => throw DashManifestParser.Error($"the pattern \"{pattern}\" uses ${name}$, which isn't supported"),
            };
            text.Append(value);
        }

        return text.ToString();
    }

    /// <summary>"%05d" gives 5; "%d" gives 1.</summary>
    private static int Width(string format, string pattern)
    {
        if (format.Length >= 2 && format[^1] == 'd')
        {
            string digits = format[1..^1];
            if (digits.Length == 0)
                return 1;
            if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int width) && width is >= 1 and <= 32)
                return width;
        }

        throw DashManifestParser.Error($"the pattern \"{pattern}\" has a format that isn't supported");
    }

    private static string Padded(long value, int width) => value.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0');

    private static string Padded(ulong value, int width) => value.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0');

    private static DashManifestException Unusable(string pattern) =>
        DashManifestParser.Error($"the pattern \"{pattern}\" can't be used with how its pieces are timed");
}

/// <summary>Works out the pieces a SegmentTemplate or SegmentList describes, for a static manifest or, live, those available now.</summary>
internal static class DashSegments
{
    /// <summary>Live pieces further back than this are left out when the manifest doesn't say how far back they stay.</summary>
    private static readonly TimeSpan DefaultLiveWindow = TimeSpan.FromMinutes(30);

    /// <summary>At most this many pieces from one representation and period (a safety limit).</summary>
    private const long MaxPieces = 1_000_000;

    private readonly record struct Timed(ulong Time, ulong Duration, long Number);

    public static List<DashSegment> List(DashManifest manifest, DashPeriod period, DashRepresentation representation, DateTimeOffset now)
    {
        switch (representation.Segments)
        {
            case DashTemplateAddressing template:
                var times = template.Timeline is { } timeline
                    ? FromTimeline(manifest, period, template, timeline, template.StartNumber, now)
                    : FromDuration(manifest, period, template, template.Duration, template.StartNumber, template.EndNumber, now);
                return [.. Pieces(period, template, times, t => new DashInit(
                    Resolve(representation.BaseUrl, DashTemplate.Format(template.Media, template.RepresentationId, template.Bandwidth, t.Number, t.Time)), null))];

            case DashListAddressing list:
                if (list.Segments.Count == 0)
                    throw DashManifestParser.Error("a SegmentList lists no pieces");
                List<Timed> listed;
                if (list.Timeline is { } listTimeline)
                    listed = FromTimeline(manifest, period, list, listTimeline, list.StartNumber, now);
                else if (list.Duration is { } duration)
                    listed = [.. Enumerable.Range(0, list.Segments.Count).Select(i => new Timed(list.PresentationTimeOffset + (ulong)i * duration, duration, list.StartNumber + i))];
                else if (list.Segments.Count == 1)
                    listed = [new Timed(list.PresentationTimeOffset, PeriodUnits(period, list) ?? 0, list.StartNumber)];
                else
                    throw DashManifestParser.Error("a SegmentList doesn't say how long its pieces are");
                listed = [.. listed.Where(t => t.Number >= list.StartNumber && t.Number - list.StartNumber < list.Segments.Count)];
                return [.. Pieces(period, list, listed, t => list.Segments[(int)(t.Number - list.StartNumber)])];

            default:
                throw new InvalidOperationException("SegmentBase pieces come from the file's index.");
        }
    }

    /// <summary>A piece's key: its start on the manifest's timeline, in ticks.</summary>
    public static long Key(DashPeriod period, ulong time, ulong presentationTimeOffset, ulong timescale) =>
        (long)Int128.Clamp(period.Start.Ticks + ((Int128)time - presentationTimeOffset) * TimeSpan.TicksPerSecond / timescale, 0, long.MaxValue);

    public static TimeSpan Ticks(ulong duration, ulong timescale) =>
        TimeSpan.FromTicks((long)Int128.Min((Int128)duration * TimeSpan.TicksPerSecond / timescale, long.MaxValue));

    private static IEnumerable<DashSegment> Pieces(DashPeriod period, DashAddressing addressing, List<Timed> times, Func<Timed, DashInit> link)
    {
        long previous = -1;
        foreach (var t in times)
        {
            long key = Math.Max(Key(period, t.Time, addressing.PresentationTimeOffset, addressing.Timescale), previous + 1);
            previous = key;
            var where = link(t);
            yield return new DashSegment(key, where.Uri, where.Range, TimeSpan.FromTicks(key), Ticks(t.Duration, addressing.Timescale));
        }
    }

    /// <summary>The period's length in media time, when known.</summary>
    private static ulong? PeriodUnits(DashPeriod period, DashAddressing addressing) =>
        period.Duration is { } duration ? ToUnits(duration, addressing.Timescale) : null;

    private static ulong ToUnits(TimeSpan span, ulong timescale) =>
        span <= TimeSpan.Zero ? 0 : (ulong)Int128.Min((Int128)span.Ticks * timescale / TimeSpan.TicksPerSecond, ulong.MaxValue);

    /// <summary>Live: how far the period has got by now, in media time (null for a static manifest).</summary>
    private static Int128? LiveUnits(DashManifest manifest, DashPeriod period, DashAddressing addressing, DateTimeOffset now)
    {
        if (!manifest.IsDynamic)
            return null;
        var start = manifest.AvailabilityStartTime
            ?? throw DashManifestParser.Error("a live manifest doesn't say when the stream started (availabilityStartTime)");
        var elapsed = now - start - period.Start;
        return (Int128)elapsed.Ticks * addressing.Timescale / TimeSpan.TicksPerSecond;
    }

    private static List<Timed> FromTimeline(
        DashManifest manifest, DashPeriod period, DashAddressing addressing, IReadOnlyList<DashTimelineEntry> timeline, long startNumber, DateTimeOffset now)
    {
        ulong pto = addressing.PresentationTimeOffset;
        Int128? periodEnd = PeriodUnits(period, addressing) is { } units ? (Int128)pto + units : null;
        Int128? liveNow = LiveUnits(manifest, period, addressing, now) is { } live ? pto + live : null;

        var times = new List<Timed>();
        ulong time = 0;
        long number = startNumber;
        for (int i = 0; i < timeline.Count; i++)
        {
            var entry = timeline[i];
            time = entry.Time ?? time;
            number = entry.Number ?? number;
            long repeat = entry.Repeat;
            if (repeat < 0)
            {
                // Up to the next entry's start, or the period's end, or (live) what has been made by now.
                Int128? until = i + 1 < timeline.Count && timeline[i + 1].Time is { } next ? next : periodEnd;
                if (liveNow is { } edge && (until is null || edge < until))
                {
                    repeat = edge <= time ? -1 : (long)Int128.Min((edge - time) / entry.Duration, MaxPieces) - 1;
                }
                else if (until is { } end)
                {
                    repeat = end <= time ? -1 : (long)Int128.Min((end - time + entry.Duration - 1) / entry.Duration, MaxPieces) - 1;
                }
                else
                {
                    throw DashManifestParser.Error("a SegmentTimeline repeats without end");
                }
            }

            for (long r = 0; r <= repeat; r++)
            {
                if (times.Count >= MaxPieces)
                    throw DashManifestParser.Error("it lists too many pieces");
                if (periodEnd is { } end && time >= end)
                    break; // Pieces past the period's end belong to no period.
                times.Add(new Timed(time, entry.Duration, number));
                time += entry.Duration;
                number++;
            }
        }

        return times;
    }

    private static List<Timed> FromDuration(
        DashManifest manifest, DashPeriod period, DashAddressing addressing, ulong? duration, long startNumber, long? endNumber, DateTimeOffset now)
    {
        if (duration is not { } d || d == 0)
            throw DashManifestParser.Error("a SegmentTemplate says neither how long its pieces are nor when they start");

        long first = 0;
        long count;
        ulong? periodUnits = PeriodUnits(period, addressing);
        // A last piece of under 1% of the usual length is taken to be rounding in the manifest, not a piece.
        long? inPeriod = periodUnits is { } units ? (long)Math.Min(units / d + (units % d > d / 100 ? 1UL : 0UL), (ulong)MaxPieces) : null;
        if (endNumber is { } last)
            inPeriod = Math.Min(inPeriod ?? long.MaxValue, last - startNumber + 1);

        if (LiveUnits(manifest, period, addressing, now) is { } elapsed)
        {
            // Live: the pieces that have ended by now, as far back as they stay available.
            if (elapsed <= 0)
                return [];
            long made = (long)Int128.Min(elapsed / d, long.MaxValue);
            count = inPeriod is { } limit ? Math.Min(made, limit) : made;
            var window = manifest.TimeShiftBufferDepth ?? DefaultLiveWindow;
            long kept = (long)Int128.Clamp((Int128)ToUnits(window, addressing.Timescale) / d + 1, 1, MaxPieces);
            first = Math.Max(0, count - kept);
        }
        else
        {
            count = inPeriod ?? throw DashManifestParser.Error("there's no telling how long a period is, so not how many pieces it has");
        }

        var times = new List<Timed>((int)Math.Max(0, Math.Min(count - first, 100_000)));
        for (long k = first; k < count; k++)
            times.Add(new Timed(addressing.PresentationTimeOffset + (ulong)k * d, d, startNumber + k));
        return times;
    }

    private static Uri Resolve(Uri baseUri, string link) =>
        Uri.TryCreate(baseUri, link, out var uri) && uri.Scheme is "http" or "https"
            ? uri
            : throw DashManifestParser.Error($"the link \"{link}\" can't be used");
}
