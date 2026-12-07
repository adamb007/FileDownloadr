using System.Text;
using FileDownloadr.Core.Streams.Mp4;
using FileDownloadr.Core.Streams.Protection;

namespace FileDownloadr.Core.Streams.Subtitles;

/// <summary>
/// Joins a subtitle track's pieces into one file beside the video: WebVTT (as text, or <c>wvtt</c> in fragmented MP4)
/// as <c>.vtt</c>, TTML (as text, or <c>stpp</c> in fragmented MP4) as <c>.ttml</c>, or either as <c>.srt</c>. Cues are
/// timed from the start of the saved video, cues repeated across pieces are joined, and every piece passes the
/// content-protection check again as it is read (CLAUDE.md, rule 1).
/// </summary>
public static class SubtitleWriter
{
    private const double MpegTsClock = 90_000;
    private const long MpegTsWrap = 1L << 33;
    private static readonly TimeSpan Touching = TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// Writes each of the stream's subtitle tracks into <paramref name="folder"/>, timed from the start of the saved
    /// video, and returns the files with the ending each should have beside it (such as ".en.vtt"). A track that can't be
    /// read is left out, so the video is still saved; a protected one throws <see cref="ContentProtectedException"/>.
    /// </summary>
    /// <param name="dash">The stream came from a DASH manifest; otherwise HLS.</param>
    public static async Task<IReadOnlyList<SubtitleFile>> WriteAllAsync(
        SavedStream download, SubtitleOutput output, bool dash, string folder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(download);
        var files = new List<SubtitleFile>();
        if (output == SubtitleOutput.None || download.Subtitles.Count == 0)
            return files;

        // Where the video starts: HLS, on the media timeline (what timestamp maps refer to); DASH, the main track's
        // first piece on the manifest's timeline.
        Directory.CreateDirectory(folder);
        var origin = dash
            ? download.Tracks.FirstOrDefault(t => t.Segments.Count > 0) is { } main ? TimeSpan.FromTicks(main.Segments[0].SequenceNumber) : TimeSpan.Zero
            : await StreamRemuxer.StartAsync(download, Path.Combine(folder, "start.samples"), cancellationToken).ConfigureAwait(false) ?? TimeSpan.Zero;

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < download.Subtitles.Count; i++)
        {
            var subtitles = download.Subtitles[i];
            string path = Path.Combine(folder, $"subtitles-{i}.out");
            string? extension;
            try
            {
                extension = await WriteAsync(subtitles, output, dash, origin, path, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is StreamFormatException or ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
            {
                continue;
            }

            if (extension is not null)
                files.Add(new SubtitleFile(path, Suffix(subtitles.Track, extension, taken)));
        }

        return files;
    }

    /// <summary>
    /// The ending of a subtitle file's name, as players look for it beside the video: the language ("und" when not
    /// given), ".forced" or ".sdh" when they are, a number when two tracks would share a name, then the extension.
    /// </summary>
    internal static string Suffix(StreamSubtitleTrack track, string extension, HashSet<string> taken)
    {
        string language = new([.. (track.Language ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c == '-')]);
        string name = language.Length > 0 ? language : "und";
        if (track.IsForced)
            name += ".forced";
        if (track.IsForHearingImpaired)
            name += ".sdh";
        string unique = name;
        for (int n = 2; !taken.Add(unique); n++)
            unique = $"{name}.{n}";
        return $".{unique}{extension}";
    }

    /// <summary>
    /// Writes <paramref name="subtitles"/> to <paramref name="outputPath"/> and returns its extension (<c>.vtt</c>,
    /// <c>.ttml</c> or <c>.srt</c>), or null when there was nothing to save.
    /// </summary>
    /// <param name="dash">The pieces come from a DASH manifest (keyed by their start on its timeline); otherwise HLS.</param>
    /// <param name="origin">When the saved video starts: HLS, on the media timeline (as MPEG-TS timestamps give it);
    /// DASH, on the manifest's timeline.</param>
    internal static async Task<string?> WriteAsync(
        SavedSubtitles subtitles, SubtitleOutput output, bool dash, TimeSpan origin, string outputPath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subtitles);
        var cues = new List<SubtitleCue>();
        var blocks = new List<string>();
        bool? ttml = null;
        byte[]? onlyDocument = null;
        int documents = 0;
        var inits = new Dictionary<string, (uint, List<Mp4SourceTrack> Tracks)>(StringComparer.Ordinal);

        foreach (var segment in subtitles.Segments)
        {
            byte[] data = await File.ReadAllBytesAsync(segment.Path, ct).ConfigureAwait(false);
            ContentProtection.EnsureAllowed(ContentProtection.CheckSegment(data));
            var key = TimeSpan.FromTicks(segment.SequenceNumber);
            bool wholeFile = segment.InitPath == segment.Path;

            if (SubtitleText.LooksLikeText(data))
            {
                string text = Encoding.UTF8.GetString(data);
                if (text.TrimStart('﻿').StartsWith("WEBVTT", StringComparison.Ordinal))
                {
                    ttml ??= false;
                    var document = WebVtt.Read(text);
                    if (blocks.Count == 0)
                        blocks.AddRange(document.Blocks);
                    // Where cue time 0 is: HLS, by the timestamp map (none: the start of the video); DASH, the period
                    // start for a whole file, otherwise the manifest's timeline.
                    var zero = !dash
                        ? document.TimestampMap is { } map ? MpegTsTime(map.MpegTs, origin) - map.Local : origin
                        : wholeFile ? key : TimeSpan.Zero;
                    cues.AddRange(document.Cues.Select(c => c with { Start = c.Start + zero, End = c.End + zero }));
                }
                else
                {
                    ttml ??= true;
                    var zero = dash ? wholeFile ? key : TimeSpan.Zero : origin;
                    cues.AddRange(Ttml.Read(data).Select(c => c with { Start = c.Start + zero, End = c.End + zero }));
                    documents++;
                    onlyDocument = documents == 1 && zero == origin ? data : null;
                }

                continue;
            }

            if (segment.InitPath is not { } initPath)
                throw new StreamFormatException("a subtitle piece is in a format that can't be saved");
            documents = 2; // Not a single document to keep as it is.
            byte[] initData = wholeFile ? data : await File.ReadAllBytesAsync(initPath, ct).ConfigureAwait(false);
            if (!inits.TryGetValue(initPath, out var init))
            {
                if (!wholeFile)
                    ContentProtection.EnsureAllowed(ContentProtection.CheckSegment(initData));
                init = FragmentedMp4.ReadInit(initData);
                inits[initPath] = init;
            }

            bool? isTtml = ReadFragments(data, init.Tracks, dash ? key : null, cues);
            ttml ??= isTtml;
        }

        if (ttml is null)
            return null;
        var ordered = Join(cues, origin);
        string extension = output == SubtitleOutput.Srt ? ".srt" : ttml.Value ? ".ttml" : ".vtt";
        if (extension == ".ttml" && documents == 1 && onlyDocument is not null)
        {
            await File.WriteAllBytesAsync(outputPath, onlyDocument, ct).ConfigureAwait(false); // Exactly as sent.
            return extension;
        }

        if (ordered.Count == 0)
            return null;
        string content = extension switch
        {
            ".srt" => Srt.Write(ordered),
            ".ttml" => Ttml.Write(ordered, subtitles.Track.Language),
            _ => WebVtt.Write(ordered, blocks),
        };
        await File.WriteAllTextAsync(outputPath, content, new UTF8Encoding(false), ct).ConfigureAwait(false);
        return extension;
    }

