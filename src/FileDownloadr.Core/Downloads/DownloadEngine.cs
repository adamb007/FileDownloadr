using FileDownloadr.Core.Files;
using FileDownloadr.Core.Http;
using FileDownloadr.Core.Storage;
using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Dash;
using FileDownloadr.Core.Streams.Hls;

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

    /// <summary>
    /// Checks the link and saves a new download. A file is checked on the server (size, name, resuming) and split into
    /// segments. A stream (an HLS playlist: a <c>.m3u8</c> link, or one the server says is a playlist; or a DASH manifest: an
    /// <c>.mpd</c> link, or one the server calls <c>application/dash+xml</c>) has its playlist or manifest
    /// read and checked for protection, its quality chosen (see <see cref="DownloadRequest.ChooseStreamQuality"/>) and is
    /// named for the container its codecs need (<c>.mp4</c>, <c>.webm</c> or <c>.mkv</c>); one that is protected, or can't be
    /// saved, is refused here, before anything is downloaded.
    /// </summary>
    public async Task<DownloadState> CreateAsync(DownloadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Url.IsAbsoluteUri || (request.Url.Scheme != Uri.UriSchemeHttp && request.Url.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Only absolute http:// and https:// URLs are supported.", nameof(request));

        var headers = request.Headers is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(request.Headers);

        if (HlsLinks.IsPlaylistLink(request.Url))
            return await CreateStreamAsync(request, headers, cancellationToken).ConfigureAwait(false);
        if (DashLinks.IsManifestLink(request.Url))
            return await CreateDashStreamAsync(request, headers, cancellationToken).ConfigureAwait(false);

        var info = await ProbeAsync(request.Url, headers, cancellationToken).ConfigureAwait(false);
        if (HlsLinks.IsPlaylistType(info.ContentType))
            return await CreateStreamAsync(request, headers, cancellationToken).ConfigureAwait(false);
        if (DashLinks.IsManifestType(info.ContentType))
            return await CreateDashStreamAsync(request, headers, cancellationToken).ConfigureAwait(false);

        var state = await NewStateAsync(request, headers, FileNameResolver.Resolve(info, request.FileName), cancellationToken)
            .ConfigureAwait(false);
        ApplyResourceInfo(state, info);

        await Store.SaveAsync(state, cancellationToken).ConfigureAwait(false);
        return state;
    }

    private async Task<DownloadState> CreateStreamAsync(
        DownloadRequest request, Dictionary<string, string> headers, CancellationToken cancellationToken)
    {
        var downloader = new HlsDownloader(this, headers, request.MaxConnections);
        var plan = await downloader.PlanAsync(request.Url, request.ChooseStreamQuality, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        string extension = plan.Container.FileExtension();
        if (request.StreamOutput == StreamOutput.Original)
            extension = await downloader.OriginalExtensionAsync(plan, cancellationToken).ConfigureAwait(false);
        else
            StreamRemuxer.EnsureCanSave(plan);

        string fileName = FileNameResolver.ForStream(request.Url, request.FileName, extension);
        var state = await NewStateAsync(request, headers, fileName, cancellationToken).ConfigureAwait(false);
        state.ContentType = StreamContentType(extension);
        state.Stream = new StreamDownload
        {
            Output = request.StreamOutput,
            SubtitleOutput = request.Subtitles,
            Subtitles = request.Subtitles == Streams.Subtitles.SubtitleOutput.None ? [] : [.. plan.Subtitles],
            Playlist = plan.Playlist,
            AudioPlaylist = plan.AudioPlaylist,
            Height = plan.Variant?.Height,
            FrameRate = plan.Variant?.FrameRate,
            AudioOnly = plan.Variant is { HasVideo: false },
        };

        await Store.SaveAsync(state, cancellationToken).ConfigureAwait(false);
        return state;
    }

    /// <summary>The content type of a stream saved with this extension.</summary>
    internal static string StreamContentType(string extension) => extension.ToLowerInvariant() switch
    {
        ".ts" => "video/mp2t",
        ".m4a" => "audio/mp4",
        ".webm" => "video/webm",
        ".mkv" => "video/x-matroska",
        ".aac" => "audio/aac",
        ".mp3" => "audio/mpeg",
        ".ac3" => "audio/ac3",
        ".eac3" => "audio/eac3",
        _ => "video/mp4",
    };

    /// <summary>
    /// A DASH stream (a <c>.mpd</c> link, or one the server says is a manifest): its manifest read and checked for
    /// protection, its quality chosen, refused here if it can't be saved.
    /// </summary>
    private async Task<DownloadState> CreateDashStreamAsync(
        DownloadRequest request, Dictionary<string, string> headers, CancellationToken cancellationToken)
    {
        var downloader = new DashDownloader(this, headers, request.MaxConnections) { Clock = StreamClock };
        var plan = await downloader.PlanAsync(request.Url, request.ChooseStreamQuality, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        string extension = plan.Container.FileExtension();
        if (request.StreamOutput == StreamOutput.Original)
            extension = plan.OriginalExtension;
        else
            StreamRemuxer.EnsureCanSave(plan.Container, plan.Codecs);

        string fileName = FileNameResolver.ForStream(request.Url, request.FileName, extension);
        var state = await NewStateAsync(request, headers, fileName, cancellationToken).ConfigureAwait(false);
        state.ContentType = StreamContentType(extension);
        state.Stream = new StreamDownload
        {
            Format = StreamFormat.Dash,
            Output = request.StreamOutput,
            SubtitleOutput = request.Subtitles,
            Subtitles = request.Subtitles == Streams.Subtitles.SubtitleOutput.None ? [] : [.. plan.Subtitles],
            Playlist = plan.Manifest,
            Representation = plan.Main,
            AudioRepresentation = plan.Audio,
            Height = plan.Quality?.Height,
            FrameRate = plan.Quality?.FrameRate,
            AudioOnly = plan.Quality is { HasVideo: false },
            IsLive = plan.IsLive,
        };

        await Store.SaveAsync(state, cancellationToken).ConfigureAwait(false);
        return state;
    }

    /// <summary>A new download's state: where it goes (asking about a name already taken) and its temporary file.</summary>
    private async Task<DownloadState> NewStateAsync(
        DownloadRequest request, Dictionary<string, string> headers, string fileName, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        string destination = Destination(request, fileName);
        string path = Path.Combine(destination, fileName);
        bool replace = request.WhenFileExists is { } ask && File.Exists(path)
            && await ask(path, cancellationToken).ConfigureAwait(false) == FileExistsAction.Replace;

        Directory.CreateDirectory(_tempDirectory);
        return new DownloadState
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
        CancellationToken cancellationToken = default) =>
        RunAsync(state, progress, speedLimiter, CancellationToken.None, cancellationToken);

    /// <summary>
    /// Starts or resumes a download and runs it to completion, as above. For a live stream, cancelling
    /// <paramref name="stopRecording"/> stops recording it and saves what has been recorded (it is saved, so a paused
    /// recording that runs again is saved rather than recorded further).
    /// </summary>
    public Task<DownloadResult> RunAsync(
        DownloadState state,
        IProgress<DownloadProgress>? progress,
        SpeedLimiter? speedLimiter,
        CancellationToken stopRecording,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.Stream is not null
            ? new StreamRun(this, state, progress, speedLimiter).ExecuteAsync(stopRecording, cancellationToken)
            : new DownloadRun(this, state, progress, speedLimiter).ExecuteAsync(cancellationToken);
    }

    /// <summary>
    /// Cancels an unfinished download for good: deletes its partial file (and a stream's saved pieces) and its saved
    /// progress. Pause it first; while it's still running the partial file is in use and an <see cref="IOException"/>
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
        if (isOurs)
        {
            // First, so a file still in use leaves the saved progress intact.
            if (File.Exists(temp))
                File.Delete(temp);
            File.Delete(temp + ".samples"); // A stream's, if joining was cut short.
            File.Delete(temp + StreamJoiner.AudioSuffix);
        }

        if (state.Stream is not null && Directory.Exists(StreamFolder(state.Id)))
            Directory.Delete(StreamFolder(state.Id), recursive: true);

        await Store.DeleteAsync(state.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Where a stream download keeps its pieces until they are joined: a folder named after its id in the temp folder
    /// (never a path from saved state).
    /// </summary>
    internal string StreamFolder(Guid id) => Path.Combine(_tempDirectory, "streams", id.ToString("N"));

    /// <summary>How long to wait between reloads of a live playlist; by default its target duration (tests shorten it).</summary>
    internal TimeSpan? StreamReloadInterval { get; init; }

    /// <summary>The clock live DASH pieces are worked out by (tests use their own).</summary>
    internal TimeProvider StreamClock { get; init; } = TimeProvider.System;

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
