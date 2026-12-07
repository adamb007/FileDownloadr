using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Queue;
using FileDownloadr.Core.Storage;
using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Tests.Infrastructure;
using FileDownloadr.Core.Tests.Streams.Remux;
using static FileDownloadr.Core.Tests.Streams.Remux.Fmp4Builder;

namespace FileDownloadr.Core.Tests.Queue;

/// <summary>Streams saved in their own format (<see cref="StreamOutput.Original"/>): the pieces joined as they were sent.</summary>
public sealed class StreamOutputTests : IAsyncLifetime
{
    private readonly FakeStreamServer _server = new();
    private readonly TestDirectory _root = new();
    private readonly HttpClient _http;
    private readonly DownloadDatabase _database;
    private readonly DownloadEngine _engine;
    private DownloadManager? _manager;

    public StreamOutputTests()
    {
        _http = new HttpClient(_server);
        _database = new DownloadDatabase(_root.Combine("data", "downloads.db"));
        _engine = new DownloadEngine(_http, _database.States, Temp, EngineHarness.FastOptions);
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
        manager.Start();
        return manager;
    }

    private Task<DownloadItem> AddAsync(string path, bool start = true,
        Func<string, CancellationToken, Task<FileExistsAction>>? whenFileExists = null) =>
        Manager.AddAsync(new DownloadRequest
        {
            Url = FakeStreamServer.Url(path),
            DestinationDirectory = Downloads,
            StreamOutput = StreamOutput.Original,
            WhenFileExists = whenFileExists,
        }, start);

    private async Task<DownloadItem> FinishedAsync(Guid id, DownloadManager? manager = null)
    {
        manager ??= Manager;
        await Wait.UntilAsync(() => manager.Find(id)?.Status is DownloadStatus.Completed or DownloadStatus.Failed);
        var item = manager.Find(id)!;
        Assert.True(item.Status == DownloadStatus.Completed, item.Error);
        return item;
    }

    private static byte[] Joined(int count) => [.. Enumerable.Range(0, count).SelectMany(SampleStream.Segment)];

    /// <summary>A master playlist with fragmented MP4 video, and audio in a playlist of its own.</summary>
    private (byte[] Video, byte[] Audio) ServeFragmented(string folder, int count)
    {
        byte[] videoInit = Init(1000, new Track(1, "vide", 90000, VideoEntry()));
        byte[] audioInit = Init(1000, new Track(1, "soun", 48000, AudioEntry()));
        _server.Add(folder + "master.m3u8", """
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="a",NAME="Main",DEFAULT=YES,URI="audio.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=2000000,RESOLUTION=1280x720,CODECS="avc1.64001f,mp4a.40.2",AUDIO="a"
            video.m3u8
            """);
        _server.Add(folder + "video.m3u8", Fragmented("v", count));
        _server.Add(folder + "audio.m3u8", Fragmented("a", count));
        _server.Add(folder + "v-init.mp4", videoInit);
        _server.Add(folder + "a-init.mp4", audioInit);
        var video = new List<byte>(videoInit);
        var audio = new List<byte>(audioInit);
        for (int n = 0; n < count; n++)
        {
            byte[] v = Segment(new Fragment(1, (ulong)n * 30_000, Samples(10, 300, 3000, seed: n)));
            byte[] a = Segment(new Fragment(1, (ulong)n * 15_360, Samples(15, 60, 1024, seed: 50 + n)));
            _server.Add($"{folder}v{n}.m4s", v);
            _server.Add($"{folder}a{n}.m4s", a);
            video.AddRange(v);
            audio.AddRange(a);
        }

        return ([.. video], [.. audio]);

        static string Fragmented(string prefix, int count) =>
            $"#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"{prefix}-init.mp4\"\n" +
            string.Concat(Enumerable.Range(0, count).Select(n => $"#EXTINF:0.33,\n{prefix}{n}.m4s\n")) + "#EXT-X-ENDLIST\n";
    }