    /// <summary>
    /// Reads the cues of a fragmented MP4 piece's subtitle track (<c>wvtt</c> or <c>stpp</c>), on the stream's timeline:
    /// HLS, its media time; DASH, from the piece's start (<paramref name="dashStart"/>) on the manifest's timeline.
    /// Returns whether they were TTML, or null when the piece has no subtitle track.
    /// </summary>
    private static bool? ReadFragments(byte[] data, List<Mp4SourceTrack> tracks, TimeSpan? dashStart, List<SubtitleCue> cues)
    {
        var text = tracks.Where(t => t.SampleEntries.Count > 0 && Mp4Writer.EntryType(t.SampleEntries[0]) is "wvtt" or "stpp").ToList();
        if (text.Count == 0)
            throw new StreamFormatException("a subtitle piece has no WebVTT or TTML track");
        var track = text[0];
        bool ttml = Mp4Writer.EntryType(track.SampleEntries[0]) == "stpp";

        var runs = FragmentedMp4.ReadFragments(data, 0, new Dictionary<uint, Mp4SourceTrack> { [track.TrackId] = track })
            .Where(r => r.TrackId == track.TrackId).ToList();
        double timescale = track.Timescale == 0 ? 1 : track.Timescale;
        ulong decode = 0;
        double? firstTime = null;
        foreach (var run in runs)
        {
            decode = run.BaseDecodeTime ?? decode;
            foreach (var sample in run.Samples)
            {
                double start = ((double)decode + sample.CompositionOffset) / timescale;
                double end = start + sample.Duration / timescale;
                decode += sample.Duration;
                firstTime ??= start;
                // DASH: media time moved to the piece's start on the manifest's timeline (its presentation time offset
                // and period start allowed for); HLS: media time as it is.
                double shift = dashStart is { } piece ? piece.TotalSeconds - firstTime.Value : 0;
                var body = data.AsSpan((int)sample.Offset, sample.Size);
                if (ttml)
                {
                    var documentCues = Ttml.Read(body.ToArray());
                    // Times in the document are the track's (usual), or from the sample's start when they can't be.
                    double zero = start > 0 && documentCues.Count > 0 && documentCues.All(c => c.End.TotalSeconds <= start) ? start : 0;
                    cues.AddRange(documentCues.Select(c => c with
                    {
                        Start = Seconds(c.Start.TotalSeconds + zero + shift),
                        End = Seconds(c.End.TotalSeconds + zero + shift),
                    }));
                }
                else
                {
                    ReadWebVttSample(body, Seconds(start + shift), Seconds(end + shift), cues);
                }
            }
        }

        return ttml;
    }

