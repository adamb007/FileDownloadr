using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Streams.Hls;
using FileDownloadr.Core.Streams.Mp4;
using FileDownloadr.Core.Streams.Subtitles;

namespace FileDownloadr.Core.Streams.Dash;

/// <summary>What to download from a DASH link: decided once (by <see cref="DashDownloader.PlanAsync"/>), then kept so
/// a resumed download fetches the same quality.</summary>
public sealed record DashStreamPlan
{
    /// <summary>The manifest's link.</summary>
    public required Uri Manifest { get; init; }

    /// <summary>The chosen quality: the video, or the audio of an audio-only stream.</summary>
    public required DashRepresentationKey Main { get; init; }

    /// <summary>The separate audio that goes with the video, if there is one.</summary>
    public DashRepresentationKey? Audio { get; init; }

    /// <summary>The chosen quality as it was (or would have been) offered.</summary>
    public StreamQuality? Quality { get; init; }

    /// <summary>The codecs the manifest gives for the chosen video and audio.</summary>
    public IReadOnlyList<string> Codecs { get; init; } = [];

    /// <summary>The file to save as, from the codecs.</summary>
    public StreamContainer Container { get; init; }

    /// <summary>The manifest is live (dynamic) when planned.</summary>
    public bool IsLive { get; init; }

    /// <summary>
    /// The extension the stream has when it is saved in its own format (see <see cref="StreamJoiner"/>): <c>.webm</c>
    /// for WebM, <c>.m4a</c> for audio alone, otherwise <c>.mp4</c>. Only a guess: the pieces decide in the end.
    /// </summary>
    public string OriginalExtension { get; init; } = ".mp4";

    /// <summary>Subtitle tracks (text adaptation sets) to save alongside.</summary>
    public IReadOnlyList<StreamSubtitleTrack> Subtitles { get; init; } = [];
}

/// <summary>
/// Downloads a DASH stream's pieces into a folder, ready for remuxing: several at once, each retried on its own and
/// passed through the content-protection check before it is saved. Every manifest is checked as it is read (CLAUDE.md,
/// rule 1). Pieces already saved are kept, so running it again resumes. Live streams are recorded until they end or
/// recording is stopped. Shares the engine's connection pool, retry options and overall speed limit.
/// </summary>
public sealed class DashDownloader
{
    /// <summary>A live manifest that gains nothing in this many reloads in a row is taken to have ended.</summary>
    internal const int UnchangedReloadsToEnd = HlsDownloader.UnchangedReloadsToEnd;

    /// <summary>A new live recording starts this many pieces back from the newest.</summary>
    internal const int LiveEdgePieces = 3;

    /// <summary>A live piece is asked for only this long after it should exist, allowing for clocks a little apart.</summary>
    internal static readonly TimeSpan LiveMargin = TimeSpan.FromSeconds(1);

    private const int MaxIndexDepth = 4;

    private readonly StreamFetcher _fetcher;

    /// <param name="headers">Extra request headers (cookies, referrer) for every manifest and piece.</param>
    /// <param name="connections">Pieces downloaded at once, across all tracks.</param>
    /// <param name="downloadLimiter">This download's own speed limit, if it has one.</param>
    public DashDownloader(
        DownloadEngine engine,
        IReadOnlyDictionary<string, string>? headers = null,
        int connections = DownloadRequest.DefaultConnections,
        SpeedLimiter? downloadLimiter = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _fetcher = new StreamFetcher(engine, headers, connections, downloadLimiter);
    }

    /// <summary>How long to wait between reloads of a live manifest; by default its update period or a piece's length (tests shorten it).</summary>
    internal TimeSpan? ReloadInterval { get; init; }

    /// <summary>The clock live pieces are worked out by (tests use their own).</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// Reads the manifest and decides what to download, asking <paramref name="choose"/> which quality when there is
    /// more than one (it is given them best first). Without <paramref name="choose"/>, the best quality no taller than
    /// <paramref name="maxHeight"/> is planned.
    /// </summary>
    /// <param name="language">The audio language to prefer (such as "en"); by default, the user's.</param>
    public async Task<DashStreamPlan> PlanAsync(
        Uri url,
        Func<IReadOnlyList<StreamQuality>, CancellationToken, Task<StreamQuality>>? choose = null,
        string? language = null,
        int? maxHeight = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        var manifest = await FetchManifestAsync(url, cancellationToken).ConfigureAwait(false);
        var selection = await SelectAsync(manifest, choose, language, maxHeight, cancellationToken).ConfigureAwait(false);
        return new DashStreamPlan
        {
            Manifest = url,
            Main = DashRepresentationKey.For(selection.Period, selection.MainSet, selection.Main),
            Audio = selection.Audio is { } audio ? DashRepresentationKey.For(selection.Period, selection.AudioSet!, audio) : null,
            Quality = QualityOf(selection),
            Codecs = selection.Codecs,
            Container = selection.Container,
            IsLive = manifest.IsDynamic,
            OriginalExtension = selection.Main.MimeType?.Contains("webm", StringComparison.OrdinalIgnoreCase) == true ? ".webm"
                : selection.Main.HasVideo ? ".mp4" : ".m4a",
            Subtitles = DashSelector.SubtitlesOf(selection.Period),
        };
    }

