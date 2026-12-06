using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;

namespace FileDownloadr.Core.Tests.Infrastructure;

/// <summary>Something that goes wrong while serving one request.</summary>
internal abstract record Fault
{
    private Fault()
    {
    }

    /// <summary>Responds with this status code (and optional Retry-After) instead of the file.</summary>
    public sealed record Status(HttpStatusCode Code, TimeSpan? RetryAfter = null) : Fault;

    /// <summary>Sends this many body bytes, then breaks the connection.</summary>
    public sealed record DropAfter(long Bytes) : Fault;

    /// <summary>Sends the headers, then never sends any body data.</summary>
    public sealed record Stall : Fault;

    /// <summary>Accepts the request but never sends a response.</summary>
    public sealed record NoResponse : Fault;

    /// <summary>Waits this long before every body read.</summary>
    public sealed record Slow(TimeSpan DelayPerRead) : Fault;
}

/// <summary>A request the server received.</summary>
internal sealed record ServedRequest(
    int Number,
    Uri Url,
    long? RangeFrom,
    long? RangeTo,
    bool HasIfRange,
    IReadOnlyDictionary<string, string> Headers)
{
    /// <summary>The engine's probe asks for the first byte only, without If-Range.</summary>
    public bool IsProbe => RangeFrom == 0 && RangeTo == 0 && !HasIfRange;
}

/// <summary>
/// An in-memory HTTP server for one file. Supports byte ranges, ETag/Last-Modified and If-Range, and can
/// leave out Content-Length, serve slowly, and inject error responses, stalls and dropped connections.
/// </summary>
internal sealed class FakeFileServer : HttpMessageHandler
{
    public static readonly DateTimeOffset DefaultLastModified = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly ConcurrentQueue<ServedRequest> _requests = new();
    private Resource _resource;
    private long _bytesServed;
    private int _requestCount;
    private int _open;
    private int _peakOpen;
    private int _refusals;

    public FakeFileServer(byte[] content, string? etag = "\"v1\"", DateTimeOffset? lastModified = null)
    {
        _resource = new Resource(content, etag, lastModified ?? DefaultLastModified);
    }

    public bool SupportsRanges { get; set; } = true;

    /// <summary>When false, full (200) responses have no Content-Length, so the size is unknown.</summary>
    public bool SendContentLength { get; set; } = true;

    public string? ContentType { get; set; } = "application/octet-stream";

    /// <summary>Raw Content-Disposition header value, if any.</summary>
    public string? ContentDisposition { get; set; }

    /// <summary>Most bytes returned by a single read of a response body.</summary>
    public int ChunkSize { get; set; } = 16 * 1024;

    /// <summary>Delay before every body read, for every request.</summary>
    public TimeSpan ReadDelay { get; set; }

    /// <summary>Decides, per request, whether something should go wrong. Called concurrently.</summary>
    public Func<ServedRequest, Fault?>? Faults { get; set; }

    /// <summary>
    /// When set, a download request beyond this many open responses gets 429 Too Many Requests,
    /// like servers that limit connections per user.
    /// </summary>
    public int? MaxOpenDownloads { get; set; }

    /// <summary>How many requests were refused because of <see cref="MaxOpenDownloads"/>.</summary>
    public int TooManyRequestsRefusals => Volatile.Read(ref _refusals);

    /// <summary>The most download responses that were open at once.</summary>
    public int PeakOpenDownloads => Volatile.Read(ref _peakOpen);

    public byte[] Content => Volatile.Read(ref _resource).Content;

    /// <summary>Body bytes actually read by the client, across all requests.</summary>
    public long BytesServed => Interlocked.Read(ref _bytesServed);

    public IReadOnlyList<ServedRequest> Requests => [.. _requests];

    /// <summary>Requests other than the engine's first-byte probe.</summary>
    public IReadOnlyList<ServedRequest> DownloadRequests => [.. _requests.Where(r => !r.IsProbe)];

    /// <summary>
    /// Replaces the file, as if it were updated on the server. Responses still in flight for the old file
    /// fail on their next read (the server dropped the connection).
    /// </summary>
    public void Replace(byte[] content, string? etag, DateTimeOffset? lastModified = null) =>
        Volatile.Write(ref _resource, new Resource(content, etag, lastModified ?? DefaultLastModified));

    /// <summary>Applies <paramref name="fault"/> to the first <paramref name="count"/> non-probe requests.</summary>
    public void FailDownloads(int count, Fault fault)
    {
        int remaining = count;
        Faults = request => !request.IsProbe && Interlocked.Decrement(ref remaining) >= 0 ? fault : null;
    }

    /// <summary>Applies <paramref name="fault"/> to the first <paramref name="count"/> probe requests.</summary>
    public void FailProbes(int count, Fault fault)
    {
        int remaining = count;
        Faults = request => request.IsProbe && Interlocked.Decrement(ref remaining) >= 0 ? fault : null;
    }

