using System.Collections.Concurrent;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Queue;
using FileDownloadr.Core.Storage;
using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Hls;
using FileDownloadr.Core.Streams.Mp4;
using FileDownloadr.Core.Tests.Infrastructure;
using FileDownloadr.Core.Tests.Streams.Remux;

namespace FileDownloadr.Core.Tests.Queue;

/// <summary>Stream links (HLS) in the download queue: added, chosen, paused, recorded, saved as one MP4.</summary>
public sealed class StreamQueueTests : IAsyncLifetime
{
    private readonly FakeStreamServer _server = new();
    private readonly TestDirectory _root = new();
    private readonly HttpClient _http;
    private readonly DownloadDatabase _database;
    private readonly DownloadEngine _engine;
    private readonly ConcurrentQueue<DownloadItem> _changes = new();
    private DownloadManager? _manager;

    public StreamQueueTests()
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

    private static Mp4Inspector.File ReadMp4(string path) => Mp4Inspector.Read(File.ReadAllBytes(path));

    private static (int Video, int Audio) Samples(Mp4Inspector.File mp4) =>
        (mp4.Tracks.Single(t => t.Handler == "vide").Samples.Count, mp4.Tracks.Single(t => t.Handler == "soun").Samples.Count);

    /// <summary>Pieces saved in the download's work folder so far, by sequence number.</summary>
    private int[] Saved(Guid id)
    {
        string folder = Path.Combine(_engine.StreamFolder(id), "main");
        return Directory.Exists(folder)
            ? [.. Directory.GetFiles(folder, "*.seg").Select(p => int.Parse(Path.GetFileNameWithoutExtension(p), System.Globalization.CultureInfo.InvariantCulture)).Order()]
            : [];
    }

    /// <summary>Segments listed for joining so far (those a resumed recording keeps).</summary>
    private int Listed(Guid id)
    {
        return Wait.LinesIn(Path.Combine(_engine.StreamFolder(id), "main", "segments.txt"));
    }

    [Fact]
    public async Task AHevcStreamLink_IsSavedAsOneMp4_WithAnHvc1Entry()
    {
        _server.Add("/hevc/master.m3u8", SampleStream.Master((360, 800_000, SampleStream.HevcAac)));
        SampleStream.Serve(_server, "/hevc/360p/", 3, hevc: true);

        var added = await AddAsync("/hevc/master.m3u8");

        Assert.Equal("hevc.mp4", added.FileName);
        var done = await FinishedAsync(added.Id);
        var mp4 = ReadMp4(done.FinalPath!);
        Assert.Equal((3 * SampleStream.FramesPerSegment, 3 * SampleStream.AudioFramesPerSegment), Samples(mp4));
        var video = mp4.Tracks.Single(t => t.Handler == "vide");
        Assert.Equal(["hvc1"], video.EntryTypes);
        Assert.Contains("hvcC"u8.ToArray(), Enumerable.Range(0, video.Entries[0].Length - 4).Select(i => video.Entries[0][i..(i + 4)]), new BytesComparer());
    }

    private sealed class BytesComparer : IEqualityComparer<byte[]>
    {
        public bool Equals(byte[]? x, byte[]? y) => x.AsSpan().SequenceEqual(y);

        public int GetHashCode(byte[] obj) => obj.Length;
    }

    [Fact]
    public async Task AStreamLink_IsSavedAsOneMp4_InTheBestQuality()
    {
        _server.Add("/show/master.m3u8", SampleStream.Master((360, 800_000, SampleStream.H264Aac), (1080, 5_000_000, SampleStream.H264Aac)));
        SampleStream.Serve(_server, "/show/1080p/", 4);

        var added = await AddAsync("/show/master.m3u8");

        Assert.Equal("show.mp4", added.FileName);
        Assert.Equal(1080, added.Stream!.Height);
        Assert.False(added.Stream.IsLive);
        Assert.True(added.SupportsResume);
        var done = await FinishedAsync(added.Id);

        string path = Path.Combine(Downloads, "show.mp4");
        Assert.Equal(path, done.FinalPath);
        var mp4 = ReadMp4(path);
        Assert.Equal(["ftyp", "moov", "mdat"], mp4.TopLevel);
        Assert.Equal((4 * SampleStream.FramesPerSegment, 4 * SampleStream.AudioFramesPerSegment), Samples(mp4));
        Assert.Equal(new FileInfo(path).Length, done.TotalBytes);
        Assert.Equal(new FileInfo(path).Length, done.DownloadedBytes);
        Assert.Null(done.Stream!.Stage);
        Assert.Empty(Directory.GetFiles(Temp, "*", SearchOption.AllDirectories)); // Pieces and joined file are gone.
        Assert.Null(await _database.States.LoadAsync(added.Id));
        Assert.Equal(path, Assert.Single(await _database.History.LoadAsync()).FinalPath);
        Assert.DoesNotContain("/show/360p/index.m3u8", _server.Requested);
        Assert.All(Enumerable.Range(0, 4), n => Assert.Equal(1, _server.Count($"/show/1080p/{n}.ts")));

        // While running, the list was told it was downloading, with a size worked out as it went.
        var running = _changes.Where(c => c.Id == added.Id && c.Status == DownloadStatus.Downloading && c.Stream?.Stage is not null).ToList();
        Assert.Contains(running, c => c.Stream!.Stage == StreamStage.Downloading);
        Assert.All(running.Where(c => c.Stream!.Stage == StreamStage.Downloading && c.TotalBytes is not null),
            c => Assert.InRange(c.DownloadedBytes, 0, c.TotalBytes!.Value));
    }