    private static async Task<DashSelection> SelectAsync(
        DashManifest manifest,
        Func<IReadOnlyList<StreamQuality>, CancellationToken, Task<StreamQuality>>? choose,
        string? language,
        int? maxHeight,
        CancellationToken ct)
    {
        var period = DashSelector.PeriodOf(manifest);
        var ranked = DashSelector.Rank(period, language);
        if (choose is null || ranked.Count == 1)
            return DashSelector.Choose(manifest, language, maxHeight);

        // Every quality is offered; one whose codecs can't be saved is refused once chosen (StreamRemuxer.EnsureCanSave).
        var selections = ranked.Select(r => DashSelector.Select(period, r.Set, r.Representation, language)).ToList();
        var offered = selections.Select(QualityOf).ToList();
        var chosen = await choose(offered, ct).ConfigureAwait(false);
        int index = offered.FindIndex(quality => ReferenceEquals(quality, chosen));
        if (index < 0)
            throw new ArgumentException("The quality chosen isn't one of those offered.", nameof(choose));
        return selections[index];
    }

    /// <summary>A quality as the user is asked to choose it: the picture, and the bit rate of everything saved.</summary>
    internal static StreamQuality QualityOf(DashSelection selection) => new()
    {
        Width = selection.Main.Width,
        Height = selection.Main.Height,
        FrameRate = selection.Main.FrameRate,
        Bandwidth = selection.Main.Bandwidth + (selection.Audio?.Bandwidth ?? 0),
        Codecs = selection.Codecs,
    };