    /// <summary>Applies <paramref name="fault"/> to every non-probe request.</summary>
    public void FailAllDownloads(Fault fault) => Faults = request => request.IsProbe ? null : fault;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var resource = Volatile.Read(ref _resource);
        var range = request.Headers.Range?.Ranges.FirstOrDefault();
        var served = new ServedRequest(
            Interlocked.Increment(ref _requestCount),
            request.RequestUri!,
            range?.From,
            range?.To,
            request.Headers.IfRange is not null,
            request.Headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase));
        _requests.Enqueue(served);

        var fault = Faults?.Invoke(served);
        if (fault is Fault.NoResponse)
            await Task.Delay(Timeout.Infinite, cancellationToken);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };

        if (fault is Fault.Status status)
        {
            response.StatusCode = status.Code;
            if (status.RetryAfter is TimeSpan retryAfter)
                response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter);
            response.Content = new ByteArrayContent([]);
            return response;
        }

        Action? onClose = null;
        if (!served.IsProbe && MaxOpenDownloads is int limit)
        {
            int open = Interlocked.Increment(ref _open);
            if (open > limit)
            {
                Interlocked.Decrement(ref _open);
                Interlocked.Increment(ref _refusals);
                response.StatusCode = HttpStatusCode.TooManyRequests;
                response.Content = new ByteArrayContent([]);
                return response;
            }

            InterlockedMax(ref _peakOpen, open);
            onClose = () => Interlocked.Decrement(ref _open);
        }

        long total = resource.Content.Length;
        HttpContent content;
        if (SupportsRanges && range is not null && IfRangeMatches(request.Headers.IfRange, resource))
        {
            long from = range.From ?? 0;
            long to = Math.Min(range.To ?? total - 1, total - 1);
            if (from >= total || from > to)
            {
                response.StatusCode = HttpStatusCode.RequestedRangeNotSatisfiable;
                onClose?.Invoke();
                content = new ByteArrayContent([]);
                content.Headers.ContentRange = new ContentRangeHeaderValue(total);
            }
            else
            {
                response.StatusCode = HttpStatusCode.PartialContent;
                content = new StreamContent(new BodyStream(this, resource, from, to - from + 1, fault, onClose));
                content.Headers.ContentLength = to - from + 1;
                content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, total);
            }
        }
        else
        {
            // No range support, no Range header, or If-Range didn't match: send the whole file.
            content = new StreamContent(new BodyStream(this, resource, 0, total, fault, onClose));
            if (SendContentLength)
                content.Headers.ContentLength = total;
        }

        if (SupportsRanges)
            response.Headers.AcceptRanges.Add("bytes");
        if (resource.ETag is not null)
            response.Headers.ETag = EntityTagHeaderValue.Parse(resource.ETag);
        content.Headers.LastModified = resource.LastModified;
        if (ContentType is not null)
            content.Headers.ContentType = new MediaTypeHeaderValue(ContentType);
        if (ContentDisposition is not null)
            content.Headers.TryAddWithoutValidation("Content-Disposition", ContentDisposition);

        response.Content = content;
        return response;
    }

    private static bool IfRangeMatches(RangeConditionHeaderValue? condition, Resource resource)
    {
        if (condition is null)
            return true;
        if (condition.EntityTag is { } tag)
            return !tag.IsWeak && resource.ETag is not null && tag.ToString() == resource.ETag;
        return condition.Date is { } date && resource.LastModified == date;
    }

    private sealed record Resource(byte[] Content, string? ETag, DateTimeOffset? LastModified);

    private sealed class BodyStream : Stream
    {
        private readonly FakeFileServer _server;
        private readonly Resource _resource;
        private readonly long _offset;
        private readonly long _count;
        private readonly Fault? _fault;
        private long _sent;
        private Action? _onClose;

        public BodyStream(FakeFileServer server, Resource resource, long offset, long count, Fault? fault, Action? onClose)
        {
            _server = server;
            _resource = resource;
            _offset = offset;
            _count = count;
            _fault = fault;
            _onClose = onClose;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadCore(buffer.AsSpan(offset, count));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            // Like a real network stream, even when data is already waiting.
            cancellationToken.ThrowIfCancellationRequested();
            if (_fault is Fault.Stall)
                await Task.Delay(Timeout.Infinite, cancellationToken);

            TimeSpan delay = _fault is Fault.Slow slow ? slow.DelayPerRead : _server.ReadDelay;
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken);

            return ReadCore(buffer.Span);
        }

        private int ReadCore(Span<byte> destination)
        {
            if (!ReferenceEquals(Volatile.Read(ref _server._resource), _resource))
                throw new IOException("Simulated connection reset: the file was replaced on the server.");

            long remaining = _count - _sent;
            if (_fault is Fault.DropAfter drop)
            {
                if (_sent >= drop.Bytes && remaining > 0)
                    throw new IOException("Simulated dropped connection.");
                remaining = Math.Min(remaining, drop.Bytes - _sent);
            }

            int n = (int)Math.Min(Math.Min(remaining, destination.Length), _server.ChunkSize);
            if (n <= 0)
                return 0;

            _resource.Content.AsSpan((int)(_offset + _sent), n).CopyTo(destination);
            _sent += n;
            Interlocked.Add(ref _server._bytesServed, n);
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            // The client closed the response: the connection no longer counts towards MaxOpenDownloads.
            if (disposing)
                Interlocked.Exchange(ref _onClose, null)?.Invoke();
            base.Dispose(disposing);
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current = Volatile.Read(ref target);
        while (value > current)
        {
            int seen = Interlocked.CompareExchange(ref target, value, current);
            if (seen == current)
                return;
            current = seen;
        }
    }
}
