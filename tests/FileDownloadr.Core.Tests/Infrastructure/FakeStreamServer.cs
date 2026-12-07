using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace FileDownloadr.Core.Tests.Infrastructure;

/// <summary>
/// A fake web server for streams: many files by path (playlists, keys, segments), byte ranges, redirects, failures,
/// and playlists that change each time they're asked for (live streams).
/// </summary>
internal sealed class FakeStreamServer : HttpMessageHandler
{
    public const string Host = "https://media.example.test";

    private readonly ConcurrentDictionary<string, Func<byte[]>> _files = new();
    private readonly ConcurrentDictionary<string, string> _redirects = new();
    private readonly ConcurrentQueue<(string Path, RangeHeaderValue? Range)> _requests = new();

    /// <summary>When false, ranges are ignored and whole files are sent (200).</summary>
    public bool SupportsRanges { get; set; } = true;

    /// <summary>Return a status code to fail a request for a path instead of serving it.</summary>
    public Func<string, HttpStatusCode?>? Fail { get; set; }

    /// <summary>Content types to send, by path; nothing is sent for other paths.</summary>
    public ConcurrentDictionary<string, string> ContentTypes { get; } = new();

    /// <summary>How long each answer takes, for paths it says (so a download can be paused part way).</summary>
    public Func<string, TimeSpan>? Delay { get; set; }

    public static Uri Url(string path) => new(Host + path);

    public void Add(string path, byte[] content) => _files[path] = () => content;

    public void Add(string path, string text) => Add(path, Encoding.UTF8.GetBytes(text));

    /// <summary>A file whose content is worked out on each request, such as a live playlist.</summary>
    public void Add(string path, Func<string> text) => _files[path] = () => Encoding.UTF8.GetBytes(text());

    /// <summary>Serves <paramref name="to"/> for <paramref name="from"/>, as after a redirect.</summary>
    public void Redirect(string from, string to) => _redirects[from] = to;

    public IReadOnlyList<string> Requested => [.. _requests.Select(r => r.Path)];

    public IReadOnlyList<RangeHeaderValue?> RangesFor(string path) => [.. _requests.Where(r => r.Path == path).Select(r => r.Range)];

    public int Count(string path) => _requests.Count(r => r.Path == path);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string path = request.RequestUri!.AbsolutePath;
        _requests.Enqueue((path, request.Headers.Range));
        if (Delay?.Invoke(path) is { } delay && delay > TimeSpan.Zero)
            await Task.Delay(delay, cancellationToken);

        var response = Respond(request, path);
        if (ContentTypes.TryGetValue(path, out string? type) && response.Content is { } content)
            content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return response;
    }

    private HttpResponseMessage Respond(HttpRequestMessage request, string path)
    {
        var finalUri = request.RequestUri;
        if (_redirects.TryGetValue(path, out string? target))
        {
            path = target;
            finalUri = Url(target);
        }

        // As after following redirects, the request message names where the content really came from.
        var final = new HttpRequestMessage(HttpMethod.Get, finalUri);
        if (Fail?.Invoke(path) is { } code)
            return new HttpResponseMessage(code) { RequestMessage = final };
        if (!_files.TryGetValue(path, out var file))
            return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = final };

        byte[] content = file();
        var range = request.Headers.Range?.Ranges.Single();
        if (range is null || !SupportsRanges)
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(content),
                RequestMessage = final,
            };
        }

        long from = range.From!.Value;
        long to = Math.Min(range.To ?? content.Length - 1, content.Length - 1);
        var partial = new ByteArrayContent(content, (int)from, (int)(to - from + 1));
        partial.Headers.ContentRange = new ContentRangeHeaderValue(from, to, content.Length);
        return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = partial, RequestMessage = final };
    }
}
