using System.Collections.Concurrent;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Queue;
using FileDownloadr.Core.Storage;
using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Tests.Infrastructure;
using FileDownloadr.Core.Tests.Streams.Remux;
using static FileDownloadr.Core.Tests.Streams.Dash.SampleDash;

namespace FileDownloadr.Core.Tests.Queue;

/// <summary>DASH links in the download queue: added, chosen, paused, recorded, saved as one MP4.</summary>
public sealed class DashQueueTests : IAsyncLifetime
{
    private static readonly DateTimeOffset LiveStart = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeStreamServer _server = new();
    private readonly TestDirectory _root = new();
    private readonly HttpClient _http;
    private readonly DownloadDatabase _database;
    private readonly DownloadEngine _engine;
    private readonly ConcurrentQueue<DownloadItem> _changes = new();
    private DownloadManager? _manager;

    public DashQueueTests()
    {
        _http = new HttpClient(_server);
        _database = new DownloadDatabase(_root.Combine("data", "downloads.db"));
        _engine = new DownloadEngine(_http, _database.States, Temp, EngineHarness.FastOptions)
        {
            StreamReloadInterval = TimeSpan.FromMilliseconds(20),
        };
    }

    private string Downloads => _root.Combine("downloads");

    private string Temp => _root.Combine("temp");

    private DownloadManager Manager => _manager!;

    public async Task InitializeAsync() => _manager = await StartAsync();

    public async Task DisposeAsync()
    {
        if (_manager is not null)
            await _manager.DisposeAsync();
        _http.Dispose();
        _root.Dispose();
    }

    private async Task<DownloadManager> StartAsync()
    {
        var manager = await DownloadManager.LoadAsync(_engine, _database.History);
        manager.DownloadChanged += (_, item) => _changes.Enqueue(item);
        manager.Start();
        return manager;
    }

    private Task<DownloadItem> AddAsync(string path, bool start = true, int connections = 4,
        Func<IReadOnlyList<StreamQuality>, CancellationToken, Task<StreamQuality>>? choose = null) =>
        Manager.AddAsync(new DownloadRequest
        {
            Url = FakeStreamServer.Url(path),
            DestinationDirectory = Downloads,
            MaxConnections = connections,
            ChooseStreamQuality = choose,
        }, start);

    private async Task<DownloadItem> FinishedAsync(Guid id)
    {
        await Wait.UntilAsync(() => Manager.Find(id)?.Status is DownloadStatus.Completed or DownloadStatus.Failed);
        var item = Manager.Find(id)!;
        Assert.True(item.Status == DownloadStatus.Completed, item.Error);
        return item;
    }

    private static (int Video, int Audio) Samples(string path)
    {
        var mp4 = Mp4Inspector.Read(File.ReadAllBytes(path));
        return (mp4.Tracks.Single(t => t.Handler == "vide").Samples.Count, mp4.Tracks.Single(t => t.Handler == "soun").Samples.Count);
    }

    /// <summary>Pieces saved in the download's work folder so far.</summary>
    private int Saved(Guid id)
    {
        string folder = Path.Combine(_engine.StreamFolder(id), "main");
        return Directory.Exists(folder) ? Directory.GetFiles(folder, "0*.seg").Length : 0;
    }

    private int Listed(Guid id)
    {
        string list = Path.Combine(_engine.StreamFolder(id), "main", "segments.txt");
        return File.Exists(list) ? File.ReadAllLines(list).Length : 0;
    }

    [Fact]
    public async Task AnMpdLink_IsSavedAsOneMp4_InTheBestQuality()
    {
        Serve(_server, "/show/", 4, ("v360", 360, 800_000, H264), ("v1080", 1080, 5_000_000, H264));

        var added = await AddAsync("/show/manifest.mpd");

        Assert.Equal("show.mp4", added.FileName);
        Assert.Equal((1080, false, false), (added.Stream!.Height, added.Stream.IsLive, added.Stream.AudioOnly));
        Assert.True(added.SupportsResume);
        var done = await FinishedAsync(added.Id);

        string path = Path.Combine(Downloads, "show.mp4");
        Assert.Equal(path, done.FinalPath);
        Assert.Equal((4 * FramesPerPiece, 4 * AudioFramesPerPiece), Samples(path));
        Assert.Equal(["ftyp", "moov", "mdat"], Mp4Inspector.Read(File.ReadAllBytes(path)).TopLevel);
        Assert.Equal(new FileInfo(path).Length, done.TotalBytes);
        Assert.Empty(Directory.GetFiles(Temp, "*", SearchOption.AllDirectories));
        Assert.Null(await _database.States.LoadAsync(added.Id));
        Assert.Equal(path, Assert.Single(await _database.History.LoadAsync()).FinalPath);
        Assert.DoesNotContain(_server.Requested, p => p.StartsWith("/show/v360/", StringComparison.Ordinal));
        Assert.All(Enumerable.Range(1, 4), n => Assert.Equal(1, _server.Count($"/show/v1080/{n}.m4s")));
        Assert.Contains(_changes, c => c.Id == added.Id && c.Stream?.Stage == StreamStage.Downloading);
        Assert.Contains(_changes, c => c.Id == added.Id && c.Stream?.Stage == StreamStage.Joining);
    }