    /// <summary>
    /// Downloads the plan's tracks into <paramref name="folder"/> (<c>main</c>, and <c>audio</c> when separate).
    /// Cancelling <paramref name="cancellationToken"/> pauses (saved pieces are kept); cancelling
    /// <paramref name="stopRecording"/> ends a live recording with what has been saved so far.
    /// </summary>
    public async Task<SavedStream> DownloadAsync(
        DashStreamPlan plan,
        string folder,
        IProgress<StreamFetchProgress>? progress = null,
        CancellationToken stopRecording = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var ct = cancellationToken;
        _fetcher.Reset();

        var tracks = new List<Track> { new(StreamTrackKind.Main, plan.Main, Path.Combine(folder, "main")) };
        if (plan.Audio is { } audio)
            tracks.Add(new Track(StreamTrackKind.Audio, audio, Path.Combine(folder, "audio")));
        foreach (var (subtitle, index) in plan.Subtitles.Select((s, i) => (s, i)))
        {
            if (subtitle.Representation is { } key)
                tracks.Add(new Track(StreamTrackKind.Main, key, Path.Combine(folder, $"subtitles-{index}")) { Subtitle = subtitle });
        }

        foreach (var track in tracks)
        {
            Directory.CreateDirectory(track.Folder);
            // Pieces listed by an earlier run carry on from where it stopped, even once a live manifest no longer lists them.
            track.Saved.AddRange(await SavedSegmentList.ReadAsync(track.Folder, ct).ConfigureAwait(false));
            _fetcher.AddKnown(track.Saved.Count, done: track.Saved.Count);
        }

        var manifestUri = plan.Manifest;
        bool wasLive = false;
        int unchanged = 0;
        TimeSpan? clockOffset = null;
        TimeSpan? liveStart = null;

        while (true)
        {
            var manifest = await FetchManifestAsync(manifestUri, ct).ConfigureAwait(false);
            manifestUri = manifest.Location ?? manifestUri;
            wasLive |= manifest.IsDynamic;
            if (manifest.IsDynamic)
                clockOffset ??= await ClockOffsetAsync(manifest, ct).ConfigureAwait(false);
            var now = Clock.GetUtcNow() + (clockOffset ?? TimeSpan.Zero) - LiveMargin;

            foreach (var track in tracks.Where(t => !t.Dropped))
            {
                await track.TryAsync(async () =>
                {
                    var listed = await ListAsync(manifest, track, now, ct).ConfigureAwait(false);
                    track.Fresh = [.. listed.Where(p => track.LastKey is not { } last || p.Segment.Key > last)];
                }, ct).ConfigureAwait(false);
            }

            // A new live recording starts near the live edge (every track from the same time), not as far back as the
            // manifest goes.
            if (manifest.IsDynamic && tracks.All(t => t.Saved.Count == 0))
            {
                var main = tracks[0].Fresh;
                liveStart ??= main.Count > LiveEdgePieces ? main[^LiveEdgePieces].Segment.Start : null;
                if (liveStart is { } start)
                {
                    foreach (var track in tracks)
                        track.Fresh = [.. track.Fresh.Where(p => p.Segment.End > start)];
                }
            }

            // Init segments first (checked as they're saved), then the media pieces, several at once across the tracks.
            foreach (var track in tracks.Where(t => !t.Dropped))
            {
                await track.TryAsync(async () =>
                {
                    foreach (var init in track.Fresh.Select(p => p.Init).OfType<DashInit>().Distinct())
                        await SaveInitAsync(init, track.Folder, ct).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
            }

            var work = tracks.Where(t => !t.Dropped).SelectMany(t => t.Fresh.Select(p => (Track: t, Piece: p))).ToList();
            _fetcher.AddKnown(work.Count);
            bool live = wasLive;
            await Parallel.ForEachAsync(
                work,
                new ParallelOptions { MaxDegreeOfParallelism = _fetcher.Connections, CancellationToken = ct },
                async (item, token) =>
                {
                    string path = StreamFetcher.SegmentPath(item.Track.Folder, item.Piece.Segment.Key);
                    if (!File.Exists(path) && !item.Track.Dropped)
                    {
                        await item.Track.TryAsync(
                            () => _fetcher.WithConnectionAsync(() => SavePieceAsync(item.Piece.Segment, path, token), token), token).ConfigureAwait(false);
                    }

                    progress?.Report(_fetcher.PieceDone(live));
                }).ConfigureAwait(false);

            foreach (var track in tracks.Where(t => !t.Dropped))
                await track.ListFreshAsync(ct).ConfigureAwait(false);
            unchanged = work.Count == 0 ? unchanged + 1 : 0;

            if (!manifest.IsDynamic || stopRecording.IsCancellationRequested || unchanged >= UnchangedReloadsToEnd || HasEnded(manifest, tracks))
            {
                return new SavedStream([.. tracks.Where(t => t.Subtitle is null).Select(t => new SavedTrack(t.Kind, t.Saved))], _fetcher.BytesDownloaded, wasLive)
                {
                    Subtitles = [.. tracks.Where(t => t.Subtitle is not null && !t.Dropped).Select(t => new SavedSubtitles(t.Subtitle!, t.Saved))],
                };
            }

            // Live: reload after the update period, or a piece's length, whichever is sooner.
            var pieceLength = tracks[0].Saved.Count > 0 ? tracks[0].Saved[^1].Duration : TimeSpan.FromSeconds(2);
            var wait = ReloadInterval ?? Clamp(
                manifest.MinimumUpdatePeriod is { } update && update > TimeSpan.Zero && update < pieceLength ? update : pieceLength,
                TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30));
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, stopRecording);
            try
            {
                await Task.Delay(wait, waiting.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Recording stopped: reload once more to pick up what is already there, then finish.
            }
        }
    }

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) => value < min ? min : value > max ? max : value;

    /// <summary>
    /// A live stream whose end is known has ended once every track has reached it. Only the presentation's own
    /// duration says so: a live period's duration doesn't, as another period may follow.
    /// </summary>
    private static bool HasEnded(DashManifest manifest, List<Track> tracks) =>
        manifest.MediaPresentationDuration is { } end
        && tracks.Where(t => t.Subtitle is null).All(t => t.Saved.Count > 0 && t.LastEnd is { } last && last >= end - t.Saved[^1].Duration / 2);

