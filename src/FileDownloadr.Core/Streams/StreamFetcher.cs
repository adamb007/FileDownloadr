using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Http;

namespace FileDownloadr.Core.Streams;

/// <summary>
/// Fetches a stream's manifests and pieces for its downloader (HLS or DASH): each request retried on its own with the
/// engine's retry rules, sharing the engine's connection pool and overall speed limit, and this download's own limit.
/// Counts the bytes received and the pieces known and saved, for progress. Pieces are saved only once they have passed
/// the content-protection check (CLAUDE.md, rule 1).
/// </summary>
internal sealed class StreamFetcher
{
    /// <summary>Pieces are held in memory to decrypt and check them, so anything bigger is refused.</summary>
    public const int MaxSegmentBytes = 256 * 1024 * 1024;

    private readonly DownloadEngine _engine;
    private readonly DownloadEngineOptions _options;
    private readonly IReadOnlyDictionary<string, string>? _headers;
    private readonly SpeedLimiter? _downloadLimiter;
    private readonly SemaphoreSlim _connections;
    private long _bytes;
    private int _segmentsDone;
    private int _segmentsKnown;

    /// <param name="headers">Extra request headers (cookies, referrer) for every request.</param>
    /// <param name="connections">Pieces downloaded at once, across all tracks (see <see cref="WithConnectionAsync"/>).</param>
    /// <param name="downloadLimiter">This download's own speed limit, if it has one.</param>
    public StreamFetcher(DownloadEngine engine, IReadOnlyDictionary<string, string>? headers, int connections, SpeedLimiter? downloadLimiter)
    {
        _engine = engine;
        _options = engine.Options;
        _headers = headers;
        _downloadLimiter = downloadLimiter;
        Connections = Math.Clamp(connections, 1, DownloadRequest.MaxAllowedConnections);
        _connections = new SemaphoreSlim(Connections);
    }

    /// <summary>Pieces downloaded at once.</summary>
    public int Connections { get; }

    /// <summary>Bytes received so far.</summary>
    public long BytesDownloaded => Interlocked.Read(ref _bytes);

    /// <summary>
    /// Whether a subtitle track that failed with <paramref name="ex"/> can be left out, the video saved without it: it
    /// couldn't be fetched or read. Never when it is protected (CLAUDE.md, rule 1) or the download is being stopped.
    /// </summary>
    public static bool IsSkippable(Exception ex, CancellationToken stopping) =>
        !stopping.IsCancellationRequested
        && ex is not ContentProtectedException
        && ex is DownloadException or HttpRequestException or IOException;

    /// <summary>Starts counting again, for a new run.</summary>
    public void Reset()
    {
        Interlocked.Exchange(ref _bytes, 0);
        Volatile.Write(ref _segmentsDone, 0);
        Volatile.Write(ref _segmentsKnown, 0);
    }

    /// <summary>More pieces are known (listed in a playlist or manifest), and <paramref name="done"/> of them are already saved.</summary>
    public void AddKnown(int known, int done = 0)
    {
        Interlocked.Add(ref _segmentsKnown, known);
        Interlocked.Add(ref _segmentsDone, done);
    }

    /// <summary>A piece has been saved (or was already there); returns the progress to report.</summary>
    public StreamFetchProgress PieceDone(bool isLive)
    {
        int done = Interlocked.Increment(ref _segmentsDone);
        return new StreamFetchProgress(done, Volatile.Read(ref _segmentsKnown), BytesDownloaded, isLive);
    }

    /// <summary>Runs <paramref name="work"/> on one of the download's connections, waiting for one to be free.</summary>
    public async Task WithConnectionAsync(Func<Task> work, CancellationToken ct)
    {
        await _connections.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await work().ConfigureAwait(false);
        }
        finally
        {
            _connections.Release();
        }
    }

    /// <summary>
    /// Fetches a link, or part of it, into memory, retrying temporary failures. Returns the body and where it really
    /// came from (after redirects), for resolving relative links.
    /// </summary>
    public async Task<(byte[] Body, Uri FinalUri)> FetchAsync(Uri uri, StreamByteRange? range, CancellationToken ct)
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

    /// <summary>Saves a piece, only once it has passed the check, and only whole (written, then renamed).</summary>
    public static async Task SaveCheckedAsync(byte[] data, string path, CancellationToken ct)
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

    /// <summary>Where a media piece is saved in a track's folder, by its number.</summary>
    public static string SegmentPath(string folder, long number) =>
        Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"{number:D10}.seg"));

    /// <summary>Where an init segment is saved in a track's folder: named after where it comes from, so a resumed download finds it again.</summary>
    public static string InitPath(string folder, Uri uri, StreamByteRange? range)
    {
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{uri.AbsoluteUri}|{range}")))[..16];
        return Path.Combine(folder, $"init-{id.ToLowerInvariant()}.seg");
    }

    private async Task<(byte[] Body, Uri FinalUri)> FetchOnceAsync(Uri uri, StreamByteRange? range, CancellationToken ct)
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
