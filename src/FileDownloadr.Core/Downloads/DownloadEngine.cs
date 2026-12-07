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
        _tempDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(tempDirectory));
    }

    public DownloadEngineOptions Options { get; }

    /// <summary>The overall speed limit, shared by every download this engine runs. Unlimited by default.</summary>
    public SpeedLimiter SpeedLimiter { get; } = new();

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
        string fileName = FileNameResolver.Resolve(info, request.FileName);
        string destination = Destination(request, fileName);
        string path = Path.Combine(destination, fileName);
        bool replace = request.WhenFileExists is { } ask && File.Exists(path)
            && await ask(path, cancellationToken).ConfigureAwait(false) == FileExistsAction.Replace;

        Directory.CreateDirectory(_tempDirectory);
        var state = new DownloadState
        {
            Id = id,
            Url = request.Url,
            Headers = headers,
            DestinationDirectory = destination,
            FileName = fileName,
            ReplaceExisting = replace,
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
    /// <param name="speedLimiter">
    /// An optional limit for this download alone, applied on top of the engine-wide <see cref="SpeedLimiter"/>.
    /// </param>
    public Task<DownloadResult> RunAsync(
        DownloadState state,
        IProgress<DownloadProgress>? progress = null,
        SpeedLimiter? speedLimiter = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        return new DownloadRun(this, state, progress, speedLimiter).ExecuteAsync(cancellationToken);
    }

    /// <summary>
    /// Cancels an unfinished download for good: deletes its partial file and its saved progress.
    /// Pause it first; while it's still running the partial file is in use and an <see cref="IOException"/>
    /// is thrown, leaving everything as it was.
    /// </summary>
    public async Task RemoveAsync(DownloadState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);

        // Saved state is just a file on disk, so never trust its path blindly: only ever delete our own
        // .part files inside our own temp folder.
        string temp = Path.GetFullPath(state.TempFilePath);
        bool isOurs = string.Equals(Path.GetDirectoryName(temp), _tempDirectory, PathComparison)
            && string.Equals(Path.GetExtension(temp), ".part", StringComparison.OrdinalIgnoreCase);
        if (isOurs && File.Exists(temp))
            File.Delete(temp); // First, so a file still in use leaves the saved progress intact.

        await Store.DeleteAsync(state.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The folder a new download is saved in: the one asked for, or the subfolder chosen for its file name.</summary>
    private static string Destination(DownloadRequest request, string fileName)
    {
        string directory = Path.GetFullPath(request.DestinationDirectory);
        string? subfolder = request.ChooseSubfolder?.Invoke(fileName)?.Trim();
        if (string.IsNullOrEmpty(subfolder))
            return directory;

        // Only ever a folder directly inside the one asked for, whatever the rule says.
        if (FileNameResolver.Sanitize(subfolder) != subfolder)
            throw new ArgumentException($"\"{subfolder}\" can't be used as a folder name.", nameof(request));
        return Path.Combine(directory, subfolder);
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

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
