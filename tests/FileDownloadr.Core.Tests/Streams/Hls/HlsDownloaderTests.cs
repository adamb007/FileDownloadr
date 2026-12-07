using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Storage;
using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Hls;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Streams.Hls;

public sealed class HlsDownloaderTests : IDisposable
{
    private readonly FakeStreamServer _server = new();
    private readonly TestDirectory _root = new();
    private readonly HttpClient _http;
    private readonly DownloadEngine _engine;

    public HlsDownloaderTests()
    {
        _http = new HttpClient(_server);
        _engine = new DownloadEngine(_http, new DownloadDatabase(_root.Combine("data", "downloads.db")).States,
            _root.Combine("temp"), EngineHarness.FastOptions);
    }

    private string Folder => _root.Combine("stream");

    public void Dispose()
    {
        _http.Dispose();
        _root.Dispose();
    }

    private HlsDownloader Downloader(int connections = 4) =>
        new(_engine, connections: connections) { ReloadInterval = TimeSpan.FromMilliseconds(10) };

    private static HlsStreamPlan PlanFor(string path) => new() { Playlist = FakeStreamServer.Url(path) };

    /// <summary>A small, clear MPEG-TS segment, different for each number.</summary>
    private static byte[] TsSegment(int n) =>
        Ts.Segment(Ts.Pat(), Ts.ClearPmt(), Ts.Packet(Ts.VideoPid, true, [0, 0, 1, 0xE0, (byte)n, .. TestData.RandomBytes(100, seed: n + 10)]));

    /// <summary>A packed-audio segment: a tiny ID3 tag, then an AAC (ADTS) frame.</summary>
    private static byte[] AudioSegment(int n) =>
        [.. "ID3"u8, 4, 0, 0, 0, 0, 0, 1, (byte)n, 0xFF, 0xF1, 0x50, 0x80, .. TestData.RandomBytes(50, seed: n + 100)];

    private static string MediaPlaylist(IEnumerable<string> segments, int firstSequence = 0, string extra = "") =>
        $"#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:{firstSequence}\n{extra}"
        + string.Concat(segments.Select(s => s.StartsWith('#') ? s + "\n" : $"#EXTINF:6.0,\n{s}\n"))
        + "#EXT-X-ENDLIST\n";

    private static byte[] Encrypt(byte[] plain, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptCbc(plain, iv, PaddingMode.PKCS7);
    }

    private sealed class Reports : IProgress<StreamFetchProgress>
    {
        public ConcurrentQueue<StreamFetchProgress> All { get; } = new();

        public Action<StreamFetchProgress>? OnReport { get; init; }

        public void Report(StreamFetchProgress value)
        {
            All.Enqueue(value);
            OnReport?.Invoke(value);
        }
    }

