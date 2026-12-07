using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Http;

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
    public const int MaxSegmentBytes = 256 * 1024 * 1024;

    /// <summary>A live playlist that gains nothing in this many reloads in a row is taken to have ended.</summary>
    internal const int UnchangedReloadsToEnd = 6;

    private readonly DownloadEngine _engine;
    private readonly DownloadEngineOptions _options;
    private readonly IReadOnlyDictionary<string, string>? _headers;
    private readonly SpeedLimiter? _downloadLimiter;
    private readonly int _connections;
    private readonly ConcurrentDictionary<Uri, Lazy<Task<byte[]>>> _keys = new();
    private long _bytes;
    private int _segmentsDone;
    private int _segmentsKnown;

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
        _engine = engine;
        _options = engine.Options;
        _headers = headers;
        _connections = Math.Clamp(connections, 1, DownloadRequest.MaxAllowedConnections);
        _downloadLimiter = downloadLimiter;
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
        Func<IReadOnlyList<HlsVariant>, CancellationToken, Task<HlsVariant>>? choose,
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
                    Subtitles = selection.Subtitles,
                    Variant = selection.Variant,
                    Container = selection.Container,
                };
            case var media:
                return new HlsStreamPlan { Playlist = media.Uri, Container = StreamContainer.Mp4 };
        }
    }

    /// <summary>
    /// The quality to download. Only qualities that can be saved are offered (those needing WebM or MKV can't be yet);
    /// when there are none, the best is planned anyway, so <see cref="StreamRemuxer.EnsureCanSave"/> can say why.
    /// </summary>
    private static async Task<HlsSelection> SelectAsync(
        HlsMasterPlaylist master,
        Func<IReadOnlyList<HlsVariant>, CancellationToken, Task<HlsVariant>>? choose,
        string? language,
        int? maxHeight,
        CancellationToken ct)
    {
        var saveable = HlsVariantSelector.Rank(master).Where(v => StreamCodecs.ContainerFor(v.Codecs) == StreamContainer.Mp4).ToList();
        if (saveable.Count == 0)
            return HlsVariantSelector.Choose(master, language, maxHeight);
        if (choose is null || saveable.Count == 1)
            return HlsVariantSelector.Choose(master with { Variants = saveable }, language, maxHeight);

        var chosen = await choose(saveable, ct).ConfigureAwait(false);
        if (!saveable.Contains(chosen))
            throw new ArgumentException("The quality chosen isn't one of those offered.", nameof(choose));
        return HlsVariantSelector.Select(master, chosen, language);
    }

    /// <summary>
    /// Downloads the plan's tracks into <paramref name="folder"/> (one subfolder each). Cancelling
    /// <paramref name="cancellationToken"/> pauses (saved segments are kept); cancelling
    /// <paramref name="stopRecording"/> ends a live recording with what has been saved so far.
    /// </summary>
    public async Task<HlsDownloadResult> DownloadAsync(
        HlsStreamPlan plan,
        string folder,
        IProgress<HlsProgress>? progress = null,
        CancellationToken stopRecording = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        List<(HlsTrackKind Kind, Uri Playlist)> tracks = [(HlsTrackKind.Main, plan.Playlist)];
        if (plan.AudioPlaylist is { } audio)
            tracks.Add((HlsTrackKind.Audio, audio));

        _bytes = 0;
        _segmentsDone = _segmentsKnown = 0;
        using var connections = new SemaphoreSlim(_connections);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bool live = false;

        var tasks = tracks.Select(async track =>
        {
            try
            {
                string trackFolder = Path.Combine(folder, track.Kind.ToString().ToLowerInvariant());
                var (saved, wasLive) = await DownloadTrackAsync(track.Playlist, trackFolder, connections, progress, stopRecording, run.Token)
                    .ConfigureAwait(false);
                live |= wasLive;
                return new HlsSavedTrack(track.Kind, saved);
            }
            catch
            {
                await run.CancelAsync().ConfigureAwait(false); // One track failing stops the others.
                throw;
            }
        }).ToList();

        try
        {
            var saved = await Task.WhenAll(tasks).ConfigureAwait(false);
            return new HlsDownloadResult(saved, Interlocked.Read(ref _bytes), live);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Cancelled because another track failed: report that failure instead.
            var failure = tasks.Where(t => t.IsFaulted).Select(t => t.Exception!.InnerException!)
                .FirstOrDefault(ex => ex is not OperationCanceledException);
            if (failure is not null)
                ExceptionDispatchInfo.Throw(failure);
            throw;
        }
    }

    private async Task<(List<HlsSavedSegment> Saved, bool WasLive)> DownloadTrackAsync(
        Uri playlistUri,
        string folder,
        SemaphoreSlim connections,
        IProgress<HlsProgress>? progress,
        CancellationToken stopRecording,
        CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        // Segments listed by an earlier run carry on from where it stopped, even once a live playlist no longer lists them.
        var saved = await ReadSavedListAsync(folder, ct).ConfigureAwait(false);
        Interlocked.Add(ref _segmentsDone, saved.Count);
        Interlocked.Add(ref _segmentsKnown, saved.Count);
        var initPaths = new Dictionary<(Uri, HlsByteRange?), string>();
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
            Interlocked.Add(ref _segmentsKnown, wanted.Count);
            await Parallel.ForEachAsync(
                wanted,
                new ParallelOptions { MaxDegreeOfParallelism = _connections, CancellationToken = ct },
                async (segment, token) =>
                {
                    string path = SegmentPath(folder, segment);
                    if (!File.Exists(path))
                    {
                        await connections.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            await SaveSegmentAsync(segment, path, token).ConfigureAwait(false);
                        }
                        finally
                        {
                            connections.Release();
                        }
                    }

                    Interlocked.Increment(ref _segmentsDone);
                    progress?.Report(new HlsProgress(
                        Volatile.Read(ref _segmentsDone), Volatile.Read(ref _segmentsKnown), Interlocked.Read(ref _bytes), wasLive));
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
                saved.Add(new HlsSavedSegment(segment.SequenceNumber, SegmentPath(folder, segment), initPath, segment.Duration, discontinuity));
                afterGap = false;
            }

            await AppendToSavedListAsync(folder, saved.Skip(listed), ct).ConfigureAwait(false);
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

    private const string SavedListName = "segments.txt";

    /// <summary>
    /// The segments an earlier run listed for joining (sequence, duration in ticks, discontinuity, init segment), up to
    /// the first whose file is missing or whose line is damaged.
    /// </summary>
    private static async Task<List<HlsSavedSegment>> ReadSavedListAsync(string folder, CancellationToken ct)
    {
        var saved = new List<HlsSavedSegment>();
        string path = Path.Combine(folder, SavedListName);
        if (!File.Exists(path))
            return saved;

        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        foreach (string line in await File.ReadAllLinesAsync(path, ct).ConfigureAwait(false))
        {
            string[] parts = line.Split(' ');
            if (parts.Length != 4
                || !long.TryParse(parts[0], invariant, out long sequence)
                || !long.TryParse(parts[1], invariant, out long ticks)
                || parts[2] is not ("0" or "1")
                || (saved.Count > 0 && sequence <= saved[^1].SequenceNumber))
            {
                break;
            }

            string segmentPath = Path.Combine(folder, string.Create(invariant, $"{sequence:D10}.seg"));
            string? initPath = parts[3] == "-" ? null : Path.Combine(folder, Path.GetFileName(parts[3]));
            if (!File.Exists(segmentPath) || (initPath is not null && !File.Exists(initPath)))
                break;
            saved.Add(new HlsSavedSegment(sequence, segmentPath, initPath, TimeSpan.FromTicks(ticks), parts[2] == "1"));
        }

        return saved;
    }

    private static async Task AppendToSavedListAsync(string folder, IEnumerable<HlsSavedSegment> segments, CancellationToken ct)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var lines = segments.Select(s => string.Create(invariant,
            $"{s.SequenceNumber} {s.Duration.Ticks} {(s.Discontinuity ? 1 : 0)} {(s.InitPath is null ? "-" : Path.GetFileName(s.InitPath))}")).ToList();
        if (lines.Count == 0)
            return;
        try
        {
            await File.AppendAllLinesAsync(Path.Combine(folder, SavedListName), lines, ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new DownloadException($"Could not save a segment: {ex.Message}", ex);
        }
    }

    private static string SegmentPath(string folder, HlsSegment segment) =>
        Path.Combine(folder, $"{segment.SequenceNumber:D10}.seg");

    private async Task<string> SaveInitAsync(HlsInitSection init, string folder, CancellationToken ct)
    {
        // Named after where it comes from, so a resumed download finds it again.
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{init.Uri.AbsoluteUri}|{init.ByteRange}")))[..16];
        string path = Path.Combine(folder, $"init-{id.ToLowerInvariant()}.seg");
        if (File.Exists(path))
            return path;

        var data = (await FetchAsync(init.Uri, init.ByteRange, ct).ConfigureAwait(false)).Body;
        if (init.Key is { } key)
        {
            byte[] secret = await KeyAsync(key.Uri, ct).ConfigureAwait(false);
            data = HlsDecryption.Decrypt(data, secret, key.Iv!);
        }

        await SaveCheckedAsync(data, path, ct).ConfigureAwait(false);
        return path;
    }

    private async Task SaveSegmentAsync(HlsSegment segment, string path, CancellationToken ct)
    {
        var data = (await FetchAsync(segment.Uri, segment.ByteRange, ct).ConfigureAwait(false)).Body;
        if (segment.Key is { } key)
        {
            byte[] secret = await KeyAsync(key.Uri, ct).ConfigureAwait(false);
            data = HlsDecryption.Decrypt(data, secret, key.IvFor(segment.SequenceNumber));
        }

        await SaveCheckedAsync(data, path, ct).ConfigureAwait(false);
    }

    /// <summary>Saves a decrypted segment, only once it has passed the check, and only whole (written, then renamed).</summary>
    private static async Task SaveCheckedAsync(byte[] data, string path, CancellationToken ct)
    {
        ContentProtection.EnsureAllowed(ContentProtection.CheckSegment(data));

        string temp = path + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, data, ct).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        catch (IOException ex)
        {
            throw new DownloadException($"Could not save a segment: {ex.Message}", ex);
        }
    }

    private async Task<HlsMediaPlaylist> FetchMediaPlaylistAsync(Uri uri, CancellationToken ct) =>
        await FetchPlaylistAsync(uri, ct).ConfigureAwait(false) as HlsMediaPlaylist
        ?? throw new HlsPlaylistException("The stream's playlist couldn't be read: a quality's playlist lists other qualities.");

    /// <summary>Fetches and reads a playlist (checked first), resolving its links against where it really came from.</summary>
    private async Task<HlsPlaylist> FetchPlaylistAsync(Uri uri, CancellationToken ct)
    {
        var (body, finalUri) = await FetchAsync(uri, null, ct).ConfigureAwait(false);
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
        uri.Scheme == "data" ? DecodeDataUri(uri) : (await FetchAsync(uri, null, ct).ConfigureAwait(false)).Body;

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

    private async Task<(byte[] Body, Uri FinalUri)> FetchAsync(Uri uri, HlsByteRange? range, CancellationToken ct)
    {
        int failures = 0;
        while (true)
        {
            try
            {
                return await FetchOnceAsync(uri, range, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (RetryPolicy.IsTransient(ex, ct))
            {
                failures++;
                if (failures > _options.MaxRetries)
                    throw RetryPolicy.GiveUp(_options, ex);
                await Task.Delay(RetryPolicy.Delay(_options, failures, ex), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<(byte[] Body, Uri FinalUri)> FetchOnceAsync(Uri uri, HlsByteRange? range, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(_options.StallTimeout);

        using var request = HttpRequests.Create(uri, _headers);
        if (range is not null)
            request.Headers.Range = new RangeHeaderValue(range.Offset, range.End - 1);
        using var response = await _engine.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token)
            .ConfigureAwait(false);

        long skip = 0;
        if (range is not null && response.StatusCode == HttpStatusCode.PartialContent)
        {
            if (response.Content.Headers.ContentRange?.From != range.Offset)
                throw new DownloadException("The server returned an unexpected byte range.", isTransient: true);
        }
        else if (response.StatusCode == HttpStatusCode.OK)
        {
            skip = range?.Offset ?? 0; // A server that ignores the range sends the whole file: keep the part needed.
        }
        else
        {
            throw HttpRequests.ToException(response);
        }

        long? length = range?.Length ?? response.Content.Headers.ContentLength;
        if (length > MaxSegmentBytes)
            throw new DownloadException("A part of the stream is too large to download.");

        var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        await using (body.ConfigureAwait(false))
        {
            var data = await ReadAsync(body, skip, length, stall, ct).ConfigureAwait(false);
            if (length is { } expected && data.Length < expected)
                throw new IOException("The server closed the connection before all data was received.");
            return (data, response.RequestMessage?.RequestUri ?? uri);
        }
    }

    /// <summary>Reads a body into memory, skipping <paramref name="skip"/> bytes, keeping at most <paramref name="length"/>.</summary>
    private async Task<byte[]> ReadAsync(Stream body, long skip, long? length, CancellationTokenSource stall, CancellationToken ct)
    {
        using var kept = new MemoryStream(length is { } known ? (int)known : 0);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(_options.BufferSize);
        try
        {
            while (length is null || kept.Length < length)
            {
                stall.CancelAfter(_options.StallTimeout);
                int read = await body.ReadAsync(buffer.AsMemory(0, ReadSize()), stall.Token).ConfigureAwait(false);
                if (read == 0)
                    break;
                Interlocked.Add(ref _bytes, read);

                int from = (int)Math.Min(skip, read);
                skip -= from;
                int keep = read - from;
                if (length is { } limit)
                    keep = (int)Math.Min(keep, limit - kept.Length);
                if (kept.Length + keep > MaxSegmentBytes)
                    throw new DownloadException("A part of the stream is too large to download.");
                kept.Write(buffer, from, keep);

                // Waiting for the speed limit isn't a stall.
                stall.CancelAfter(Timeout.InfiniteTimeSpan);
                if (_downloadLimiter is not null)
                    await _downloadLimiter.WaitAsync(read, ct).ConfigureAwait(false);
                await _engine.SpeedLimiter.WaitAsync(read, ct).ConfigureAwait(false);
            }

            return kept.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private int ReadSize()
    {
        int size = _engine.SpeedLimiter.ReadSize(_options.BufferSize);
        return _downloadLimiter is null ? size : Math.Min(size, _downloadLimiter.ReadSize(_options.BufferSize));
    }
}
