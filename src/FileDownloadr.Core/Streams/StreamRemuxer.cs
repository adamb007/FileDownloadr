using FileDownloadr.Core.Streams.Hls;
using FileDownloadr.Core.Streams.Mp4;
using FileDownloadr.Core.Streams.Protection;
using FileDownloadr.Core.Streams.Ts;

namespace FileDownloadr.Core.Streams;

/// <summary>
/// Joins a downloaded stream's segments into one file, remuxing only: every frame is copied as it is, never
/// re-encoded (CLAUDE.md, rule 2). Separate audio and video become one file. Every init and media segment passes the
/// content-protection check again as it is read (rule 1, defence in depth).
/// </summary>
public static class StreamRemuxer
{
    private static readonly string[] Mp4Codecs =
        ["avc1", "avc3", "hvc1", "hev1", "dvh1", "dvhe", "dva1", "dvav", "av01", "mp4a", "ac-3", "ec-3", ".mp3"];

    /// <summary>
    /// Writes the stream to <paramref name="outputPath"/> and returns the kind of file written. Fragmented MP4 (CMAF),
    /// MPEG-TS and packed audio segments with MP4 codecs are supported so far; anything else throws
    /// <see cref="StreamFormatException"/>. MPEG-TS needs a temporary file beside the output, about the size of the media.
    /// </summary>
    public static Task<StreamContainer> RemuxAsync(
        SavedStream download,
        string outputPath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default) =>
        RemuxAsync(download, outputPath, progress, alwaysLarge: false, cancellationToken);

    /// <summary>
    /// Throws <see cref="StreamFormatException"/> straight away, before anything is downloaded, when the playlist's
    /// codecs already show that the stream can't be saved yet (it needs WebM or MKV).
    /// </summary>
    public static void EnsureCanSave(HlsStreamPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        EnsureCanSave(plan.Container, plan.Variant?.Codecs ?? []);
    }

    /// <summary>
    /// Throws <see cref="StreamFormatException"/> straight away, before anything is downloaded, when a stream that
    /// needs <paramref name="container"/> for its <paramref name="codecs"/> (as its playlist or manifest gives them)
    /// can't be saved.
    /// </summary>
    public static void EnsureCanSave(StreamContainer container, IReadOnlyList<string> codecs)
    {
        ArgumentNullException.ThrowIfNull(codecs);
        if (container != StreamContainer.Mp4)
        {
            string listed = codecs.Count > 0 ? $" ({string.Join(", ", codecs)})" : "";
            throw new StreamFormatException($"its codecs{listed} need {(container == StreamContainer.WebM ? "WebM" : "MKV")}, which can't be written yet");
        }
    }