    /// <summary>A track's pieces, in order, across every period that has its representation (or the closest).</summary>
    private async Task<List<Piece>> ListAsync(DashManifest manifest, Track track, DateTimeOffset now, CancellationToken ct)
    {
        var pieces = new List<Piece>();
        foreach (var period in manifest.Periods)
        {
            if (track.Key.FindIn(period) is not { } representation)
                continue;

            DashInit? init;
            IReadOnlyList<DashSegment> segments;
            if (representation.Segments is DashBaseAddressing file)
            {
                (init, segments) = await IndexAsync(period, file, track, ct).ConfigureAwait(false);
            }
            else
            {
                init = representation.Segments switch
                {
                    DashTemplateAddressing template => template.Init,
                    DashListAddressing list => list.Init,
                    _ => null,
                };
                segments = DashSegments.List(manifest, period, representation, now);
            }

            string periodId = period.Id ?? period.Start.Ticks.ToString(CultureInfo.InvariantCulture);
            foreach (var segment in segments)
            {
                // Keys must keep growing across periods; anything overlapping the period before is left out.
                if (pieces.Count == 0 || segment.Key > pieces[^1].Segment.Key)
                    pieces.Add(new Piece(periodId, init, segment, representation.Segments is DashBaseAddressing { IndexRange: null, Init: null }));
            }
        }

        return pieces;
    }

    /// <summary>
    /// A SegmentBase representation's init and pieces: its index (an MP4 sidx, or WebM Cues) is fetched and read to
    /// find each piece's bytes. Read once per run.
    /// </summary>
    private async Task<(DashInit? Init, IReadOnlyList<DashSegment> Segments)> IndexAsync(
        DashPeriod period, DashBaseAddressing file, Track track, CancellationToken ct)
    {
        var cacheKey = (file, period.Start);
        if (track.Indexes.TryGetValue(cacheKey, out var known))
            return known;

        (DashInit? Init, IReadOnlyList<DashSegment> Segments) result;
        if (file.IndexRange is not { } indexRange)
        {
            // No index: the whole file is one piece (refused by the fetcher if it is too big to hold), its own init
            // segment unless the manifest gives one.
            var whole = new DashSegment(DashSegments.Key(period, file.PresentationTimeOffset, file.PresentationTimeOffset, file.Timescale),
                file.Uri, null, period.Start, period.Duration ?? TimeSpan.Zero);
            result = (file.Init, [whole]);
        }
        else
        {
            var init = file.Init ?? new DashInit(file.Uri, new StreamByteRange(0, indexRange.Offset));
            if (init.Range is { Length: <= 0 })
                throw new DashManifestException("The stream's manifest couldn't be read: a file's init segment is empty.");
            string initPath = await SaveInitAsync(init, track.Folder, ct).ConfigureAwait(false);
            byte[] initData = await File.ReadAllBytesAsync(initPath, ct).ConfigureAwait(false);
            byte[] index = (await _fetcher.FetchAsync(file.Uri, indexRange, ct).ConfigureAwait(false)).Body;

            var segments = WebMIndex.IsWebM(initData)
                ? WebMPieces(period, file, initData, index, indexRange)
                : await Mp4PiecesAsync(period, file, index, indexRange.Offset, 0, ct).ConfigureAwait(false);
            result = (init, segments);
        }

        track.Indexes[cacheKey] = result;
        return result;
    }

    /// <summary>The subsegments an MP4 segment index lists (following an index of indexes).</summary>
    private async Task<List<DashSegment>> Mp4PiecesAsync(DashPeriod period, DashBaseAddressing file, byte[] index, long offset, int depth, CancellationToken ct)
    {
        var (timescale, references) = SegmentIndex.Read(index, offset);
        var pieces = new List<DashSegment>();
        foreach (var reference in references)
        {
            if (reference.IsIndex)
            {
                if (depth >= MaxIndexDepth)
                    throw new StreamFormatException("the stream's index is nested too deeply");
                // The reference covers the index and everything it lists: fetch just the index box.
                var start = new StreamByteRange(reference.Offset, Math.Min(reference.Size, 16));
                byte[] header = (await _fetcher.FetchAsync(file.Uri, start, ct).ConfigureAwait(false)).Body;
                long boxSize = header.Length >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(header) : 0;
                if (boxSize == 1 && header.Length >= 16)
                    boxSize = (long)Math.Min(BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8)), long.MaxValue);
                if (boxSize < 8 || boxSize > reference.Size || boxSize > StreamFetcher.MaxSegmentBytes)
                    throw new StreamFormatException("the stream's index (sidx) is damaged");
                byte[] inner = (await _fetcher.FetchAsync(file.Uri, new StreamByteRange(reference.Offset, boxSize), ct).ConfigureAwait(false)).Body;
                pieces.AddRange(await Mp4PiecesAsync(period, file, inner, reference.Offset, depth + 1, ct).ConfigureAwait(false));
                continue;
            }

