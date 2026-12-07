using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Streams.Subtitles;

namespace FileDownloadr.Core.Streams.Hls;

/// <summary>
/// Downloads an HLS stream's segments into a folder, ready for remuxing: several at once, each retried on its own,
/// decrypted (AES-128) and passed through the content-protection check before it is saved. Every playlist is checked
/// as it is read (CLAUDE.md, rule 1). Segments already in the folder are kept, so running it again resumes. Live
/// streams are recorded until they end or recording is stopped. Shares the engine's connection pool, retry options
/// and overall speed limit.
/// </summary>
public sealed class HlsDownloader
{
    /// <summary>Segments are held in memory to decrypt and check them, so anything bigger is refused.</summary>
    public const int MaxSegmentBytes = StreamFetcher.MaxSegmentBytes;

    /// <summary>A live playlist that gains nothing in this many reloads in a row is taken to have ended.</summary>
    internal const int UnchangedReloadsToEnd = 6;

    private readonly StreamFetcher _fetcher;
    private readonly ConcurrentDictionary<Uri, Lazy<Task<byte[]>>> _keys = new();

    /// <param name="headers">Extra request headers (cookies, referrer) for every playlist, key and segment.</param>
    /// <param name="connections">Segments downloaded at once, across all tracks.</param>
    /// <param name="downloadLimiter">This download's own speed limit, if it has one.</param>
    public HlsDownloader(
        DownloadEngine engine,
        IReadOnlyDictionary<string, string>? headers = null,
        int connections = DownloadRequest.DefaultConnections,
        SpeedLimiter? downloadLimiter = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _fetcher = new StreamFetcher(engine, headers, connections, downloadLimiter);
    }

    /// <summary>How long to wait between reloads of a live playlist; by default its target duration (tests shorten it).</summary>
    internal TimeSpan? ReloadInterval { get; init; }

    /// <summary>
    /// Reads the link and decides what to download: for a master playlist, the best quality (or the audio language
    /// asked for); a media playlist is downloaded as it is.
    /// </summary>
    /// <param name="maxHeight">The tallest picture wanted, such as 720 (see <see cref="HlsVariantSelector.Choose"/>).</param>
    public Task<HlsStreamPlan> PlanAsync(
        Uri url, string? language = null, int? maxHeight = null, CancellationToken cancellationToken = default) =>
        PlanAsync(url, null, language, maxHeight, cancellationToken);

    /// <summary>
    /// Reads the link and decides what to download, asking <paramref name="choose"/> which quality when a master
    /// playlist offers more than one that can be saved (it is given them best first, and only those).
    /// </summary>
    public async Task<HlsStreamPlan> PlanAsync(
        Uri url,
        Func<IReadOnlyList<StreamQuality>, CancellationToken, Task<StreamQuality>>? choose,
        string? language = null,
        int? maxHeight = null,
        CancellationToken cancellationToken = default)
    {
        switch (await FetchPlaylistAsync(url, cancellationToken).ConfigureAwait(false))
        {
            case HlsMasterPlaylist master:
                var selection = await SelectAsync(master, choose, language, maxHeight, cancellationToken).ConfigureAwait(false);
                return new HlsStreamPlan
                {
                    Playlist = selection.Variant.Uri,
                    AudioPlaylist = selection.Audio?.Uri,
                    Subtitles = [.. selection.Subtitles.Select(SubtitleTrack)],
                    Variant = selection.Variant,
                    Container = selection.Container,
                };
            case var media:
                return new HlsStreamPlan { Playlist = media.Uri, Container = StreamContainer.Mp4 };
        }
    }

    /// <summary>
    /// The quality to download. Only qualities that can be saved are offered (as MP4, WebM or MKV, as their codecs need);
    /// when there are none, the best is planned anyway, so <see cref="StreamRemuxer.EnsureCanSave(HlsStreamPlan)"/> can say why.
    /// </summary>
    private static async Task<HlsSelection> SelectAsync(
        HlsMasterPlaylist master,
        Func<IReadOnlyList<StreamQuality>, CancellationToken, Task<StreamQuality>>? choose,
        string? language,
        int? maxHeight,
        CancellationToken ct)
    {
        var saveable = HlsVariantSelector.Rank(master).Where(v => StreamRemuxer.CanSave(StreamCodecs.ContainerFor(v.Codecs), v.Codecs)).ToList();
        if (saveable.Count == 0)
            return HlsVariantSelector.Choose(master, language, maxHeight);
        if (choose is null || saveable.Count == 1)
            return HlsVariantSelector.Choose(master with { Variants = saveable }, language, maxHeight);

        var offered = saveable.Select(QualityOf).ToList();
        var chosen = await choose(offered, ct).ConfigureAwait(false);
        int index = offered.FindIndex(quality => ReferenceEquals(quality, chosen));
        if (index < 0)
            throw new ArgumentException("The quality chosen isn't one of those offered.", nameof(choose));
        return HlsVariantSelector.Select(master, saveable[index], language);
    }