    [Fact]
    public async Task TheQualityChosen_IsTheOneSaved_FromThoseThatCanBeSaved()
    {
        _server.Add("/show/master.m3u8", SampleStream.Master(
            (360, 800_000, SampleStream.H264Aac), (2160, 20_000_000, "dvh1.05.06,opus"), (1080, 5_000_000, SampleStream.H264Aac),
            (1440, 9_000_000, "vp09.00.50.08,opus")));
        SampleStream.Serve(_server, "/show/360p/", 3);
        IReadOnlyList<StreamQuality>? offered = null;

        var added = await AddAsync("/show/master.m3u8", choose: (variants, _) =>
        {
            offered = variants;
            return Task.FromResult(variants.Single(v => v.Height == 360));
        });
        var done = await FinishedAsync(added.Id);

        Assert.Equal([1440, 1080, 360], offered!.Select(v => v.Height)); // Best first; Dolby Vision with Opus can't be saved.
        Assert.Equal(360, done.Stream!.Height);
        Assert.Equal(3 * SampleStream.FramesPerSegment, Samples(ReadMp4(done.FinalPath!)).Video);
        Assert.DoesNotContain("/show/1080p/index.m3u8", _server.Requested);
    }

    [Fact]
    public async Task NotChoosingAQuality_AddsNothing()
    {
        _server.Add("/show/master.m3u8", SampleStream.Master((360, 800_000, SampleStream.H264Aac), (1080, 5_000_000, SampleStream.H264Aac)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AddAsync("/show/master.m3u8", choose: (_, _) => throw new OperationCanceledException()));

        Assert.Empty(Manager.Downloads);
        Assert.Empty(await _database.States.LoadAllAsync());
    }

    [Fact]
    public async Task ALinkTheServerSaysIsAPlaylist_IsSavedAsAStream()
    {
        _server.Add("/watch/play", SampleStream.Playlist(Enumerable.Range(0, 2)));
        _server.ContentTypes["/watch/play"] = "application/vnd.apple.mpegurl";
        SampleStream.AddSegments(_server, "/watch/", 2);

        var added = await AddAsync("/watch/play");
        var done = await FinishedAsync(added.Id);

        Assert.Equal("play.mp4", added.FileName);
        Assert.Null(added.Stream!.Height); // A media playlist doesn't say.
        Assert.Equal(2 * SampleStream.FramesPerSegment, Samples(ReadMp4(done.FinalPath!)).Video);
    }

    [Fact]
    public async Task APlainM3uList_IsSavedAsAFile()
    {
        byte[] list = "#EXTM3U\n#EXTINF:-1,Radio\nhttps://radio.example.test/live\n"u8.ToArray();
        _server.Add("/radio/station.m3u", list);
        _server.ContentTypes["/radio/station.m3u"] = "audio/x-mpegurl";

        var added = await AddAsync("/radio/station.m3u");
        var done = await FinishedAsync(added.Id);

        Assert.Null(added.Stream);
        Assert.Equal(list, await File.ReadAllBytesAsync(done.FinalPath!));
    }

    [Fact]
    public async Task AProtectedStream_IsRefusedWhenAdded_BeforeAnythingIsFetched()
    {
        _server.Add("/drm/index.m3u8",
            "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"skd://key\",KEYFORMAT=\"com.apple.streamingkeydelivery\"\n#EXTINF:1,\n0.ts\n#EXT-X-ENDLIST\n");

        var refused = await Assert.ThrowsAsync<ContentProtectedException>(() => AddAsync("/drm/index.m3u8"));

        Assert.Equal(ContentProtectedException.ProtectedMessage, refused.Message);
        Assert.Empty(Manager.Downloads);
        Assert.Empty(await _database.States.LoadAllAsync());
        Assert.Equal(["/drm/index.m3u8"], _server.Requested);
    }

    [Fact]
    public async Task AVp9AndOpusQuality_IsOffered_AndSavedAsWebM()
    {
        _server.Add("/show/master.m3u8", SampleStream.Master((1080, 5_000_000, SampleStream.H264Aac), (2160, 20_000_000, "vp09.00.50.08,opus")));
        ServeVp9(_server, "/show/2160p/", 3);
        IReadOnlyList<StreamQuality>? offered = null;

        var added = await AddAsync("/show/master.m3u8", choose: (variants, _) =>
        {
            offered = variants;
            return Task.FromResult(variants[0]);
        });

        Assert.Equal([2160, 1080], offered!.Select(v => v.Height));
        Assert.Equal("show.webm", added.FileName);
        var done = await FinishedAsync(added.Id);

        string path = Path.Combine(Downloads, "show.webm");
        Assert.Equal(path, done.FinalPath);
        var webm = MatroskaInspector.Read(await File.ReadAllBytesAsync(path));
        Assert.Equal("webm", webm.DocType);
        Assert.Equal(["V_VP9", "A_OPUS"], webm.Tracks.Select(t => t.CodecId));
        Assert.Equal((3 * Vp9FramesPerSegment, 3 * OpusFramesPerSegment), (webm.BlocksOf(1).Count, webm.BlocksOf(2).Count));
        Assert.Equal(path, Assert.Single(await _database.History.LoadAsync()).FinalPath);
        Assert.Empty(Directory.GetFiles(Temp, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The user agreed to replace play.mp4, not play.webm.
    public async Task AStreamWhoseCodecsTheListDidntGive_IsNamedForTheFileWritten(bool replace)
    {
        ServeVp9(_server, "/watch/", 2);
        Directory.CreateDirectory(Downloads);
        await File.WriteAllTextAsync(Path.Combine(Downloads, "watch.mp4"), "already here");
        await File.WriteAllTextAsync(Path.Combine(Downloads, "watch.webm"), "also here");

        var added = await Manager.AddAsync(new DownloadRequest
        {
            Url = FakeStreamServer.Url("/watch/index.m3u8"),
            DestinationDirectory = Downloads,
            WhenFileExists = (_, _) => Task.FromResult(replace ? FileExistsAction.Replace : FileExistsAction.Rename),
        });
        Assert.Equal("watch.mp4", added.FileName); // A media playlist doesn't say: MP4 is the usual case.
        var done = await FinishedAsync(added.Id);

        Assert.Equal(Path.Combine(Downloads, "watch (1).webm"), done.FinalPath);
        Assert.Equal("webm", MatroskaInspector.Read(await File.ReadAllBytesAsync(done.FinalPath!)).DocType);
        Assert.Equal("already here", await File.ReadAllTextAsync(Path.Combine(Downloads, "watch.mp4")));
        Assert.Equal("also here", await File.ReadAllTextAsync(Path.Combine(Downloads, "watch.webm")));
    }

    [Fact]
    public async Task AStreamThatCantBeSaved_IsRefusedWhenAdded()
    {
        _server.Add("/dv/master.m3u8", SampleStream.Master((1080, 5_000_000, "dvh1.05.06,opus")));

        var refused = await Assert.ThrowsAsync<StreamFormatException>(() => AddAsync("/dv/master.m3u8"));

        Assert.Contains("Dolby Vision", refused.Message);
        Assert.Empty(Manager.Downloads);
        Assert.DoesNotContain("/dv/1080p/index.m3u8", _server.Requested);
    }

    private const int Vp9FramesPerSegment = 5;
    private const int OpusFramesPerSegment = 10;

    /// <summary>Serves a VP9 and Opus stream in fragmented MP4 (index.m3u8, init.mp4 and {n}.m4s), 0.2 seconds a segment.</summary>
    private static void ServeVp9(FakeStreamServer server, string folder, int count)
    {
        server.Add(folder + "init.mp4", Fmp4Builder.Init(1000,
            new Fmp4Builder.Track(1, "vide", 90000, CodecEntries.Vp9()),
            new Fmp4Builder.Track(2, "soun", 48000, CodecEntries.Opus()) { Edits = [(0, 312)] }));
        var playlist = new System.Text.StringBuilder("#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"init.mp4\"\n");
        for (int n = 0; n < count; n++)
        {
            server.Add($"{folder}{n}.m4s", Fmp4Builder.Segment(
                new Fmp4Builder.Fragment(1, (ulong)(n * Vp9FramesPerSegment * 3600), Fmp4Builder.Samples(Vp9FramesPerSegment, 200, 3600, seed: n, everyFrameSync: false)),
                new Fmp4Builder.Fragment(2, (ulong)(n * OpusFramesPerSegment * 960), Fmp4Builder.Samples(OpusFramesPerSegment, 40, 960, seed: 100 + n))));
            playlist.Append($"#EXTINF:0.2,\n{n}.m4s\n");
        }

        server.Add(folder + "index.m3u8", playlist.Append("#EXT-X-ENDLIST\n").ToString());
    }

    [Fact]
    public async Task PausingAndResuming_FetchesOnlyWhatIsMissing()
    {
        SampleStream.Serve(_server, "/long/", 12);
        _server.Delay = path => path.EndsWith(".ts", StringComparison.Ordinal) ? TimeSpan.FromMilliseconds(30) : TimeSpan.Zero;

        var added = await AddAsync("/long/index.m3u8", connections: 2);
        await Wait.UntilAsync(() => Saved(added.Id).Length >= 4);
        await Manager.PauseAsync(added.Id);
        int[] before = Saved(added.Id);
        var paused = Manager.Find(added.Id)!;
        await Manager.ResumeAsync(added.Id);
        var done = await FinishedAsync(added.Id);

        Assert.Equal(DownloadStatus.Paused, paused.Status);
        Assert.True(paused.SupportsResume);
        Assert.InRange(paused.Fraction!.Value, 0.2, 0.99);
        Assert.All(before, n => Assert.Equal(1, _server.Count($"/long/{n}.ts"))); // Saved pieces aren't fetched again.
        Assert.Equal((12 * SampleStream.FramesPerSegment, 12 * SampleStream.AudioFramesPerSegment), Samples(ReadMp4(done.FinalPath!)));
    }

    /// <summary>
    /// A live playlist showing three segments, moving on one each time it is fetched (plus <paramref name="jump"/>, to
    /// stand for time passing while nothing fetches it), and never ending.
    /// </summary>
    private void AddLive(string folder, Func<int>? jump = null)
    {
        int reloads = -1;
        _server.Add(folder + "index.m3u8", () =>
        {
            int first = Interlocked.Increment(ref reloads) + (jump?.Invoke() ?? 0);
            return SampleStream.Playlist(Enumerable.Range(first, 3), ended: false);
        });
        SampleStream.AddSegments(_server, folder, 300);
    }

    [Fact]
    public async Task ALiveStream_IsRecorded_UntilRecordingIsStopped_ThenSaved()
    {
        AddLive("/live/");

        var added = await AddAsync("/live/index.m3u8");
        await Wait.UntilAsync(() => Listed(added.Id) >= 5);
        var recording = Manager.Find(added.Id)!;
        await Manager.StopRecordingAsync(added.Id);
        var done = await FinishedAsync(added.Id);

        Assert.Equal(StreamStage.Recording, recording.Stream!.Stage);
        Assert.True(recording.Stream.IsLive);
        Assert.Null(recording.TotalBytes); // There's no knowing how big a recording will be.
        Assert.True(done.Stream!.IsLive);
        Assert.True(done.Stream.RecordingStopped);
        var (video, audio) = Samples(ReadMp4(done.FinalPath!));
        Assert.True(video >= 5 * SampleStream.FramesPerSegment, $"{video} pictures");
        Assert.Equal(video / SampleStream.FramesPerSegment * SampleStream.AudioFramesPerSegment, audio);
        Assert.Contains(_changes, c => c.Id == added.Id && c.Stream?.Stage == StreamStage.Joining);
    }

    [Fact]
    public async Task APausedRecording_KeepsWhatItRecorded_ThoughThePlaylistHasMovedOn()
    {
        int jump = 0;
        AddLive("/live/", () => Volatile.Read(ref jump));

        var added = await AddAsync("/live/index.m3u8");
        await Wait.UntilAsync(() => Listed(added.Id) >= 4);
        await Manager.PauseAsync(added.Id);
        int listed = Listed(added.Id);
        int[] before = Saved(added.Id);
        Volatile.Write(ref jump, 100); // Time passes: the playlist no longer lists anything recorded so far.

        await Manager.StopRecordingAsync(added.Id); // Put back in the queue, to save what it has, and what is listed now.
        var done = await FinishedAsync(added.Id);

        Assert.True(before.Max() < 100);
        int video = Samples(ReadMp4(done.FinalPath!)).Video;
        Assert.True(video >= (listed + 3) * SampleStream.FramesPerSegment, $"{video} pictures from {listed} listed before pausing");
        Assert.True(Manager.Find(added.Id)!.Stream!.RecordingStopped);
    }

    [Fact]
    public async Task AStreamAddedPaused_CarriesOn_AfterARestart()
    {
        _server.Add("/show/master.m3u8", SampleStream.Master((360, 800_000, SampleStream.H264Aac), (720, 3_000_000, SampleStream.H264Aac)));
        SampleStream.Serve(_server, "/show/720p/", 3);

        var added = await AddAsync("/show/master.m3u8", start: false);
        await Manager.DisposeAsync();
        _manager = await StartAsync();
        var loaded = Assert.Single(Manager.Downloads);
        await Manager.ResumeAsync(added.Id);
        var done = await FinishedAsync(added.Id);

        Assert.Equal((DownloadStatus.Paused, 720, true), (loaded.Status, loaded.Stream!.Height, loaded.SupportsResume));
        Assert.Equal(3 * SampleStream.FramesPerSegment, Samples(ReadMp4(done.FinalPath!)).Video);
        Assert.Equal(1, _server.Count("/show/master.m3u8")); // The quality was chosen once, when it was added.
    }

    [Fact]
    public async Task RemovingAStream_DeletesItsPieces()
    {
        SampleStream.Serve(_server, "/long/", 12);
        _server.Delay = path => path.EndsWith(".ts", StringComparison.Ordinal) ? TimeSpan.FromMilliseconds(30) : TimeSpan.Zero;

        var added = await AddAsync("/long/index.m3u8", connections: 1);
        await Wait.UntilAsync(() => Saved(added.Id).Length >= 2);
        await Manager.RemoveAsync(added.Id);

        Assert.Empty(Manager.Downloads);
        Assert.False(Directory.Exists(_engine.StreamFolder(added.Id)));
        Assert.Empty(Directory.GetFiles(Temp, "*", SearchOption.AllDirectories));
        Assert.Null(await _database.States.LoadAsync(added.Id));
        Assert.False(Directory.Exists(Downloads) && Directory.EnumerateFileSystemEntries(Downloads).Any());
    }

    [Fact]
    public async Task AStreamThatFails_SaysWhy_AndKeepsItsPiecesForRetrying()
    {
        SampleStream.Serve(_server, "/broken/", 4);
        _server.Fail = path => path == "/broken/2.ts" ? System.Net.HttpStatusCode.Forbidden : null;

        var added = await AddAsync("/broken/index.m3u8", connections: 1);
        await Wait.UntilAsync(() => Manager.Find(added.Id)?.Status == DownloadStatus.Failed);
        var failed = Manager.Find(added.Id)!;
        _server.Fail = null;
        await Manager.ResumeAsync(added.Id);
        var done = await FinishedAsync(added.Id);

        Assert.Contains("403", failed.Error);
        Assert.Equal(1, _server.Count("/broken/0.ts"));
        Assert.Equal(4 * SampleStream.FramesPerSegment, Samples(ReadMp4(done.FinalPath!)).Video);
    }

    [Fact]
    public async Task StopRecording_DoesNothing_ForAStreamThatIsntLive_OrAFile()
    {
        SampleStream.Serve(_server, "/vod/", 2);
        _server.Add("/files/a.bin", TestData.RandomBytes(1000));
        var paused = await AddAsync("/vod/index.m3u8", start: false);
        var file = await AddAsync("/files/a.bin", start: false);

        await Manager.StopRecordingAsync(paused.Id);
        await Manager.StopRecordingAsync(file.Id);

        Assert.Equal((DownloadStatus.Paused, false), (Manager.Find(paused.Id)!.Status, Manager.Find(paused.Id)!.Stream!.RecordingStopped));
        Assert.Equal(DownloadStatus.Paused, Manager.Find(file.Id)!.Status);
        await Manager.ResumeAsync(paused.Id);
        await FinishedAsync(paused.Id);
        await Manager.StopRecordingAsync(paused.Id);
        Assert.False(Manager.Find(paused.Id)!.Stream!.RecordingStopped);
    }
}