            if (reference.Size > StreamFetcher.MaxSegmentBytes)
                throw new DownloadException("A part of the stream is too large to download.");
            ulong offsetInIndexScale = (ulong)((Int128)file.PresentationTimeOffset * timescale / file.Timescale);
            pieces.Add(IndexedPiece(DashSegments.Key(period, reference.Time, offsetInIndexScale, timescale), file.Uri,
                new StreamByteRange(reference.Offset, reference.Size), DashSegments.Ticks(reference.Duration, timescale)));
        }

        return pieces;
    }

    /// <summary>The pieces of a WebM file: whole clusters, from one cue point to the next.</summary>
    private static List<DashSegment> WebMPieces(DashPeriod period, DashBaseAddressing file, byte[] initData, byte[] index, StreamByteRange indexRange)
    {
        var info = WebMIndex.ReadInit(initData);
        var cues = WebMIndex.ReadCues(index);
        const ulong NanosecondsPerTick = 100;
        ulong Ticks(double timecodes) => (ulong)Math.Max(0, timecodes * info.TimecodeScale / NanosecondsPerTick);
        ulong offsetTicks = (ulong)((Int128)file.PresentationTimeOffset * TimeSpan.TicksPerSecond / file.Timescale);

        long? fileEnd = info.SegmentSize is { } size ? info.SegmentStart + size : null;
        var pieces = new List<DashSegment>();
        for (int i = 0; i < cues.Count; i++)
        {
            long start = info.SegmentStart + cues[i].Position;
            long? end = i + 1 < cues.Count ? info.SegmentStart + cues[i + 1].Position
                : indexRange.Offset > start ? Math.Min(indexRange.Offset, fileEnd ?? long.MaxValue)
                : fileEnd;
            if (end is not { } stop || stop <= start)
                throw new StreamFormatException("there's no telling where the stream's last WebM cluster ends");
            if (stop - start > StreamFetcher.MaxSegmentBytes)
                throw new DownloadException("A part of the stream is too large to download.");

            ulong time = (ulong)((Int128)cues[i].Time * info.TimecodeScale / NanosecondsPerTick);
            ulong next = i + 1 < cues.Count
                ? (ulong)((Int128)cues[i + 1].Time * info.TimecodeScale / NanosecondsPerTick)
                : Math.Max(time, info.Duration is { } duration ? Ticks(duration) : 0);
            pieces.Add(IndexedPiece(DashSegments.Key(period, time, offsetTicks, (ulong)TimeSpan.TicksPerSecond), file.Uri,
                new StreamByteRange(start, stop - start), TimeSpan.FromTicks((long)(next - time))));
        }

        return pieces;
    }

    private static DashSegment IndexedPiece(long key, Uri uri, StreamByteRange range, TimeSpan duration) =>
        new(key, uri, range, TimeSpan.FromTicks(key), duration);

    /// <summary>Saves an init segment once (checked first), named after where it comes from; returns where.</summary>
    private async Task<string> SaveInitAsync(DashInit init, string folder, CancellationToken ct)
    {
        string path = StreamFetcher.InitPath(folder, init.Uri, init.Range);
        if (File.Exists(path))
            return path;
        var data = (await _fetcher.FetchAsync(init.Uri, init.Range, ct).ConfigureAwait(false)).Body;
        await StreamFetcher.SaveCheckedAsync(data, path, ct).ConfigureAwait(false);
        return path;
    }

    private async Task SavePieceAsync(DashSegment segment, string path, CancellationToken ct)
    {
        var data = (await _fetcher.FetchAsync(segment.Uri, segment.Range, ct).ConfigureAwait(false)).Body;
        await StreamFetcher.SaveCheckedAsync(data, path, ct).ConfigureAwait(false);
    }

    /// <summary>Fetches and reads a manifest (checked first), resolving its links against where it really came from.</summary>
    private async Task<DashManifest> FetchManifestAsync(Uri uri, CancellationToken ct)
    {
        var (body, finalUri) = await _fetcher.FetchAsync(uri, null, ct).ConfigureAwait(false);
        return DashManifest.Parse(Encoding.UTF8.GetString(body), finalUri);
    }

    /// <summary>
    /// How far this computer's clock is from the stream's, from the manifest's UTCTiming (a time given in it, or one
    /// fetched from a time server); none when it gives no way to tell, or the time can't be had quickly.
    /// </summary>
    private async Task<TimeSpan> ClockOffsetAsync(DashManifest manifest, CancellationToken ct)
    {
        foreach (var timing in manifest.UtcTimings)
        {
            string scheme = timing.Scheme.Trim().ToLowerInvariant();
            try
            {
                string? text = null;
                if (scheme is "urn:mpeg:dash:utc:direct:2014" or "urn:mpeg:dash:utc:direct:2012")
                {
                    text = timing.Value;
                }
                else if (scheme.StartsWith("urn:mpeg:dash:utc:http-xsdate:", StringComparison.Ordinal)
                    || scheme.StartsWith("urn:mpeg:dash:utc:http-iso:", StringComparison.Ordinal))
                {
                    string link = timing.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                    if (!Uri.TryCreate(manifest.Uri, link, out var uri) || uri.Scheme is not ("http" or "https"))
                        continue;
                    using var quick = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    quick.CancelAfter(TimeSpan.FromSeconds(5));
                    text = Encoding.UTF8.GetString((await _fetcher.FetchAsync(uri, null, quick.Token).ConfigureAwait(false)).Body);
                }

                if (text is not null && DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var server))
                    return server - Clock.GetUtcNow();
            }
            catch (Exception ex) when (ex is DownloadException or HttpRequestException or IOException
                || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                // Try the next one; failing that, this computer's clock is used.
            }
        }

        return TimeSpan.Zero;
    }

    /// <summary>A piece of a track, with the period it is in and the init segment it needs.</summary>
    private sealed record Piece(string Period, DashInit? Init, DashSegment Segment, bool SelfInitialised = false);

    /// <summary>One track being downloaded: what has been saved and listed, and what this round found new.</summary>
    private sealed class Track(StreamTrackKind kind, DashRepresentationKey key, string folder)
    {
        public StreamTrackKind Kind { get; } = kind;

        public DashRepresentationKey Key { get; } = key;

        /// <summary>Set for a subtitle track, which is left out (<see cref="Dropped"/>) if it can't be had, rather than failing the download.</summary>
        public StreamSubtitleTrack? Subtitle { get; init; }

        public bool Dropped { get; private set; }

        /// <summary>Does <paramref name="work"/> for this track; for a subtitle track, a failure that isn't protection
        /// or stopping drops the track instead of failing the download.</summary>
        public async Task TryAsync(Func<Task> work, CancellationToken ct)
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception ex) when (Subtitle is not null && StreamFetcher.IsSkippable(ex, ct))
            {
                Dropped = true;
                Fresh = [];
            }
        }

        public string Folder { get; } = folder;

        public List<SavedSegment> Saved { get; } = [];

        public List<Piece> Fresh { get; set; } = [];

        public Dictionary<(DashBaseAddressing, TimeSpan), (DashInit?, IReadOnlyList<DashSegment>)> Indexes { get; } = [];

        private string? _lastPeriod;

        public long? LastKey => Saved.Count > 0 ? Saved[^1].SequenceNumber : null;

        /// <summary>Where the last piece saved ends, on the manifest's timeline.</summary>
        public TimeSpan? LastEnd => Saved.Count > 0 ? TimeSpan.FromTicks(Saved[^1].SequenceNumber) + Saved[^1].Duration : null;

        /// <summary>
        /// Lists this round's new pieces (all saved by now) for joining. A new period, a new init segment, or pieces
        /// missed in between (a live window that moved on) mean what follows doesn't carry straight on.
        /// </summary>
        public async Task ListFreshAsync(CancellationToken ct)
        {
            int listed = Saved.Count;
            foreach (var piece in Fresh)
            {
                string? initPath = piece.Init is { } init ? StreamFetcher.InitPath(Folder, init.Uri, init.Range) : null;
                string path = StreamFetcher.SegmentPath(Folder, piece.Segment.Key);
                if (piece.SelfInitialised)
                    initPath = path; // A whole file: its own init segment.

                bool discontinuity = false;
                if (Saved.Count > 0)
                {
                    var previous = Saved[^1];
                    bool gap = LastEnd is { } end && piece.Segment.Start - end > piece.Segment.Duration / 2;
                    discontinuity = gap || previous.InitPath != initPath || (_lastPeriod is not null && _lastPeriod != piece.Period);
                }

                Saved.Add(new SavedSegment(piece.Segment.Key, path, initPath, piece.Segment.Duration, discontinuity));
                _lastPeriod = piece.Period;
            }

            await SavedSegmentList.AppendAsync(Folder, Saved.Skip(listed), ct).ConfigureAwait(false);
        }
    }
}
