using FileDownloadr.Core.Files;
using FileDownloadr.Core.Http;
using FileDownloadr.Core.Storage;

namespace FileDownloadr.Core.Downloads;

/// <summary>
/// Downloads files over HTTP(S) using parallel range requests, with pause/resume, retries and
/// crash-safe progress persistence. Create one per app and share it.
/// </summary>
public sealed class DownloadEngine
{
    private readonly string _tempDirectory;

    public DownloadEngine(
        HttpClient http,
        IDownloadStateStore store,
        string tempDirectory,
        DownloadEngineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(tempDirectory);

        Options = options ?? new DownloadEngineOptions();
        Options.Validate();
        Http = http;
        Store = store;
        _tempDirectory = Path.GetFullPath(tempDirectory);
    }

    public DownloadEngineOptions Options { get; }

    internal HttpClient Http { get; }

    internal IDownloadStateStore Store { get; }

    /// <summary>Checks the file on the server, decides the file name and segments, and saves a new download.</summary>
    public async Task<DownloadState> CreateAsync(DownloadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Url.IsAbsoluteUri || (request.Url.Scheme != Uri.UriSchemeHttp && request.Url.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Only absolute http:// and https:// URLs are supported.", nameof(request));

        var headers = request.Headers is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(request.Headers);

        var info = await ProbeAsync(request.Url, headers, cancellationToken).ConfigureAwait(false);

        var id = Guid.NewGuid();
        Directory.CreateDirectory(_tempDirectory);
        var state = new DownloadState
        {
            Id = id,
            Url = request.Url,
            Headers = headers,
            DestinationDirectory = Path.GetFullPath(request.DestinationDirectory),
            FileName = FileNameResolver.Resolve(info, request.FileName),
            TempFilePath = Path.Combine(_tempDirectory, $"{id:N}.part"),
            MaxConnections = Math.Clamp(request.MaxConnections, 1, DownloadRequest.MaxAllowedConnections),
        };
        ApplyResourceInfo(state, info);

        await Store.SaveAsync(state, cancellationToken).ConfigureAwait(false);
        return state;
    }

    /// <summary>
    /// Starts or resumes a download and runs it to completion. Cancelling the token pauses the download
    /// (progress is saved and <see cref="DownloadStatus.Paused"/> is returned) rather than throwing.
    /// </summary>
    public Task<DownloadResult> RunAsync(
        DownloadState state,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        return new DownloadRun(this, state, progress).ExecuteAsync(cancellationToken);
    }

    /// <summary>
    /// Probes the server, giving up after <see cref="DownloadEngineOptions.StallTimeout"/> if it doesn't answer
    /// (the HttpClient itself has no timeout, so large downloads aren't cut off).
    /// </summary>
    internal async Task<ResourceInfo> ProbeAsync(
        Uri url,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Options.StallTimeout);
        try
        {
            return await ResourceProbe.ProbeAsync(Http, url, headers, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DownloadException(
                $"The server did not respond within {Options.StallTimeout.TotalSeconds:0.#} seconds.", ex, isTransient: true);
        }
    }

    internal void ApplyResourceInfo(DownloadState state, ResourceInfo info)
    {
        state.TotalLength = info.Length;
        state.SupportsRanges = info.SupportsRanges && info.Length > 0;
        state.ETag = info.ETag;
        state.LastModified = info.LastModified;
        state.ContentType = info.ContentType;
        state.Segments = state.SupportsRanges
            ? SegmentPlanner.Plan(info.Length!.Value, state.MaxConnections, Options.MinSegmentSize)
            : [SegmentState.ForStream(info.Length)];
    }
}