    /// <summary>A subtitle rendition as it is kept in the plan.</summary>
    private static StreamSubtitleTrack SubtitleTrack(HlsRendition rendition) => new()
    {
        Language = rendition.Language,
        Name = rendition.Name,
        IsForced = rendition.IsForced,
        IsForHearingImpaired = rendition.Characteristics?.Contains("public.accessibility.describes-music-and-sound", StringComparison.Ordinal) == true,
        Playlist = rendition.Uri,
    };

    /// <summary>A variant as the user is asked to choose it.</summary>
    internal static StreamQuality QualityOf(HlsVariant variant) => new()
    {
        Width = variant.Width,
        Height = variant.Height,
        FrameRate = variant.FrameRate,
        Bandwidth = variant.Bandwidth,
        AverageBandwidth = variant.AverageBandwidth,
        Codecs = variant.Codecs,
    };

    /// <summary>
    /// The extension the stream will have when it is saved in its own format (see <see cref="StreamJoiner"/>), from
    /// the chosen playlist's first segment: <c>.mp4</c> (<c>.m4a</c> without video) for fragmented MP4, otherwise
    /// <c>.aac</c>, <c>.mp3</c>, <c>.ac3</c> or <c>.eac3</c> for packed audio by its link, and <c>.ts</c> for the rest.
    /// Only a guess: the pieces themselves decide in the end.
    /// </summary>
    public async Task<string> OriginalExtensionAsync(HlsStreamPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var media = await FetchMediaPlaylistAsync(plan.Playlist, cancellationToken).ConfigureAwait(false);
        var first = media.Segments.FirstOrDefault(segment => !segment.IsGap);
        if (first?.InitSection is not null)
            return plan.Variant is { HasVideo: false } ? ".m4a" : ".mp4";
        return Path.GetExtension(first?.Uri.AbsolutePath ?? "").ToLowerInvariant() switch
        {
            ".aac" => ".aac",
            ".mp3" => ".mp3",
            ".ac3" => ".ac3",
            ".ec3" or ".eac3" => ".eac3",
            _ => ".ts",
        };
    }