    [Fact]
    public async Task AMasterPlaylist_DownloadsTheBestQuality_AndItsAudio()
    {
        _server.Add("/show/master.m3u8", """
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="English",LANGUAGE="en",DEFAULT=YES,URI="audio/en.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360,CODECS="avc1.4d401e,mp4a.40.2",AUDIO="aud"
            360p/index.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080,CODECS="avc1.640028,mp4a.40.2",AUDIO="aud"
            1080p/index.m3u8
            """);
        _server.Add("/show/1080p/index.m3u8", MediaPlaylist(Enumerable.Range(0, 5).Select(n => $"seg{n}.ts")));
        _server.Add("/show/audio/en.m3u8", MediaPlaylist(Enumerable.Range(0, 5).Select(n => $"https://audio.example.test/en/{n}.aac")));
        for (int n = 0; n < 5; n++)
        {
            _server.Add($"/show/1080p/seg{n}.ts", TsSegment(n));
            _server.Add($"/en/{n}.aac", AudioSegment(n));
        }

        var downloader = Downloader();
        var plan = await downloader.PlanAsync(FakeStreamServer.Url("/show/master.m3u8"), "en");
        var reports = new Reports();
        var result = await downloader.DownloadAsync(plan, Folder, reports);

        Assert.Equal(FakeStreamServer.Url("/show/1080p/index.m3u8"), plan.Playlist);
        Assert.Equal(new Uri("https://media.example.test/show/audio/en.m3u8"), plan.AudioPlaylist);
        Assert.Equal(1080, plan.Variant!.Height);
        Assert.Equal(StreamContainer.Mp4, plan.Container);

        Assert.Equal([StreamTrackKind.Main, StreamTrackKind.Audio], result.Tracks.Select(t => t.Kind));
        var video = result.Tracks[0];
        Assert.Equal([0L, 1, 2, 3, 4], video.Segments.Select(s => s.SequenceNumber));
        for (int n = 0; n < 5; n++)
        {
            Assert.Equal(TsSegment(n), await File.ReadAllBytesAsync(video.Segments[n].Path));
            Assert.Equal(AudioSegment(n), await File.ReadAllBytesAsync(result.Tracks[1].Segments[n].Path));
        }

        Assert.All(result.Tracks.SelectMany(t => t.Segments), s => Assert.False(s.Discontinuity));
        Assert.All(result.Tracks.SelectMany(t => t.Segments), s => Assert.Null(s.InitPath));
        Assert.Equal(TimeSpan.FromSeconds(30), video.Duration);
        Assert.False(result.WasLive);
        Assert.DoesNotContain("/show/360p/index.m3u8", _server.Requested);
        Assert.True(result.BytesDownloaded >= Enumerable.Range(0, 5).Sum(n => TsSegment(n).Length + AudioSegment(n).Length));
        Assert.Equal(10, reports.All.Max(r => r.SegmentsDone));
        Assert.All(reports.All, r => Assert.Equal(10, r.SegmentsKnown));
        Assert.Empty(Directory.GetFiles(Folder, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ALinkToAMediaPlaylist_IsDownloadedAsItIs()
    {
        _server.Add("/one/index.m3u8", MediaPlaylist(["a.ts"]));
        _server.Add("/one/a.ts", TsSegment(1));

        var plan = await Downloader().PlanAsync(FakeStreamServer.Url("/one/index.m3u8"));
        var result = await Downloader().DownloadAsync(plan, Folder);

        Assert.Equal(FakeStreamServer.Url("/one/index.m3u8"), plan.Playlist);
        Assert.Null(plan.Variant);
        Assert.Null(plan.AudioPlaylist);
        Assert.Equal(TsSegment(1), await File.ReadAllBytesAsync(Assert.Single(Assert.Single(result.Tracks).Segments).Path));
    }

    [Fact]
    public async Task LinksAreResolved_AgainstWhereThePlaylistReallyCameFrom()
    {
        _server.Redirect("/go/master.m3u8", "/cdn/x/master.m3u8");
        _server.Add("/cdn/x/master.m3u8", "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nhd/index.m3u8\n");
        _server.Redirect("/cdn/x/hd/index.m3u8", "/cdn/y/index.m3u8");
        _server.Add("/cdn/y/index.m3u8", MediaPlaylist(["a.ts"]));
        _server.Add("/cdn/y/a.ts", TsSegment(1));

        var plan = await Downloader().PlanAsync(FakeStreamServer.Url("/go/master.m3u8"));
        var result = await Downloader().DownloadAsync(plan, Folder);

        Assert.Equal(FakeStreamServer.Url("/cdn/x/hd/index.m3u8"), plan.Playlist);
        Assert.Single(Assert.Single(result.Tracks).Segments);
        Assert.Contains("/cdn/y/a.ts", _server.Requested);
    }

    [Fact]
    public async Task Aes128Segments_AreDecrypted_AndEachKeyIsFetchedOnce()
    {
        byte[] key = TestData.RandomBytes(16, seed: 7);
        byte[] inlineKey = TestData.RandomBytes(16, seed: 8);
        byte[] iv = TestData.RandomBytes(16, seed: 9);
        _server.Add("/keys/a.key", key);
        _server.Add("/enc/index.m3u8", MediaPlaylist(
        [
            "#EXT-X-KEY:METHOD=AES-128,URI=\"/keys/a.key\"", "s40.ts", "s41.ts", "s42.ts",
            $"#EXT-X-KEY:METHOD=AES-128,URI=\"data:text/plain;base64,{Convert.ToBase64String(inlineKey)}\",IV=0x{Convert.ToHexString(iv)}",
            "s43.ts",
            "#EXT-X-KEY:METHOD=NONE", "s44.ts",
        ], firstSequence: 40));
        for (int n = 40; n <= 42; n++)
            _server.Add($"/enc/s{n}.ts", Encrypt(TsSegment(n), key, new HlsKey(FakeStreamServer.Url("/k"), null).IvFor(n)));
        _server.Add("/enc/s43.ts", Encrypt(TsSegment(43), inlineKey, iv));
        _server.Add("/enc/s44.ts", TsSegment(44));

        var result = await Downloader().DownloadAsync(PlanFor("/enc/index.m3u8"), Folder);

        var segments = Assert.Single(result.Tracks).Segments;
        for (int i = 0; i < 5; i++)
            Assert.Equal(TsSegment(40 + i), await File.ReadAllBytesAsync(segments[i].Path));
        Assert.Equal(1, _server.Count("/keys/a.key"));
    }

    [Fact]
    public async Task AWrongKey_IsRefused_AndNothingIsSaved()
    {
        _server.Add("/keys/a.key", TestData.RandomBytes(16, seed: 7));
        _server.Add("/enc/index.m3u8", MediaPlaylist(["#EXT-X-KEY:METHOD=AES-128,URI=\"/keys/a.key\"", "s0.ts"]));
        _server.Add("/enc/s0.ts", Encrypt(TsSegment(0), TestData.RandomBytes(16, seed: 1), new byte[16]));

        // Either the padding gives it away, or the garbage it decrypts to isn't a format the check knows.
        await Assert.ThrowsAnyAsync<DownloadException>(() => Downloader().DownloadAsync(PlanFor("/enc/index.m3u8"), Folder));

        Assert.Empty(Directory.GetFiles(Folder, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // A server that ignores ranges sends the whole file; the part needed is kept.
    public async Task FragmentedMp4InOneFile_IsCutUpByByteRange(bool supportsRanges)
    {
        _server.SupportsRanges = supportsRanges;
        byte[] init = Mp4.ClearInit();
        byte[] first = Mp4.MediaSegment(TestData.RandomBytes(3000, seed: 1));
        byte[] second = Mp4.MediaSegment(TestData.RandomBytes(2000, seed: 2));
        _server.Add("/vod/main.mp4", [.. init, .. first, .. second]);
        _server.Add("/vod/index.m3u8", MediaPlaylist(
        [
            $"#EXT-X-BYTERANGE:{first.Length}@{init.Length}", "main.mp4",
            $"#EXT-X-BYTERANGE:{second.Length}", "main.mp4",
        ], extra: $"#EXT-X-MAP:URI=\"main.mp4\",BYTERANGE=\"{init.Length}@0\"\n"));

        var result = await Downloader().DownloadAsync(PlanFor("/vod/index.m3u8"), Folder);

        var segments = Assert.Single(result.Tracks).Segments;
        Assert.Equal(first, await File.ReadAllBytesAsync(segments[0].Path));
        Assert.Equal(second, await File.ReadAllBytesAsync(segments[1].Path));
        Assert.NotNull(segments[0].InitPath);
        Assert.Equal(segments[0].InitPath, segments[1].InitPath);
        Assert.Equal(init, await File.ReadAllBytesAsync(segments[0].InitPath!));
        if (supportsRanges)
        {
            Assert.Equal(
                [$"bytes=0-{init.Length - 1}", $"bytes={init.Length}-{init.Length + first.Length - 1}",
                 $"bytes={init.Length + first.Length}-{init.Length + first.Length + second.Length - 1}"],
                _server.RangesFor("/vod/main.mp4").Select(r => r!.ToString()).Order());
        }
    }

    [Fact]
    public async Task AnEncryptedInitSegment_IsDecryptedWithItsKey()
    {
        byte[] key = TestData.RandomBytes(16, seed: 3);
        byte[] iv = TestData.RandomBytes(16, seed: 4);
        byte[] init = Mp4.ClearInit();
        byte[] segment = Mp4.MediaSegment(TestData.RandomBytes(500));
        _server.Add("/k.key", key);
        _server.Add("/fmp4/init.mp4", Encrypt(init, key, iv));
        _server.Add("/fmp4/0.m4s", Encrypt(segment, key, iv));
        _server.Add("/fmp4/index.m3u8", MediaPlaylist(["0.m4s"],
            extra: $"#EXT-X-KEY:METHOD=AES-128,URI=\"/k.key\",IV=0x{Convert.ToHexString(iv)}\n#EXT-X-MAP:URI=\"init.mp4\"\n"));

        var result = await Downloader().DownloadAsync(PlanFor("/fmp4/index.m3u8"), Folder);

        var saved = Assert.Single(Assert.Single(result.Tracks).Segments);
        Assert.Equal(init, await File.ReadAllBytesAsync(saved.InitPath!));
        Assert.Equal(segment, await File.ReadAllBytesAsync(saved.Path));
    }

    [Fact]
    public async Task AProtectedInitSegment_IsRefused_AndNothingIsSaved()
    {
        _server.Add("/drm/init.mp4", Mp4.Init(Mp4.Track(Mp4.VideoEntry("encv", Mp4.Sinf("avc1"))), Mp4.Pssh(Mp4.Widevine)));
        _server.Add("/drm/0.m4s", Mp4.MediaSegment(TestData.RandomBytes(500)));
        _server.Add("/drm/index.m3u8", MediaPlaylist(["0.m4s"], extra: "#EXT-X-MAP:URI=\"init.mp4\"\n"));

        var refused = await Assert.ThrowsAsync<ContentProtectedException>(() => Downloader().DownloadAsync(PlanFor("/drm/index.m3u8"), Folder));

        Assert.Equal(ContentProtectedException.ProtectedMessage, refused.Message);
        Assert.DoesNotContain("/drm/0.m4s", _server.Requested);
        Assert.Empty(Directory.GetFiles(Folder, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task AProtectedSegment_IsRefused_EvenWhenThePlaylistSaysNothing()
    {
        _server.Add("/scrambled/index.m3u8", MediaPlaylist(["0.ts", "1.ts"]));
        _server.Add("/scrambled/0.ts", TsSegment(0));
        _server.Add("/scrambled/1.ts", Ts.Segment(Ts.Pat(), Ts.ClearPmt(), Ts.Media(Ts.VideoPid, scrambling: 3)));

        await Assert.ThrowsAsync<ContentProtectedException>(() => Downloader(connections: 1).DownloadAsync(PlanFor("/scrambled/index.m3u8"), Folder));

        Assert.DoesNotContain(Directory.GetFiles(Folder, "*", SearchOption.AllDirectories), f => f.EndsWith("0000000001.seg", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AProtectedQuality_IsRefused_BeforeAnySegmentIsFetched()
    {
        _server.Add("/mixed/master.m3u8", "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nhd.m3u8\n");
        _server.Add("/mixed/hd.m3u8", MediaPlaylist(
            ["#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"skd://key\",KEYFORMAT=\"com.apple.streamingkeydelivery\"", "0.ts"]));
        _server.Add("/mixed/0.ts", TsSegment(0));
        var downloader = Downloader();
        var plan = await downloader.PlanAsync(FakeStreamServer.Url("/mixed/master.m3u8"));

        await Assert.ThrowsAsync<ContentProtectedException>(() => downloader.DownloadAsync(plan, Folder));

        Assert.DoesNotContain("/mixed/0.ts", _server.Requested);
    }

    [Fact]
    public async Task TemporaryServerErrors_AreRetried()
    {
        int failures = 0;
        _server.Fail = path => path == "/r/1.ts" && Interlocked.Increment(ref failures) <= 2 ? HttpStatusCode.ServiceUnavailable : null;
        _server.Add("/r/index.m3u8", MediaPlaylist(["0.ts", "1.ts", "2.ts"]));
        for (int n = 0; n < 3; n++)
            _server.Add($"/r/{n}.ts", TsSegment(n));

        var result = await Downloader().DownloadAsync(PlanFor("/r/index.m3u8"), Folder);

        Assert.Equal(3, _server.Count("/r/1.ts"));
        Assert.Equal(TsSegment(1), await File.ReadAllBytesAsync(result.Tracks[0].Segments[1].Path));
    }

    [Fact]
    public async Task AMissingSegment_FailsTheDownload_WithTheServersReason()
    {
        _server.Add("/m/master.m3u8", """
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="a",NAME="Main",DEFAULT=YES,URI="audio.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=1,AUDIO="a"
            video.m3u8
            """);
        _server.Add("/m/video.m3u8", MediaPlaylist(Enumerable.Range(0, 20).Select(n => $"v{n}.ts")));
        _server.Add("/m/audio.m3u8", MediaPlaylist(["a0.aac"]));
        for (int n = 0; n < 20; n++)
            _server.Add($"/m/v{n}.ts", TsSegment(n));
        var downloader = Downloader();

        var error = await Assert.ThrowsAsync<DownloadException>(async () =>
            await downloader.DownloadAsync(await downloader.PlanAsync(FakeStreamServer.Url("/m/master.m3u8")), Folder));

        Assert.Equal("The file was not found on the server (404).", error.Message);
        Assert.Equal(1, _server.Count("/m/a0.aac")); // Not retried.
    }

    [Fact]
    public async Task RunningAgain_FetchesOnlyWhatIsMissing()
    {
        _server.Add("/again/index.m3u8", MediaPlaylist(Enumerable.Range(0, 6).Select(n => $"{n}.m4s"), extra: "#EXT-X-MAP:URI=\"init.mp4\"\n"));
        _server.Add("/again/init.mp4", Mp4.ClearInit());
        for (int n = 0; n < 6; n++)
            _server.Add($"/again/{n}.m4s", Mp4.MediaSegment(TestData.RandomBytes(300, seed: n)));
        var first = await Downloader().DownloadAsync(PlanFor("/again/index.m3u8"), Folder);
        File.Delete(first.Tracks[0].Segments[2].Path);
        File.Delete(first.Tracks[0].Segments[5].Path);

        var reports = new Reports();
        var second = await Downloader().DownloadAsync(PlanFor("/again/index.m3u8"), Folder, reports);

        Assert.Equal(first.Tracks[0].Segments, second.Tracks[0].Segments);
        Assert.Equal([1, 1, 2, 1, 1, 2], Enumerable.Range(0, 6).Select(n => _server.Count($"/again/{n}.m4s")));
        Assert.Equal(1, _server.Count("/again/init.mp4"));
        Assert.Equal(6, reports.All.Max(r => r.SegmentsDone));
    }

    [Fact]
    public async Task ASkippedGap_MarksWhatFollowsAsADiscontinuity()
    {
        _server.Add("/gap/index.m3u8", MediaPlaylist(["0.ts", "1.ts", "#EXT-X-GAP", "2.ts", "3.ts"]));
        foreach (int n in new[] { 0, 1, 3 })
            _server.Add($"/gap/{n}.ts", TsSegment(n));

        var result = await Downloader().DownloadAsync(PlanFor("/gap/index.m3u8"), Folder);

        var segments = result.Tracks[0].Segments;
        Assert.Equal([0L, 1, 3], segments.Select(s => s.SequenceNumber));
        Assert.Equal([false, false, true], segments.Select(s => s.Discontinuity));
        Assert.DoesNotContain("/gap/2.ts", _server.Requested);
    }

    /// <summary>A live playlist showing <paramref name="window"/> segments, moving on <paramref name="step"/> each
    /// reload, and ending after <paramref name="endAfter"/> reloads.</summary>
    private void AddLive(string path, int window, int step, int endAfter)
    {
        int reloads = -1;
        _server.Add(path, () =>
        {
            int reload = Interlocked.Increment(ref reloads);
            int first = reload * step;
            var text = new StringBuilder($"#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:{first}\n");
            for (int n = first; n < first + window; n++)
                text.Append($"#EXTINF:2.0,\ns{n}.ts\n");
            if (reload >= endAfter)
                text.Append("#EXT-X-ENDLIST\n");
            return text.ToString();
        });
        string folder = path[..(path.LastIndexOf('/') + 1)];
        for (int n = 0; n < 200; n++)
            _server.Add($"{folder}s{n}.ts", TsSegment(n));
    }

    [Fact]
    public async Task ALiveStream_IsRecordedUntilItEnds()
    {
        AddLive("/live/index.m3u8", window: 3, step: 1, endAfter: 3);

        var result = await Downloader().DownloadAsync(PlanFor("/live/index.m3u8"), Folder);

        var segments = Assert.Single(result.Tracks).Segments;
        Assert.True(result.WasLive);
        Assert.Equal([0L, 1, 2, 3, 4, 5], segments.Select(s => s.SequenceNumber));
        Assert.All(segments, s => Assert.False(s.Discontinuity));
        Assert.All(Enumerable.Range(0, 6), n => Assert.Equal(1, _server.Count($"/live/s{n}.ts")));
        Assert.Equal(TsSegment(5), await File.ReadAllBytesAsync(segments[5].Path));
    }

    [Fact]
    public async Task ALiveStreamThatMovesOnTooFast_MarksTheMissingPart()
    {
        AddLive("/fast/index.m3u8", window: 2, step: 4, endAfter: 2);

        var result = await Downloader().DownloadAsync(PlanFor("/fast/index.m3u8"), Folder);

        var segments = result.Tracks[0].Segments;
        Assert.Equal([0L, 1, 4, 5, 8, 9], segments.Select(s => s.SequenceNumber));
        Assert.Equal([false, false, true, false, true, false], segments.Select(s => s.Discontinuity));
    }

    [Fact]
    public async Task StoppingARecording_KeepsWhatWasSaved()
    {
        AddLive("/rec/index.m3u8", window: 3, step: 1, endAfter: int.MaxValue);
        using var stop = new CancellationTokenSource();
        var reports = new Reports { OnReport = report => { if (report.SegmentsDone >= 4) stop.Cancel(); } };

        var result = await Downloader().DownloadAsync(PlanFor("/rec/index.m3u8"), Folder, reports, stop.Token);

        var segments = result.Tracks[0].Segments;
        Assert.True(result.WasLive);
        Assert.InRange(segments.Count, 4, 6);
        Assert.Equal(Enumerable.Range(0, segments.Count).Select(n => (long)n), segments.Select(s => s.SequenceNumber));
        Assert.All(reports.All, r => Assert.Null(r.Fraction)); // Live: no way of knowing how far along it is.
    }

    [Fact]
    public async Task RecordingAgain_KeepsWhatThePlaylistNoLongerLists_AndMarksTheGap()
    {
        int jump = 0, reloads = -1;
        _server.Add("/again/index.m3u8", () =>
        {
            int first = Interlocked.Increment(ref reloads) + Volatile.Read(ref jump);
            return $"#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:{first}\n" + string.Concat(Enumerable.Range(first, 3).Select(n => $"#EXTINF:2.0,\ns{n}.ts\n"));
        });
        for (int n = 0; n < 200; n++)
            _server.Add($"/again/s{n}.ts", TsSegment(n));
        using var stop = new CancellationTokenSource();
        var reports = new Reports { OnReport = report => { if (report.SegmentsDone >= 4) stop.Cancel(); } };
        var first = await Downloader().DownloadAsync(PlanFor("/again/index.m3u8"), Folder, reports, stop.Token);
        Volatile.Write(ref jump, 100); // Time passes: what was recorded has gone from the playlist.

        var again = new Reports();
        var second = await Downloader().DownloadAsync(PlanFor("/again/index.m3u8"), Folder, again, new CancellationToken(canceled: true));

        var before = first.Tracks[0].Segments;
        var after = second.Tracks[0].Segments;
        Assert.Equal(before, after.Take(before.Count));
        Assert.Equal(3, after.Count - before.Count); // What the playlist lists now.
        Assert.True(after[before.Count].SequenceNumber > 100);
        Assert.Equal(after.Select((_, i) => i == before.Count), after.Select(s => s.Discontinuity)); // Only where the gap is.
        Assert.All(before, s => Assert.Equal(1, _server.Count($"/again/s{s.SequenceNumber}.ts")));
        Assert.Equal(after.Count, again.All.Max(r => r.SegmentsDone)); // Counted from the earlier run too.
    }

    [Fact]
    public async Task ADamagedListOfSavedSegments_IsUsedUpToTheDamage()
    {
        _server.Add("/list/index.m3u8", MediaPlaylist(Enumerable.Range(0, 6).Select(n => $"{n}.ts")));
        for (int n = 0; n < 6; n++)
            _server.Add($"/list/{n}.ts", TsSegment(n));
        var first = await Downloader().DownloadAsync(PlanFor("/list/index.m3u8"), Folder);
        string list = Path.Combine(Folder, "main", "segments.txt");
        var lines = await File.ReadAllLinesAsync(list);
        lines[2] = "2 garbage";
        await File.WriteAllLinesAsync(list, lines);

        var second = await Downloader().DownloadAsync(PlanFor("/list/index.m3u8"), Folder);

        Assert.Equal(6, lines.Length);
        Assert.Equal(first.Tracks[0].Segments, second.Tracks[0].Segments);
        Assert.All(Enumerable.Range(0, 6), n => Assert.Equal(1, _server.Count($"/list/{n}.ts"))); // The files are still used.
    }

    [Fact]
    public async Task AQualityIsAskedFor_OnlyWhenThereIsAChoice()
    {
        _server.Add("/one/master.m3u8", """
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=9000000,RESOLUTION=3840x2160,CODECS="dvh1.05.06,opus"
            4k/index.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360,CODECS="avc1.4d401e,mp4a.40.2"
            360p/index.m3u8
            """);
        int asked = 0;

        var plan = await Downloader().PlanAsync(FakeStreamServer.Url("/one/master.m3u8"), (variants, _) =>
        {
            asked++;
            return Task.FromResult(variants[0]);
        });

        Assert.Equal(0, asked); // Only one can be saved: Dolby Vision would need an MKV file, for the Opus audio.
        Assert.Equal(FakeStreamServer.Url("/one/360p/index.m3u8"), plan.Playlist);
        Assert.Equal(StreamContainer.Mp4, plan.Container);
        _server.Add("/vp9/master.m3u8", """
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=9000000,RESOLUTION=3840x2160,CODECS="vp09.00.50.08,opus"
            4k/index.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360,CODECS="avc1.4d401e,mp4a.40.2"
            360p/index.m3u8
            """);
        IReadOnlyList<StreamQuality>? offered = null;

        var webm = await Downloader().PlanAsync(FakeStreamServer.Url("/vp9/master.m3u8"), (variants, _) =>
        {
            offered = variants;
            return Task.FromResult(variants[0]);
        });

        Assert.Equal([2160, 360], offered!.Select(v => v.Height)); // WebM can be written too.
        Assert.Equal((FakeStreamServer.Url("/vp9/4k/index.m3u8"), StreamContainer.WebM), (webm.Playlist, webm.Container));
        _server.Add("/two/master.m3u8", """
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=3000000,RESOLUTION=1280x720,CODECS="avc1.4d401f,mp4a.40.2"
            720p/index.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360,CODECS="avc1.4d401e,mp4a.40.2"
            360p/index.m3u8
            """);
        await Assert.ThrowsAsync<ArgumentException>(() => Downloader().PlanAsync(FakeStreamServer.Url("/two/master.m3u8"),
            (_, _) => Task.FromResult(new StreamQuality { Height = 720, Bandwidth = 3000000 })));
    }

    [Fact]
    public async Task ALivePlaylistThatStopsChanging_IsTakenToHaveEnded()
    {
        AddLive("/stuck/index.m3u8", window: 2, step: 0, endAfter: int.MaxValue);

        var result = await Downloader().DownloadAsync(PlanFor("/stuck/index.m3u8"), Folder);

        Assert.Equal(2, result.Tracks[0].Segments.Count);
        Assert.Equal(1 + HlsDownloader.UnchangedReloadsToEnd, _server.Count("/stuck/index.m3u8"));
    }

    [Fact]
    public async Task Pausing_StopsStraightAway_AndKeepsWhatWasSaved()
    {
        _server.Add("/p/index.m3u8", MediaPlaylist(Enumerable.Range(0, 50).Select(n => $"{n}.ts")));
        for (int n = 0; n < 50; n++)
            _server.Add($"/p/{n}.ts", TsSegment(n));
        using var pause = new CancellationTokenSource();
        var reports = new Reports { OnReport = report => { if (report.SegmentsDone >= 5) pause.Cancel(); } };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Downloader(connections: 1).DownloadAsync(PlanFor("/p/index.m3u8"), Folder, reports, cancellationToken: pause.Token));

        int saved = Directory.GetFiles(Path.Combine(Folder, "main"), "*.seg").Length;
        Assert.InRange(saved, 5, 6);
        Assert.Empty(Directory.GetFiles(Folder, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("data:text/plain;base64,AAECAwQFBgcICQoLDA0ODw==", "000102030405060708090A0B0C0D0E0F")]
    [InlineData("data:,%00%01%02%03%04%05%06%07%08%09%0A%0B%0C%0D%0E%FF", "000102030405060708090A0B0C0D0EFF")]
    public void InlineKeys_AreDecoded(string uri, string hex)
    {
        Assert.Equal(Convert.FromHexString(hex), HlsDownloader.DecodeDataUri(new Uri(uri)));
    }
}
