using FileDownloadr.Core.Streams.Hls;
using FileDownloadr.Core.Streams.Matroska;
using FileDownloadr.Core.Streams.Mp4;
using FileDownloadr.Core.Streams.Protection;
using FileDownloadr.Core.Streams.Ts;

namespace FileDownloadr.Core.Streams;

/// <summary>
/// Joins a downloaded stream's segments into one file, remuxing only: every frame is copied as it is, never
/// re-encoded (CLAUDE.md, rule 2). Separate audio and video become one file, whose container follows the codecs: MP4
/// when they all fit it, WebM for VP8 / VP9 / AV1 with Opus / Vorbis, MKV for any other mix. Every init and media
/// segment passes the content-protection check again as it is read (rule 1, defence in depth).
/// </summary>
public static class StreamRemuxer
{
    private static readonly string[] Mp4Codecs =
        ["avc1", "avc3", "hvc1", "hev1", "dvh1", "dvhe", "dva1", "dvav", "av01", "mp4a", "ac-3", "ec-3", ".mp3"];

    /// <summary>Codecs (as playlists name them) whose description only an MP4 file can hold: Dolby Vision.</summary>
    private static readonly string[] Mp4Only = ["dvh1", "dvhe", "dva1", "dvav"];

    /// <summary>
    /// Writes the stream to <paramref name="outputPath"/> and returns the kind of file written, chosen from the codecs
    /// actually read. Fragmented MP4 (CMAF), MPEG-TS, packed audio and WebM segments are supported; anything else throws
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
    /// codecs already show that the stream can't be saved.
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
        if (!CanSave(container, codecs))
        {
            throw new StreamFormatException(
                $"its codecs ({string.Join(", ", codecs)}) need {(container == StreamContainer.WebM ? "a WebM" : "an MKV")} file, which can't hold Dolby Vision");
        }
    }

    /// <summary>
    /// Whether a stream that needs <paramref name="container"/> for its <paramref name="codecs"/> can be saved, as far
    /// as its playlist or manifest shows: everything can, except Dolby Vision outside MP4.
    /// </summary>
    public static bool CanSave(StreamContainer container, IReadOnlyList<string> codecs)
    {
        ArgumentNullException.ThrowIfNull(codecs);
        return container == StreamContainer.Mp4 || !codecs.Any(codec => Mp4Only.Contains(StreamCodecs.Family(codec)));
    }

    /// <param name="alwaysLarge">Write 64-bit offsets (MP4), or 8-byte element sizes (WebM, MKV), even for a small file (for tests).</param>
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
            var writing = progress is null ? null : new Scaled(progress, 0.5, 0.5);

            var mp4Tracks = tracks.Select(t => t.Output).OfType<Mp4OutputTrack>().ToList();
            if (mp4Tracks.Count == tracks.Count && mp4Tracks.SelectMany(t => t.SampleEntries).All(e => Mp4Codecs.Contains(Mp4Writer.EntryType(e))))
            {
                await Mp4Writer.WriteAsync(outputPath, movieTimescale, mp4Tracks, sources, writing, cancellationToken, alwaysLarge).ConfigureAwait(false);
                return StreamContainer.Mp4;
            }

            // A track from WebM never goes in an MP4 (its description would need converting): WebM, or else MKV.
            var matroska = tracks.Select(t => t.Matroska ?? MatroskaCodecs.FromMp4Track(t.Output!, movieTimescale)).ToList();
            bool webm = matroska.All(t => !t.MatroskaOnly && MatroskaCodecs.IsWebM(t.Family));
            await MatroskaWriter.WriteAsync(outputPath, webm, matroska, sources, writing, cancellationToken, alwaysLarge).ConfigureAwait(false);
            return webm ? StreamContainer.WebM : StreamContainer.Mkv;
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

    /// <summary>
    /// When the stream's first pieces start on its own timeline (as MPEG-TS timestamps or fragment decode times give
    /// it): what becomes time zero in the remuxed file, and what players take as zero in the stream's own format. Read
    /// from each track's first piece only; null when that can't be told. Subtitles are timed from it.
    /// </summary>
    internal static async Task<TimeSpan?> StartAsync(SavedStream download, string samplesPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(download);
        var firsts = download with
        {
            Tracks = [.. download.Tracks.Where(t => t.Segments.Count > 0).Select(t => t with { Segments = [t.Segments[0]] })],
        };
        if (firsts.Tracks.Count == 0)
            return null;
        try
        {
            var (_, tracks, _) = await ReadAsync(firsts, samplesPath, null, cancellationToken).ConfigureAwait(false);
            return TimeSpan.FromSeconds(tracks.Min(t => t.Start));
        }
        catch (Exception ex) when (ex is StreamFormatException or ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
        {
            return null;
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

    /// <summary>A track read and ready to write: where it starts on the stream's timeline (seconds) and, from MP4, the
    /// edit list it came with (media times in <paramref name="SourceTimescale"/>, durations in
    /// <paramref name="SourceMovieTimescale"/>). Read from WebM, it is <paramref name="Matroska"/> instead.</summary>
    private sealed record ReadTrack(
        Mp4OutputTrack? Output, double Start, IReadOnlyList<Mp4Edit> SourceEdits, uint SourceMovieTimescale, uint SourceTimescale)
    {
        public MatroskaTrack? Matroska { get; init; }
    }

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

    private static async Task<(uint MovieTimescale, List<ReadTrack> Tracks, List<string> Sources)> ReadAsync(
        SavedStream download, string samplesPath, IProgress<double>? progress, CancellationToken ct)
    {
        var inits = new Dictionary<string, (uint MovieTimescale, List<Mp4SourceTrack> Tracks)>(StringComparer.Ordinal);
        var webmInits = new Dictionary<string, WebMHeader>(StringComparer.Ordinal);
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
                WebMInput? webm = null;
                string? format = null;
                foreach (var segment in saved.Segments)
                {
                    WebMHeader? webmInit = null;
                    if (segment.InitPath is { } initPath)
                        webmInit = await LoadInitAsync(initPath, inits, webmInits, ct).ConfigureAwait(false);

                    if (segment.InitPath is not null && webmInit is null)
                    {
                        SameFormat(ref format, "fragmented MP4");
                        movieTimescale = await ReadFragmentAsync(saved.Kind, segment, inits, builders, order, sources, movieTimescale, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        byte[] data = await File.ReadAllBytesAsync(segment.Path, ct).ConfigureAwait(false);
                        ContentProtection.EnsureAllowed(ContentProtection.CheckSegment(data));
                        if (webmInit is not null || WebMReader.IsWebM(data))
                        {
                            SameFormat(ref format, "WebM");
                            webm ??= new WebMInput();
                            webm.Add(webmInit, data, sources.Count, segment.Discontinuity);
                            sources.Add(segment.Path);
                        }
                        else
                        {
                            SameFormat(ref format, "MPEG-TS");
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
                    }

                    progress?.Report(total == 0 ? 1 : (double)++done / total);
                }

                read.AddRange(order.Where(b => b.Output.Samples.Count > 0).Select(b => b.Finish()));
                if (ts is not null)
                {
                    read.AddRange(ts.Finish(samplesSource).Select(t => new ReadTrack(t.Output, t.Start,
                        t.MediaStart > 0 ? [new Mp4Edit(0, t.MediaStart)] : [], t.Output.Timescale, t.Output.Timescale)));
                }

                if (webm is not null)
                    read.AddRange(webm.Finish().Select(t => new ReadTrack(null, t.Start / 1e9, [], 0, 0) { Matroska = t.Track }));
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
            if (track.Matroska is { } matroska)
            {
                matroska.Delay = -(long)Math.Round(earliest * 1e9);
                continue;
            }

            var output = track.Output!;
            output.Edits = Edits(track, track.Start - earliest, movieTimescale);
            if (output.Handler == "soun")
            {
                output.AlternateGroup = 1;
                output.Enabled = firstAudio;
                firstAudio = false;
            }
        }

        return (movieTimescale, read, sources);
    }

    private static void SameFormat(ref string? format, string next)
    {
        if (format is not null && format != next)
            throw new StreamFormatException($"a track mixes {format} and {next} segments");
        format = next;
    }

    /// <summary>
    /// Reads an init segment the first time it is needed, checking it for protection first: fragmented MP4 (kept in
    /// <paramref name="inits"/>, returning null) or WebM (returned, and kept in <paramref name="webmInits"/>).
    /// </summary>
    private static async Task<WebMHeader?> LoadInitAsync(
        string path,
        Dictionary<string, (uint MovieTimescale, List<Mp4SourceTrack> Tracks)> inits,
        Dictionary<string, WebMHeader> webmInits,
        CancellationToken ct)
    {
        if (webmInits.TryGetValue(path, out var known))
            return known;
        if (inits.ContainsKey(path))
            return null;

        byte[] data = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        ContentProtection.EnsureAllowed(ContentProtection.CheckSegment(data));
        if (!WebMReader.IsWebM(data))
        {
            inits[path] = FragmentedMp4.ReadInit(data);
            return null;
        }

        var header = WebMReader.Read(data, 1_000_000).Header ?? throw new StreamFormatException("a WebM init segment has no track descriptions");
        webmInits[path] = header;
        return header;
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
        var output = track.Output!;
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