    /// <summary>
    /// Downloads the plan's tracks into <paramref name="folder"/> (one subfolder each). Cancelling
    /// <paramref name="cancellationToken"/> pauses (saved segments are kept); cancelling
    /// <paramref name="stopRecording"/> ends a live recording with what has been saved so far.
    /// </summary>
    public async Task<SavedStream> DownloadAsync(
        HlsStreamPlan plan,
        string folder,
        IProgress<StreamFetchProgress>? progress = null,
        CancellationToken stopRecording = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        List<(StreamTrackKind Kind, Uri Playlist)> tracks = [(StreamTrackKind.Main, plan.Playlist)];
        if (plan.AudioPlaylist is { } audio)
            tracks.Add((StreamTrackKind.Audio, audio));

        _fetcher.Reset();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bool live = false;

        var tasks = tracks.Select(async track =>
        {
            try
            {
                string trackFolder = Path.Combine(folder, track.Kind.ToString().ToLowerInvariant());
                var (saved, wasLive) = await DownloadTrackAsync(track.Playlist, trackFolder, progress, stopRecording, run.Token)
                    .ConfigureAwait(false);
                live |= wasLive;
                return new SavedTrack(track.Kind, saved);
            }
            catch
            {
                await run.CancelAsync().ConfigureAwait(false); // One track failing stops the others.
                throw;
            }
        }).ToList();

        // Subtitles alongside: one that can't be had is left out rather than failing the download, unless it is protected.
        var subtitleTasks = plan.Subtitles.Where(s => s.Playlist is not null).Select(async (track, index) =>
        {
            try
            {
                string trackFolder = Path.Combine(folder, $"subtitles-{index}");
                var (saved, _) = await DownloadTrackAsync(track.Playlist!, trackFolder, progress, stopRecording, run.Token).ConfigureAwait(false);
                return new SavedSubtitles(track, saved);
            }
            catch (Exception ex) when (StreamFetcher.IsSkippable(ex, run.Token))
            {
                return null;
            }
            catch
            {
                await run.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }).ToList();

        try
        {
            var saved = await Task.WhenAll(tasks).ConfigureAwait(false);
            var subtitles = await Task.WhenAll(subtitleTasks).ConfigureAwait(false);
            return new SavedStream(saved, _fetcher.BytesDownloaded, live) { Subtitles = [.. subtitles.OfType<SavedSubtitles>()] };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Cancelled because another track failed: report that failure instead.
            var failure = tasks.Cast<Task>().Concat(subtitleTasks).Where(t => t.IsFaulted).Select(t => t.Exception!.InnerException!)
                .FirstOrDefault(ex => ex is not OperationCanceledException);
            if (failure is not null)
                ExceptionDispatchInfo.Throw(failure);
            throw;
        }
    }

    private async Task<(List<SavedSegment> Saved, bool WasLive)> DownloadTrackAsync(
        Uri playlistUri,
        string folder,
        IProgress<StreamFetchProgress>? progress,
        CancellationToken stopRecording,
        CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        // Segments listed by an earlier run carry on from where it stopped, even once a live playlist no longer lists them.
        var saved = await SavedSegmentList.ReadAsync(folder, ct).ConfigureAwait(false);
        _fetcher.AddKnown(saved.Count, done: saved.Count);
        var initPaths = new Dictionary<(Uri, StreamByteRange?), string>();
        long? lastSequence = saved.Count > 0 ? saved[^1].SequenceNumber : null;
        bool wasLive = false, missedSome = false;
        int unchanged = 0;

        while (true)
        {
            var media = await FetchMediaPlaylistAsync(playlistUri, ct).ConfigureAwait(false);
            wasLive |= media.IsLive;
            var fresh = media.Segments.Where(s => lastSequence is null || s.SequenceNumber > lastSequence).ToList();

            // A live playlist that moved on further than one reload covers has lost segments in between.
            if (lastSequence is { } last && fresh.Count > 0 && fresh[0].SequenceNumber > last + 1)
                missedSome = true;

            foreach (var init in fresh.Select(s => s.InitSection).OfType<HlsInitSection>())
            {
                if (!initPaths.ContainsKey((init.Uri, init.ByteRange)))
                    initPaths[(init.Uri, init.ByteRange)] = await SaveInitAsync(init, folder, ct).ConfigureAwait(false);
            }

            var wanted = fresh.Where(s => !s.IsGap).ToList();
            _fetcher.AddKnown(wanted.Count);
            await Parallel.ForEachAsync(
                wanted,
                new ParallelOptions { MaxDegreeOfParallelism = _fetcher.Connections, CancellationToken = ct },
                async (segment, token) =>
                {
                    string path = StreamFetcher.SegmentPath(folder, segment.SequenceNumber);
                    if (!File.Exists(path))
                        await _fetcher.WithConnectionAsync(() => SaveSegmentAsync(segment, path, token), token).ConfigureAwait(false);
                    progress?.Report(_fetcher.PieceDone(wasLive));
                }).ConfigureAwait(false);

            // Gaps are skipped; what follows one doesn't carry straight on from what came before.
            int listed = saved.Count;
            bool afterGap = missedSome;
            foreach (var segment in fresh)
            {
                if (segment.IsGap)
                {
                    afterGap = true;
                    continue;
                }

                string? initPath = segment.InitSection is { } init ? initPaths[(init.Uri, init.ByteRange)] : null;
                bool discontinuity = saved.Count > 0 && (segment.Discontinuity || afterGap);
                saved.Add(new SavedSegment(segment.SequenceNumber, StreamFetcher.SegmentPath(folder, segment.SequenceNumber), initPath, segment.Duration, discontinuity));
                afterGap = false;
            }

            await SavedSegmentList.AppendAsync(folder, saved.Skip(listed), ct).ConfigureAwait(false);
            missedSome = false;
            if (fresh.Count > 0)
                lastSequence = fresh[^1].SequenceNumber;
            unchanged = fresh.Count == 0 ? unchanged + 1 : 0;

            if (media.HasEnded || stopRecording.IsCancellationRequested || unchanged >= UnchangedReloadsToEnd)
                return (saved, wasLive);

            // Live: reload after a target duration (half when nothing was new, as RFC 8216 6.3.4 suggests).
            var wait = ReloadInterval ?? (fresh.Count > 0 ? media.TargetDuration : media.TargetDuration / 2);
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, stopRecording);
            try
            {
                await Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.FromSeconds(1), waiting.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Recording stopped: reload once more to pick up what is already listed, then finish.
            }
        }
    }