    /// <summary>A <c>wvtt</c> sample: a <c>vttc</c> box per cue shown for the sample's time (with its text, settings and
    /// id), or <c>vtte</c> when nothing is shown.</summary>
    private static void ReadWebVttSample(ReadOnlySpan<byte> sample, TimeSpan start, TimeSpan end, List<SubtitleCue> cues)
    {
        foreach (var box in Mp4Read.Children(sample, 0, sample.Length).Where(b => b.Type == "vttc"))
        {
            string text = "", settings = "";
            string? id = null;
            foreach (var part in Mp4Read.Children(sample, box))
            {
                string value = Encoding.UTF8.GetString(sample[part.Body..part.End]);
                switch (part.Type)
                {
                    case "payl": text = value.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n'); break;
                    case "sttg": settings = value.Trim(); break;
                    case "iden": id = value.Trim(); break;
                }
            }

            if (text.Length > 0)
                cues.Add(new SubtitleCue(start, end, text, settings, string.IsNullOrEmpty(id) ? null : id));
        }
    }

    /// <summary>
    /// Cues moved to the video's start, in order; those over before it are left out. A cue sent again in the next piece
    /// (the same text and settings, carrying straight on or overlapping) becomes one.
    /// </summary>
    internal static List<SubtitleCue> Join(List<SubtitleCue> cues, TimeSpan origin)
    {
        var result = new List<SubtitleCue>();
        var last = new Dictionary<(string, string), int>();
        foreach (var cue in cues.Select(c => c with { Start = c.Start - origin, End = c.End - origin })
                     .Where(c => c.End > TimeSpan.Zero && c.End > c.Start)
                     .OrderBy(c => c.Start))
        {
            var moved = cue.Start < TimeSpan.Zero ? cue with { Start = TimeSpan.Zero } : cue;
            var key = (moved.Text, moved.Settings);
            if (last.TryGetValue(key, out int index) && result[index].End + Touching >= moved.Start)
            {
                if (moved.End > result[index].End)
                    result[index] = result[index] with { End = moved.End };
                continue;
            }

            last[key] = result.Count;
            result.Add(moved);
        }

        return result;
    }

    /// <summary>An MPEG-TS timestamp (90 kHz, 33 bits) as a time, taking the wrap nearest the video's start.</summary>
    private static TimeSpan MpegTsTime(long timestamp, TimeSpan origin)
    {
        double originClock = origin.TotalSeconds * MpegTsClock;
        long wraps = (long)Math.Round((originClock - timestamp) / MpegTsWrap);
        return Seconds((timestamp + wraps * (double)MpegTsWrap) / MpegTsClock);
    }

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));
}