    [Fact]
    public async Task TheQualityChosen_IsTheOneSaved()
    {
        Serve(_server, "/show/", 3, ("v360", 360, 800_000, H264), ("v720", 720, 3_000_000, H264), ("v1080", 1080, 5_000_000, H264));
        IReadOnlyList<StreamQuality>? offered = null;

        var added = await AddAsync("/show/manifest.mpd", choose: (qualities, _) =>
        {
            offered = qualities;
            return Task.FromResult(qualities.Single(q => q.Height == 720));
        });
        var done = await FinishedAsync(added.Id);

        Assert.Equal([1080, 720, 360], offered!.Select(q => q.Height));
        Assert.Equal([H264, Aac], offered![0].Codecs);
        Assert.Equal(720, done.Stream!.Height);
        Assert.Equal(3 * FramesPerPiece, Samples(done.FinalPath!).Video);
        Assert.DoesNotContain(_server.Requested, p => p.StartsWith("/show/v1080/", StringComparison.Ordinal) && p.EndsWith(".m4s", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NotChoosingAQuality_AddsNothing()
    {
        Serve(_server, "/show/", 2, ("v360", 360, 800_000, H264), ("v720", 720, 3_000_000, H264));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AddAsync("/show/manifest.mpd", choose: (_, _) => throw new OperationCanceledException()));

        Assert.Empty(Manager.Downloads);
        Assert.Empty(await _database.States.LoadAllAsync());
    }

    [Fact]
    public async Task ALinkTheServerSaysIsAManifest_IsSavedAsAStream()
    {
        Serve(_server, "/watch/", 2);
        _server.Add("/watch/play", Mpd(Period(NumberTemplate, ("v720", 720, 3_000_000, H264)), "type=\"static\" mediaPresentationDuration=\"PT2S\""));
        _server.ContentTypes["/watch/play"] = "application/dash+xml";

        var added = await AddAsync("/watch/play");
        var done = await FinishedAsync(added.Id);

        Assert.Equal("play.mp4", added.FileName);
        Assert.Equal(720, added.Stream!.Height);
        Assert.Equal((2 * FramesPerPiece, 2 * AudioFramesPerPiece), Samples(done.FinalPath!));
    }

    [Fact]
    public async Task AnXmlFile_IsStillSavedAsAFile()
    {
        byte[] xml = "<?xml version=\"1.0\"?><MPD/>"u8.ToArray();
        _server.Add("/files/notes.xml", xml);
        _server.ContentTypes["/files/notes.xml"] = "application/xml";

        var added = await AddAsync("/files/notes.xml");
        var done = await FinishedAsync(added.Id);

        Assert.Null(added.Stream);
        Assert.Equal(xml, await File.ReadAllBytesAsync(done.FinalPath!));
    }

    [Fact]
    public async Task AProtectedManifest_IsRefusedWhenAdded_BeforeAnythingElseIsFetched()
    {
        _server.Add("/drm/manifest.mpd", Mpd(Period(NumberTemplate, ("v720", 720, 3_000_000, H264)).Replace(
            "<AdaptationSet contentType=\"video\"",
            "<AdaptationSet xmlns:cenc=\"urn:mpeg:cenc:2013\" cenc:default_KID=\"10000000-1000-1000-1000-100000000001\" contentType=\"video\"", StringComparison.Ordinal)));

        var refused = await Assert.ThrowsAsync<ContentProtectedException>(() => AddAsync("/drm/manifest.mpd"));

        Assert.Equal(ContentProtectedException.ProtectedMessage, refused.Message);
        Assert.Empty(Manager.Downloads);
        Assert.Empty(await _database.States.LoadAllAsync());
        Assert.Equal(["/drm/manifest.mpd"], _server.Requested);
    }

    [Fact]
    public async Task PausingAndResuming_FetchesOnlyWhatIsMissing()
    {
        Serve(_server, "/long/", 12);
        _server.Delay = path => path.EndsWith(".m4s", StringComparison.Ordinal) ? TimeSpan.FromMilliseconds(30) : TimeSpan.Zero;

        var added = await AddAsync("/long/manifest.mpd", connections: 2);
        await Wait.UntilAsync(() => Saved(added.Id) >= 4);
        await Manager.PauseAsync(added.Id);
        var before = Directory.GetFiles(Path.Combine(_engine.StreamFolder(added.Id), "main"), "0*.seg")
            .Select(p => long.Parse(Path.GetFileNameWithoutExtension(p), System.Globalization.CultureInfo.InvariantCulture) / TimeSpan.TicksPerSecond + 1).ToList();
        var paused = Manager.Find(added.Id)!;
        await Manager.ResumeAsync(added.Id);
        var done = await FinishedAsync(added.Id);

        Assert.Equal(DownloadStatus.Paused, paused.Status);
        Assert.InRange(paused.Fraction!.Value, 0.1, 0.99);
        Assert.All(before, n => Assert.Equal(1, _server.Count($"/long/v720/{n}.m4s"))); // Saved pieces aren't fetched again.
        Assert.Equal((12 * FramesPerPiece, 12 * AudioFramesPerPiece), Samples(done.FinalPath!));
    }

    [Fact]
    public async Task AStreamAddedPaused_CarriesOn_AfterARestart()
    {
        Serve(_server, "/show/", 3, ("v360", 360, 800_000, H264), ("v720", 720, 3_000_000, H264));

        var added = await AddAsync("/show/manifest.mpd", start: false);
        await Manager.DisposeAsync();
        _manager = await StartAsync();
        var loaded = Assert.Single(Manager.Downloads);
        await Manager.ResumeAsync(added.Id);
        var done = await FinishedAsync(added.Id);

        Assert.Equal((DownloadStatus.Paused, 720, true), (loaded.Status, loaded.Stream!.Height, loaded.SupportsResume));
        Assert.Equal(3 * FramesPerPiece, Samples(done.FinalPath!).Video);
        Assert.Equal(2, _server.Count("/show/manifest.mpd")); // Once to choose, once to download.
        Assert.DoesNotContain(_server.Requested, p => p.StartsWith("/show/v360/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALiveStream_IsShownAsLive_RecordedUntilRecordingIsStopped_ThenSaved()
    {
        int fetches = -1;
        _server.Add("/live/manifest.mpd", () =>
        {
            int first = Interlocked.Increment(ref fetches);
            string template = $"""
                <SegmentTemplate media="$RepresentationID$/$Number$.m4s" initialization="$RepresentationID$/init.mp4" timescale="1" startNumber="{first + 1}">
                  <SegmentTimeline><S t="{first}" d="1" r="2"/></SegmentTimeline>
                </SegmentTemplate>
                """;
            return Mpd(Period(template, ("v720", 720, 3_000_000, H264)), $"""type="dynamic" availabilityStartTime="{LiveStart:yyyy-MM-ddTHH:mm:ssZ}" minimumUpdatePeriod="PT1S" """);
        });
        AddPieces(_server, "/live/v720/", 300, video: true, seed: 720);
        AddPieces(_server, "/live/audio/", 300, video: false);

        var added = await AddAsync("/live/manifest.mpd");
        Assert.True(added.Stream!.IsLive); // Known as soon as it's added.
        await Wait.UntilAsync(() => Listed(added.Id) >= 5);
        var recording = Manager.Find(added.Id)!;
        await Manager.StopRecordingAsync(added.Id);
        var done = await FinishedAsync(added.Id);

        Assert.Equal(StreamStage.Recording, recording.Stream!.Stage);
        Assert.Null(recording.TotalBytes);
        Assert.True(done.Stream!.RecordingStopped);
        var (video, audio) = Samples(done.FinalPath!);
        Assert.True(video >= 5 * FramesPerPiece, $"{video} pictures");
        Assert.Equal(video / FramesPerPiece * AudioFramesPerPiece, audio);
    }

    [Fact]
    public async Task ALiveTemplateStream_IsRecordedByTheEnginesClock()
    {
        var clock = new Streams.Dash.TestClock(LiveStart.AddMinutes(10));
        var engine = new DownloadEngine(_http, _database.States, Temp, EngineHarness.FastOptions)
        {
            StreamReloadInterval = TimeSpan.FromMilliseconds(20),
            StreamClock = clock,
        };
        _server.Add("/clock/manifest.mpd", () =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            return Mpd(Period(NumberTemplate, ("v720", 720, 3_000_000, H264)), $"""type="dynamic" availabilityStartTime="{LiveStart:yyyy-MM-ddTHH:mm:ssZ}" timeShiftBufferDepth="PT30S" """);
        });
        AddPieces(_server, "/clock/v720/", 700, video: true, seed: 720);
        AddPieces(_server, "/clock/audio/", 700, video: false);
        var state = await engine.CreateAsync(new DownloadRequest { Url = FakeStreamServer.Url("/clock/manifest.mpd"), DestinationDirectory = Downloads });
        using var stop = new CancellationTokenSource();

        var run = engine.RunAsync(state, null, null, stop.Token, CancellationToken.None);
        await Wait.UntilAsync(() => _server.Count("/clock/manifest.mpd") >= 6);
        await stop.CancelAsync();
        var result = await run;

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.True(state.Stream!.IsLive);
        var pieces = _server.Requested.Where(p => p.StartsWith("/clock/v720/", StringComparison.Ordinal) && p.EndsWith(".m4s", StringComparison.Ordinal)).ToList();
        Assert.All(pieces, p => Assert.InRange(int.Parse(Path.GetFileNameWithoutExtension(p), System.Globalization.CultureInfo.InvariantCulture), 590, 620)); // Near the live edge, ten minutes in.
        Assert.True(Samples(result.FinalPath!).Video >= 3 * FramesPerPiece);
    }

    [Fact]
    public async Task RemovingAStream_DeletesItsPieces()
    {
        Serve(_server, "/long/", 12);
        _server.Delay = path => path.EndsWith(".m4s", StringComparison.Ordinal) ? TimeSpan.FromMilliseconds(30) : TimeSpan.Zero;

        var added = await AddAsync("/long/manifest.mpd", connections: 1);
        await Wait.UntilAsync(() => Saved(added.Id) >= 2);
        await Manager.RemoveAsync(added.Id);

        Assert.Empty(Manager.Downloads);
        Assert.False(Directory.Exists(_engine.StreamFolder(added.Id)));
        Assert.Empty(Directory.GetFiles(Temp, "*", SearchOption.AllDirectories));
        Assert.Null(await _database.States.LoadAsync(added.Id));
    }

    [Fact]
    public async Task AStreamThatFails_SaysWhy_AndKeepsItsPiecesForRetrying()
    {
        Serve(_server, "/broken/", 4);
        _server.Fail = path => path == "/broken/v720/3.m4s" ? System.Net.HttpStatusCode.Forbidden : null;

        var added = await AddAsync("/broken/manifest.mpd", connections: 1);
        await Wait.UntilAsync(() => Manager.Find(added.Id)?.Status == DownloadStatus.Failed);
        var failed = Manager.Find(added.Id)!;
        _server.Fail = null;
        await Manager.ResumeAsync(added.Id);
        var done = await FinishedAsync(added.Id);

        Assert.Contains("403", failed.Error);
        Assert.Equal(1, _server.Count("/broken/v720/1.m4s"));
        Assert.Equal(4 * FramesPerPiece, Samples(done.FinalPath!).Video);
    }
    [Fact]
    public async Task SavedInItsOwnFormat_TheVideoIsAFragmentedMp4_WithItsAudioBesideIt()
    {
        Serve(_server, "/show/", 3);

        var added = await Manager.AddAsync(new DownloadRequest
        {
            Url = FakeStreamServer.Url("/show/manifest.mpd"),
            DestinationDirectory = Downloads,
            StreamOutput = StreamOutput.Original,
        });
        var done = await FinishedAsync(added.Id);

        Assert.Equal("show.mp4", added.FileName);
        Assert.Equal(Path.Combine(Downloads, "show.mp4"), done.FinalPath);
        byte[] video = [.. VideoInit(), .. Enumerable.Range(0, 3).SelectMany(n => VideoPiece(n, seed: 720))];
        byte[] audio = [.. AudioInit(), .. Enumerable.Range(0, 3).SelectMany(AudioPiece)];
        Assert.Equal(video, File.ReadAllBytes(done.FinalPath!));
        Assert.Equal(audio, File.ReadAllBytes(Path.Combine(Downloads, "show.m4a")));
        Assert.Empty(Directory.GetFiles(Temp, "*", SearchOption.AllDirectories));
    }
}