    private async Task<string> SaveInitAsync(HlsInitSection init, string folder, CancellationToken ct)
    {
        string path = StreamFetcher.InitPath(folder, init.Uri, init.ByteRange);
        if (File.Exists(path))
            return path;

        var data = (await _fetcher.FetchAsync(init.Uri, init.ByteRange, ct).ConfigureAwait(false)).Body;
        if (init.Key is { } key)
        {
            byte[] secret = await KeyAsync(key.Uri, ct).ConfigureAwait(false);
            data = HlsDecryption.Decrypt(data, secret, key.Iv!);
        }

        await StreamFetcher.SaveCheckedAsync(data, path, ct).ConfigureAwait(false);
        return path;
    }

    private async Task SaveSegmentAsync(HlsSegment segment, string path, CancellationToken ct)
    {
        var data = (await _fetcher.FetchAsync(segment.Uri, segment.ByteRange, ct).ConfigureAwait(false)).Body;
        if (segment.Key is { } key)
        {
            byte[] secret = await KeyAsync(key.Uri, ct).ConfigureAwait(false);
            data = HlsDecryption.Decrypt(data, secret, key.IvFor(segment.SequenceNumber));
        }

        await StreamFetcher.SaveCheckedAsync(data, path, ct).ConfigureAwait(false);
    }

    private async Task<HlsMediaPlaylist> FetchMediaPlaylistAsync(Uri uri, CancellationToken ct) =>
        await FetchPlaylistAsync(uri, ct).ConfigureAwait(false) as HlsMediaPlaylist
        ?? throw new HlsPlaylistException("The stream's playlist couldn't be read: a quality's playlist lists other qualities.");

    /// <summary>Fetches and reads a playlist (checked first), resolving its links against where it really came from.</summary>
    private async Task<HlsPlaylist> FetchPlaylistAsync(Uri uri, CancellationToken ct)
    {
        var (body, finalUri) = await _fetcher.FetchAsync(uri, null, ct).ConfigureAwait(false);
        return HlsPlaylist.Parse(Encoding.UTF8.GetString(body), finalUri);
    }

    /// <summary>A key, fetched once per link and shared by every segment that uses it.</summary>
    private async Task<byte[]> KeyAsync(Uri uri, CancellationToken ct)
    {
        var entry = _keys.GetOrAdd(uri, u => new Lazy<Task<byte[]>>(() => LoadKeyAsync(u, ct)));
        try
        {
            return await entry.Value.ConfigureAwait(false);
        }
        catch
        {
            _keys.TryRemove(new KeyValuePair<Uri, Lazy<Task<byte[]>>>(uri, entry)); // Try again next time.
            throw;
        }
    }

    private async Task<byte[]> LoadKeyAsync(Uri uri, CancellationToken ct) =>
        uri.Scheme == "data" ? DecodeDataUri(uri) : (await _fetcher.FetchAsync(uri, null, ct).ConfigureAwait(false)).Body;

    /// <summary>An inline key: <c>data:[type][;base64],data</c>.</summary>
    internal static byte[] DecodeDataUri(Uri uri)
    {
        string text = uri.OriginalString;
        int comma = text.IndexOf(',');
        if (comma < 0)
            throw new DownloadException("The stream's key couldn't be read.");
        string meta = text[5..comma];
        try
        {
            byte[] payload = PercentDecode(text.AsSpan(comma + 1));
            return meta.EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
                ? Convert.FromBase64String(Encoding.ASCII.GetString(payload))
                : payload;
        }
        catch (FormatException ex)
        {
            throw new DownloadException("The stream's key couldn't be read.", ex);
        }
    }

    /// <summary>Bytes from %XX escapes (any byte, not only UTF-8) and plain characters.</summary>
    private static byte[] PercentDecode(ReadOnlySpan<char> text)
    {
        var bytes = new List<byte>(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '%')
            {
                if (i + 2 >= text.Length)
                    throw new FormatException("An escape is cut short.");
                bytes.Add(byte.Parse(text.Slice(i + 1, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture));
                i += 2;
            }
            else if (text[i] > 0x7F)
            {
                throw new FormatException("Inline data must be ASCII.");
            }
            else
            {
                bytes.Add((byte)text[i]);
            }
        }

        return [.. bytes];
    }
}
