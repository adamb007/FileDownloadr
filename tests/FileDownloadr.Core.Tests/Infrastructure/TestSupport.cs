using System.Diagnostics;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Storage;

namespace FileDownloadr.Core.Tests.Infrastructure;

/// <summary>A unique, empty folder under the system temp folder, deleted on dispose.</summary>
internal sealed class TestDirectory : IDisposable
{
    public TestDirectory()
    {
        FullPath = Path.Combine(Path.GetTempPath(), "FileDownloadr.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(FullPath);
    }

    public string FullPath { get; }

    public string Combine(params string[] parts) => Path.Combine([FullPath, .. parts]);

    public void Dispose()
    {
        try
        {
            Directory.Delete(FullPath, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort; the OS cleans the temp folder eventually.
        }
    }
}

internal static class TestData
{
    public static byte[] RandomBytes(int length, int seed = 1)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}

internal static class Wait
{
    /// <summary>How many lines a file being appended to has so far (0 if it isn't there yet or is being written just now),
    /// for waiting on a stream's segments.txt while pieces are still being saved.</summary>
    public static int LinesIn(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            int lines = 0;
            while (reader.ReadLine() is not null)
                lines++;
            return lines;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    public static async Task UntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(15);
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > limit)
                throw new TimeoutException($"Condition not met within {limit}.");
            await Task.Delay(5);
        }
    }
}

/// <summary>A clock that only moves when told to, for testing timing maths without waiting.</summary>
internal sealed class ManualClock : TimeProvider
{
    private long _ticks = TimeSpan.FromHours(1).Ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

/// <summary>Records progress reports synchronously, unlike <see cref="Progress{T}"/>.</summary>
internal sealed class ProgressLog : IProgress<DownloadProgress>
{
    private readonly List<DownloadProgress> _reports = [];

    public IReadOnlyList<DownloadProgress> Reports
    {
        get
        {
            lock (_reports)
                return [.. _reports];
        }
    }

    public void Report(DownloadProgress value)
    {
        lock (_reports)
            _reports.Add(value);
    }
}

/// <summary>A download engine wired to a <see cref="FakeFileServer"/> and its own temp folders.</summary>
internal sealed class EngineHarness : IDisposable
{
    public const string BaseUrl = "https://files.example.test/downloads/";

    /// <summary>Small buffers and short delays so tests exercise segmentation and retries quickly.</summary>
    public static readonly DownloadEngineOptions FastOptions = new()
    {
        BufferSize = 4 * 1024,
        MinSegmentSize = 32 * 1024,
        MaxRetries = 3,
        RetryBaseDelay = TimeSpan.FromMilliseconds(10),
        MaxRetryDelay = TimeSpan.FromMilliseconds(50),
        StallTimeout = TimeSpan.FromSeconds(5),
        StateSaveInterval = TimeSpan.FromMilliseconds(50),
        ProgressInterval = TimeSpan.FromMilliseconds(20),
    };

    private readonly TestDirectory _root = new();
    private readonly List<HttpClient> _clients = [];

    public EngineHarness(byte[] content, DownloadEngineOptions? options = null)
    {
        Server = new FakeFileServer(content);
        Options = options ?? FastOptions;
        Engine = CreateEngine();
    }

    public FakeFileServer Server { get; }

    /// <summary>Serves stream links (playlists and segments) at <see cref="FakeStreamServer.Host"/>; everything else goes to
    /// <see cref="Server"/>.</summary>
    public FakeStreamServer Streams { get; } = new();

    public DownloadEngineOptions Options { get; }

    public DownloadEngine Engine { get; }

    public string DownloadDirectory => _root.Combine("downloads");

    public string TempDirectory => _root.Combine("temp");

    public string DatabasePath => _root.Combine("data", "downloads.db");

    /// <summary>A fresh store over the same database, as a restarted app would have.</summary>
    public IDownloadStateStore OpenStore() => new DownloadDatabase(DatabasePath).States;

    /// <summary>A fresh history over the same database, as a restarted app would have.</summary>
    public IDownloadHistory OpenHistory() => new DownloadDatabase(DatabasePath).History;

    /// <summary>A new engine with its own HttpClient and store, as a restarted app would have.</summary>
    public DownloadEngine CreateEngine(DownloadEngineOptions? options = null)
    {
        var client = new HttpClient(new HostRouter(Server, Streams)) { Timeout = Timeout.InfiniteTimeSpan };
        _clients.Add(client);
        return new DownloadEngine(client, OpenStore(), TempDirectory, options ?? Options)
        {
            StreamReloadInterval = TimeSpan.FromMilliseconds(20),
        };
    }

    public DownloadRequest Request(
        string path = "file.bin",
        int connections = 4,
        string? fileName = null,
        IReadOnlyDictionary<string, string>? headers = null) => new()
        {
            Url = new Uri(BaseUrl + path),
            DestinationDirectory = DownloadDirectory,
            FileName = fileName,
            MaxConnections = connections,
            Headers = headers,
        };

    public Task<DownloadState> CreateAsync(
        string path = "file.bin",
        int connections = 4,
        string? fileName = null,
        IReadOnlyDictionary<string, string>? headers = null) =>
        Engine.CreateAsync(Request(path, connections, fileName, headers));

    /// <summary>
    /// Runs the download slowly and pauses it once the server has sent <paramref name="afterBytes"/> bytes.
    /// Returns the state as saved to disk, loaded through a fresh store.
    /// </summary>
    public async Task<DownloadState> RunAndPauseAsync(DownloadState state, long afterBytes)
    {
        Server.ReadDelay = TimeSpan.FromMilliseconds(5);
        using var cts = new CancellationTokenSource();
        var run = Engine.RunAsync(state, cancellationToken: cts.Token);
        await Wait.UntilAsync(() => Server.BytesServed >= afterBytes || run.IsCompleted);
        await cts.CancelAsync();
        var result = await run;
        Server.ReadDelay = TimeSpan.Zero;

        Assert.Equal(DownloadStatus.Paused, result.Status);
        var saved = await OpenStore().LoadAsync(state.Id);
        Assert.NotNull(saved);
        Assert.Equal(DownloadStatus.Paused, saved.Status);
        return saved;
    }

    public string[] DownloadedFiles() =>
        Directory.Exists(DownloadDirectory) ? Directory.GetFiles(DownloadDirectory) : [];

    public void Dispose()
    {
        foreach (var client in _clients)
            client.Dispose();
        Server.Dispose();
        _root.Dispose();
    }
}

/// <summary>Sends requests for the stream server's host to it, and the rest to the file server.</summary>
internal sealed class HostRouter(FakeFileServer files, FakeStreamServer streams) : HttpMessageHandler
{
    private readonly HttpMessageInvoker _files = new(files, disposeHandler: false);
    private readonly HttpMessageInvoker _streams = new(streams, disposeHandler: false);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        (request.RequestUri!.Host == new Uri(FakeStreamServer.Host).Host ? _streams : _files).SendAsync(request, cancellationToken);
}