    [Fact]
    public async Task AnMpegTsStream_IsSavedAsOneTsFile_ExactlyAsSent()
    {
        SampleStream.Serve(_server, "/news/", 4);

        var added = await AddAsync("/news/index.m3u8");

        Assert.Equal("news.ts", added.FileName); // Known when it is added, from the playlist.
        var done = await FinishedAsync(added.Id);
        string path = Path.Combine(Downloads, "news.ts");
        Assert.Equal(path, done.FinalPath);
        Assert.Equal(Joined(4), File.ReadAllBytes(path));
        Assert.Equal(new FileInfo(path).Length, done.TotalBytes);
        Assert.Equal(StreamOutput.Original, done.Stream!.Output);
        Assert.Single(Directory.GetFiles(Downloads));
        Assert.Empty(Directory.GetFiles(Temp, "*", SearchOption.AllDirectories));
        Assert.Equal(path, Assert.Single(await _database.History.LoadAsync()).FinalPath);
    }

    [Fact]
    public async Task FragmentedMp4WithSeparateAudio_IsSavedAsAnMp4_WithAnM4aBesideIt()
    {
        var (video, audio) = ServeFragmented("/film/", 3);

        var added = await AddAsync("/film/master.m3u8");

        Assert.Equal("film.mp4", added.FileName);
        var done = await FinishedAsync(added.Id);
        Assert.Equal(Path.Combine(Downloads, "film.mp4"), done.FinalPath);
        Assert.Equal(video, File.ReadAllBytes(done.FinalPath!));
        Assert.Equal(audio, File.ReadAllBytes(Path.Combine(Downloads, "film.m4a")));
        Assert.Equal(2, Directory.GetFiles(Downloads).Length);
        Assert.Empty(Directory.GetFiles(Temp, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task NamesAlreadyTaken_GiveBothFilesTheSameNumber()
    {
        ServeFragmented("/film/", 2);
        Directory.CreateDirectory(Downloads);
        File.WriteAllText(Path.Combine(Downloads, "film.mp4"), "mine");

        var done = await FinishedAsync((await AddAsync("/film/master.m3u8")).Id);

        Assert.Equal(Path.Combine(Downloads, "film (1).mp4"), done.FinalPath);
        Assert.True(File.Exists(Path.Combine(Downloads, "film (1).m4a")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(Downloads, "film.mp4")));
    }

    [Fact]
    public async Task APieceInAnotherFormatThanGuessed_NamesTheFile_AndAReplaceForTheGuessedNameDoesntCarryOver()
    {
        // Packed AAC audio whose links don't say so: guessed as MPEG-TS, then found to be AAC.
        var frames = Enumerable.Range(0, 2).Select(n => (byte[])[.. TsBuilder.Id3Timestamp(n * 90_000L), .. TsBuilder.Adts(TestData.RandomBytes(40, n))]).ToList();
        _server.Add("/radio/index.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\nchunk0\n#EXTINF:1,\nchunk1\n#EXT-X-ENDLIST\n");
        _server.Add("/radio/chunk0", frames[0]);
        _server.Add("/radio/chunk1", frames[1]);
        Directory.CreateDirectory(Downloads);
        File.WriteAllText(Path.Combine(Downloads, "radio.ts"), "mine");
        File.WriteAllText(Path.Combine(Downloads, "radio.aac"), "also mine");
        var asked = new List<string>();

        var added = await AddAsync("/radio/index.m3u8", whenFileExists: (path, _) =>
        {
            asked.Add(Path.GetFileName(path));
            return Task.FromResult(FileExistsAction.Replace);
        });
        var done = await FinishedAsync(added.Id);

        Assert.Equal(["radio.ts"], asked);
        Assert.Equal(Path.Combine(Downloads, "radio (1).aac"), done.FinalPath);
        Assert.Equal("radio.aac", done.FileName);
        Assert.Equal(frames.SelectMany(f => f), File.ReadAllBytes(done.FinalPath!));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(Downloads, "radio.ts")));
        Assert.Equal("also mine", File.ReadAllText(Path.Combine(Downloads, "radio.aac")));
    }

    [Fact]
    public async Task TheChoice_IsKeptAcrossARestart()
    {
        SampleStream.Serve(_server, "/news/", 3);
        var added = await AddAsync("/news/index.m3u8", start: false);
        await Manager.DisposeAsync();

        _manager = await StartAsync();
        await Manager.ResumeAsync(added.Id);
        var done = await FinishedAsync(added.Id);

        Assert.Equal(Joined(3), File.ReadAllBytes(done.FinalPath!));
        Assert.EndsWith(".ts", done.FinalPath, StringComparison.Ordinal);
    }
}