    /// <param name="alwaysLarge">Write 64-bit offsets even for a small file (for tests).</param>
    internal static async Task<StreamContainer> RemuxAsync(
        SavedStream download, string outputPath, IProgress<double>? progress, bool alwaysLarge, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(download);
        string samplesPath = outputPath + ".samples";
        try
        {
            // Reading the segments is the first half of the work, writing the file the second.
            var reading = progress is null ? null : new Scaled(progress, 0, 0.5);
            var (movieTimescale, tracks, sources) = await ReadAsync(download, samplesPath, reading, cancellationToken).ConfigureAwait(false);

            var unsupported = tracks.SelectMany(t => t.SampleEntries).Select(Mp4Writer.EntryType)
                .Where(codec => !Mp4Codecs.Contains(codec)).Distinct().ToList();
            if (unsupported.Count > 0)
                throw new StreamFormatException($"its codecs ({string.Join(", ", unsupported)}) need WebM or MKV, which can't be written yet");

            var writing = progress is null ? null : new Scaled(progress, 0.5, 0.5);
            await Mp4Writer.WriteAsync(outputPath, movieTimescale, tracks, sources, writing, cancellationToken, alwaysLarge).ConfigureAwait(false);
            return StreamContainer.Mp4;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
        {
            throw new StreamFormatException("a segment is damaged");
        }
        finally
        {
            try
            {
                File.Delete(samplesPath);
            }
            catch (IOException)
            {
                // Left in the work folder, which is deleted with it.
            }
        }
    }

    private sealed class Scaled(IProgress<double> inner, double start, double share) : IProgress<double>
    {
        public void Report(double value) => inner.Report(start + share * Math.Clamp(value, 0, 1));
    }

    /// <summary>A track read and ready to write: where it starts on the stream's timeline (seconds) and the edit list
    /// it came with (media times in <paramref name="SourceTimescale"/>, durations in <paramref name="SourceMovieTimescale"/>).</summary>
    private sealed record ReadTrack(Mp4OutputTrack Output, double Start, IReadOnlyList<Mp4Edit> SourceEdits, uint SourceMovieTimescale, uint SourceTimescale);

    /// <summary>One output track as it is built from fragmented MP4: the source tracks feeding it and where the first sample starts.</summary>
    private sealed class TrackBuilder(Mp4OutputTrack output, Mp4SourceTrack first)
    {
        private readonly Dictionary<Mp4SourceTrack, int[]> _entryMaps = new(ReferenceEqualityComparer.Instance);
        private double _carry;

        public Mp4OutputTrack Output { get; } = output;

        public Mp4SourceTrack First { get; } = first;

        /// <summary>When the first sample plays on the stream's own timeline, in seconds.</summary>
        public double? Start { get; set; }

        public ReadTrack Finish() => new(Output, Start ?? 0, First.Edits, First.MovieTimescale, First.Timescale);

        /// <summary>Output sample entry numbers for a source track's entries, adding any that are new.</summary>
        public int[] EntriesFor(Mp4SourceTrack source)
        {
            if (_entryMaps.TryGetValue(source, out int[]? map))
                return map;
            map = new int[source.SampleEntries.Count];
            for (int i = 0; i < map.Length; i++)
            {
                int existing = Output.SampleEntries.FindIndex(entry => entry.AsSpan().SequenceEqual(source.SampleEntries[i]));
                if (existing < 0)
                {
                    Output.SampleEntries.Add(source.SampleEntries[i]);
                    existing = Output.SampleEntries.Count - 1;
                }

                map[i] = existing + 1;
            }

            _entryMaps[source] = map;
            return map;
        }

        /// <summary>A duration in another timescale, carrying the rounding over so the total stays right.</summary>
        public uint Rescale(uint duration, uint from)
        {
            if (from == Output.Timescale)
                return duration;
            double exact = (double)duration * Output.Timescale / from + _carry;
            uint rounded = (uint)Math.Max(0, Math.Round(exact));
            _carry = exact - rounded;
            return rounded;
        }
    }

    private static async Task<(uint MovieTimescale, List<Mp4OutputTrack> Tracks, List<string> Sources)> ReadAsync(
        SavedStream download, string samplesPath, IProgress<double>? progress, CancellationToken ct)
    {
        var inits = new Dictionary<string, (uint MovieTimescale, List<Mp4SourceTrack> Tracks)>(StringComparer.Ordinal);
        var builders = new Dictionary<(StreamTrackKind, string Handler, int Ordinal), TrackBuilder>();
        var read = new List<ReadTrack>();
        var sources = new List<string>();
        uint movieTimescale = 0;
        FileStream? samples = null;
        int samplesSource = -1;
        int total = download.Tracks.Sum(t => t.Segments.Count), done = 0;

        try
        {
            foreach (var saved in download.Tracks)
            {
                var order = new List<TrackBuilder>();
                TsReader? ts = null;
                bool? fragmented = null;
                foreach (var segment in saved.Segments)
                {
                    bool isFragmented = segment.InitPath is not null;
                    if (fragmented is { } f && f != isFragmented)
                        throw new StreamFormatException("a track mixes fragmented MP4 and MPEG-TS segments");
                    fragmented = isFragmented;

                    if (isFragmented)
                    {
                        movieTimescale = await ReadFragmentAsync(saved.Kind, segment, inits, builders, order, sources, movieTimescale, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        byte[] data = await File.ReadAllBytesAsync(segment.Path, ct).ConfigureAwait(false);
                        ContentProtection.EnsureAllowed(ContentProtection.CheckSegment(data));
                        if (samples is null)
                        {
                            samples = new FileStream(samplesPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
                            samplesSource = sources.Count;
                            sources.Add(samplesPath);
                        }

                        ts ??= new TsReader();
                        using var buffer = new MemoryStream();
                        if (TsProtection.LooksLikeTs(data))
                            ts.AddTs(data, segment.Discontinuity, samples.Position, buffer);
                        else if (PackedAudio.LooksLikePackedAudio(data))
                            ts.AddPackedAudio(data, segment.Discontinuity, samples.Position, buffer);
                        else
                            throw new StreamFormatException("a segment is in a format that can't be saved yet");
                        await samples.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), ct).ConfigureAwait(false);
                    }

                    progress?.Report(total == 0 ? 1 : (double)++done / total);
                }

                read.AddRange(order.Where(b => b.Output.Samples.Count > 0).Select(b => b.Finish()));
                if (ts is not null)
                {
                    read.AddRange(ts.Finish(samplesSource).Select(t => new ReadTrack(t.Output, t.Start,
                        t.MediaStart > 0 ? [new Mp4Edit(0, t.MediaStart)] : [], t.Output.Timescale, t.Output.Timescale)));
                }
            }
        }
        finally
        {
            if (samples is not null)
                await samples.DisposeAsync().ConfigureAwait(false);
        }

        if (movieTimescale == 0)
            movieTimescale = 1000;
        if (read.Count == 0)
            throw new StreamFormatException("it has no audio or video");

        // Tracks that start later than the earliest one wait (an empty edit) so they stay in sync.
        double earliest = read.Select(t => t.Start).Min();
        bool firstAudio = true;
        foreach (var track in read)
        {
            track.Output.Edits = Edits(track, track.Start - earliest, movieTimescale);
            if (track.Output.Handler == "soun")
            {
                track.Output.AlternateGroup = 1;
                track.Output.Enabled = firstAudio;
                firstAudio = false;
            }
        }

        return (movieTimescale, [.. read.Select(t => t.Output)], sources);
    }

    /// <summary>Reads a fragmented MP4 segment (and its init segment, the first time) into the track builders.</summary>
    private static async Task<uint> ReadFragmentAsync(
        StreamTrackKind kind,
        SavedSegment segment,
        Dictionary<string, (uint MovieTimescale, List<Mp4SourceTrack> Tracks)> inits,
        Dictionary<(StreamTrackKind, string Handler, int Ordinal), TrackBuilder> builders,
        List<TrackBuilder> order,
        List<string> sources,
        uint movieTimescale,
        CancellationToken ct)
    {
        if (!inits.TryGetValue(segment.InitPath!, out var init))
        {
            byte[] initData = await File.ReadAllBytesAsync(segment.InitPath!, ct).ConfigureAwait(false);
            ContentProtection.EnsureAllowed(ContentProtection.CheckSegment(initData));
            init = FragmentedMp4.ReadInit(initData);
            inits[segment.InitPath!] = init;
        }

        if (movieTimescale == 0)
            movieTimescale = init.MovieTimescale;

        // Tracks are matched across init segments (after an advert, say) by kind and position: the first
        // video track of one is the first video track of the next.
        var mapped = new Dictionary<uint, TrackBuilder>();
        foreach (var group in init.Tracks.Where(t => t.Handler is "vide" or "soun").GroupBy(t => t.Handler))
        {
            int ordinal = 0;
            foreach (var source in group)
            {
                var key = (kind, source.Handler, ordinal++);
                if (!builders.TryGetValue(key, out var builder))
                {
                    builder = new TrackBuilder(NewTrack(source), source);
                    builders[key] = builder;
                    order.Add(builder);
                }

                mapped[source.TrackId] = builder;
            }
        }

        byte[] data = await File.ReadAllBytesAsync(segment.Path, ct).ConfigureAwait(false);
        ContentProtection.EnsureAllowed(ContentProtection.CheckSegment(data));
        int sourceIndex = sources.Count;
        sources.Add(segment.Path);

        var byId = init.Tracks.ToDictionary(t => t.TrackId);
        foreach (var run in FragmentedMp4.ReadFragments(data, sourceIndex, byId))
        {
            if (!mapped.TryGetValue(run.TrackId, out var builder))
                continue; // Subtitles and other tracks are saved separately.
            var source = byId[run.TrackId];
            int[] entries = builder.EntriesFor(source);
            if (builder.Start is null && run.BaseDecodeTime is { } decodeTime)
                builder.Start = (double)decodeTime / source.Timescale;

            foreach (var sample in run.Samples)
            {
                int index = sample.DescriptionIndex;
                if (index < 1 || index > entries.Length)
                    throw new StreamFormatException("a sample refers to a codec description that isn't there");
                builder.Output.Samples.Add(sample with
                {
                    Duration = builder.Rescale(sample.Duration, source.Timescale),
                    CompositionOffset = (int)Mp4Writer.Rescale(sample.CompositionOffset, source.Timescale, builder.Output.Timescale),
                    DescriptionIndex = entries[index - 1],
                });
            }
        }

        return movieTimescale;
    }

    private static Mp4OutputTrack NewTrack(Mp4SourceTrack source) => new()
    {
        Handler = source.Handler,
        Timescale = source.Timescale,
        Language = source.Language,
        HandlerName = source.HandlerName,
        Matrix = source.Matrix,
        Width = source.Width,
        Height = source.Height,
    };

    /// <summary>
    /// The source's edit list (such as skipping audio priming, or the first picture's composition offset), in the
    /// output's movie timescale, with an edit of zero length (meaning "the rest", as fragmented files write it) given
    /// its real length; after an empty edit if the track starts later than the others.
    /// </summary>
    private static List<Mp4Edit> Edits(ReadTrack track, double delaySeconds, uint movieTimescale)
    {
        var output = track.Output;
        var edits = new List<Mp4Edit>();
        long delay = (long)Math.Round(delaySeconds * movieTimescale);
        if (delay > 0)
            edits.Add(new Mp4Edit(delay, -1));

        var sourceEdits = track.SourceEdits.Where(e => e.MediaTime != -1 || e.Duration > 0).ToList();
        if (sourceEdits.Count == 0)
        {
            if (delay > 0)
                edits.Add(new Mp4Edit(Mp4Writer.Rescale(output.MediaDuration, output.Timescale, movieTimescale), 0));
            return edits;
        }

        foreach (var edit in sourceEdits)
        {
            if (edit.MediaTime == -1)
            {
                edits.Add(new Mp4Edit(Mp4Writer.Rescale(edit.Duration, track.SourceMovieTimescale, movieTimescale), -1));
                continue;
            }

            long mediaTime = Mp4Writer.Rescale(edit.MediaTime, track.SourceTimescale, output.Timescale);
            long duration = edit.Duration == 0
                ? Mp4Writer.Rescale(Math.Max(0, output.MediaDuration - mediaTime), output.Timescale, movieTimescale)
                : Mp4Writer.Rescale(edit.Duration, track.SourceMovieTimescale, movieTimescale);
            edits.Add(new Mp4Edit(duration, mediaTime));
        }

        return edits;
    }
}
