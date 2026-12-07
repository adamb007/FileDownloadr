using System.Buffers.Binary;
using System.Collections.Concurrent;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Storage;
using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Dash;
using FileDownloadr.Core.Tests.Infrastructure;
using FileDownloadr.Core.Tests.Streams.Remux;
using static FileDownloadr.Core.Tests.Streams.Dash.SampleDash;

namespace FileDownloadr.Core.Tests.Streams.Dash;

public sealed class DashDownloaderTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeStreamServer _server = new();
    private readonly TestDirectory _root = new();
    private readonly HttpClient _http;
    private readonly DownloadEngine _engine;

    public DashDownloaderTests()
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

    private DashDownloader Downloader(int connections = 4, TimeProvider? clock = null) =>
        new(_engine, connections: connections) { ReloadInterval = TimeSpan.FromMilliseconds(10), Clock = clock ?? TimeProvider.System };

    private async Task<Mp4Inspector.File> JoinAsync(SavedStream saved)
    {
        string path = _root.Combine($"{Guid.NewGuid():N}.mp4");
        Assert.Equal(StreamContainer.Mp4, await StreamRemuxer.RemuxAsync(saved, path));
        return Mp4Inspector.Read(await File.ReadAllBytesAsync(path));
    }

    private static (int Video, int Audio) Samples(Mp4Inspector.File mp4) =>
        (mp4.Tracks.Single(t => t.Handler == "vide").Samples.Count, mp4.Tracks.Single(t => t.Handler == "soun").Samples.Count);

    private sealed class Reports : IProgress<StreamFetchProgress>
    {
        public ConcurrentQueue<StreamFetchProgress> All { get; } = new();

        public void Report(StreamFetchProgress value) => All.Enqueue(value);
    }

    [Fact]
    public async Task TheBestQuality_AndItsAudio_AreSavedAndJoined_WithEverySample()
    {
        Serve(_server, "/show/", 4, ("v360", 360, 800_000, H264), ("v720", 720, 3_000_000, H264));

        var downloader = Downloader();
        var plan = await downloader.PlanAsync(FakeStreamServer.Url("/show/manifest.mpd"), language: "en");
        var reports = new Reports();
        var saved = await downloader.DownloadAsync(plan, Folder, reports);

        Assert.Equal(("v720", "audio", 720, 3_128_000L), (plan.Main.Id, plan.Audio!.Id, plan.Quality!.Height, plan.Quality.Bandwidth));
        Assert.Equal([H264, Aac], plan.Codecs);
        Assert.Equal((StreamContainer.Mp4, false), (plan.Container, plan.IsLive));
        Assert.Equal([StreamTrackKind.Main, StreamTrackKind.Audio], saved.Tracks.Select(t => t.Kind));
        Assert.All(saved.Tracks, t => Assert.Equal(4, t.Segments.Count));
        Assert.Equal(TimeSpan.FromSeconds(4), saved.Tracks[0].Duration);
        Assert.Equal(Enumerable.Range(0, 4).Select(n => TimeSpan.FromSeconds(n).Ticks), saved.Tracks[0].Segments.Select(s => s.SequenceNumber));
        Assert.All(saved.Tracks.SelectMany(t => t.Segments), s => Assert.False(s.Discontinuity));
        for (int n = 0; n < 4; n++)
        {
            Assert.Equal(VideoPiece(n, 720), await File.ReadAllBytesAsync(saved.Tracks[0].Segments[n].Path));
            Assert.Equal(AudioPiece(n), await File.ReadAllBytesAsync(saved.Tracks[1].Segments[n].Path));
        }

        Assert.Equal(VideoInit(), await File.ReadAllBytesAsync(saved.Tracks[0].Segments[0].InitPath!));
        Assert.False(saved.WasLive);
        Assert.DoesNotContain(_server.Requested, p => p.StartsWith("/show/v360/", StringComparison.Ordinal));
        Assert.Equal(8, reports.All.Max(r => r.SegmentsDone));
        Assert.All(reports.All, r => Assert.Equal(8, r.SegmentsKnown));
        Assert.Empty(Directory.GetFiles(Folder, "*.tmp", SearchOption.AllDirectories));

        var mp4 = await JoinAsync(saved);
        Assert.Equal((4 * FramesPerPiece, 4 * AudioFramesPerPiece), Samples(mp4));
        var video = mp4.Tracks.Single(t => t.Handler == "vide");
        Assert.Equal(VideoTimescale * 4, (uint)video.Samples.Sum(s => s.Duration));
        Assert.Equal(4, video.Samples.Count(s => s.Sync)); // One key frame a piece.
    }

    [Fact]
    public async Task TheQualityChosen_IsTheOneDownloaded_AndOnlyThoseOfferedCanBeChosen()
    {
        Serve(_server, "/show/", 2, ("v360", 360, 800_000, H264), ("v1080", 1080, 6_000_000, H264), ("vp9", 1080, 4_000_000, "vp09.00.40.08"));
        IReadOnlyList<StreamQuality>? offered = null;

        var downloader = Downloader();
        var plan = await downloader.PlanAsync(FakeStreamServer.Url("/show/manifest.mpd"), (qualities, _) =>
        {
            offered = qualities;
            return Task.FromResult(qualities.Single(q => q.Height == 360));
        });
        var saved = await downloader.DownloadAsync(plan, Folder);

        Assert.Equal([(1080, H264), (1080, "vp09.00.40.08"), (360, H264)], offered!.Select(q => (q.Height!.Value, q.Codecs[0]))); // Every quality, best first.
        Assert.Equal(StreamContainer.WebM, StreamCodecs.ContainerFor(offered![1].Codecs.Take(1)));
        Assert.Equal("v360", plan.Main.Id);
        Assert.Equal(VideoPiece(1, 360), await File.ReadAllBytesAsync(saved.Tracks[0].Segments[1].Path));
        Assert.DoesNotContain(_server.Requested, p => p.StartsWith("/show/v1080/", StringComparison.Ordinal));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            Downloader().PlanAsync(FakeStreamServer.Url("/show/manifest.mpd"), (_, _) => Task.FromResult(new StreamQuality { Height = 360 })));
    }

    [Fact]
    public async Task OneQuality_IsntAskedAbout()
    {
        Serve(_server, "/one/", 1);
        bool asked = false;

        var plan = await Downloader().PlanAsync(FakeStreamServer.Url("/one/manifest.mpd"), (q, _) =>
        {
            asked = true;
            return Task.FromResult(q[0]);
        });

        Assert.False(asked);
        Assert.Equal("v720", plan.Main.Id);
    }

    [Fact]
    public async Task OnDemandFiles_AreCutUp_ByTheirSegmentIndex()
    {
        var video = SingleFile(VideoInit(), Enumerable.Range(0, 3).Select(n => VideoPiece(n)), VideoTimescale);
        var audio = SingleFile(AudioInit(), Enumerable.Range(0, 3).Select(AudioPiece), AudioTimescale);
        _server.Add("/vod/video.mp4", video.File);
        _server.Add("/vod/audio.mp4", audio.File);
        _server.Add("/vod/manifest.mpd", Mpd($"""
            <Period>
              <AdaptationSet mimeType="video/mp4"><Representation id="v" bandwidth="1000000" height="720" codecs="{H264}">
                <BaseURL>video.mp4</BaseURL><SegmentBase indexRange="{video.IndexRange}" timescale="{VideoTimescale}"><Initialization range="{video.InitRange}"/></SegmentBase>
              </Representation></AdaptationSet>
              <AdaptationSet mimeType="audio/mp4" lang="en"><Representation id="a" bandwidth="128000" codecs="{Aac}">
                <BaseURL>audio.mp4</BaseURL><SegmentBase indexRange="{audio.IndexRange}"/>
              </Representation></AdaptationSet>
            </Period>
            """, "type=\"static\" mediaPresentationDuration=\"PT3S\""));

        var downloader = Downloader();
        var plan = await downloader.PlanAsync(FakeStreamServer.Url("/vod/manifest.mpd"));
        var saved = await downloader.DownloadAsync(plan, Folder);

        for (int n = 0; n < 3; n++)
        {
            Assert.Equal(VideoPiece(n), await File.ReadAllBytesAsync(saved.Tracks[0].Segments[n].Path));
            Assert.Equal(AudioPiece(n), await File.ReadAllBytesAsync(saved.Tracks[1].Segments[n].Path));
        }

        Assert.Equal(VideoInit(), await File.ReadAllBytesAsync(saved.Tracks[0].Segments[0].InitPath!));
        Assert.Equal(AudioInit(), await File.ReadAllBytesAsync(saved.Tracks[1].Segments[0].InitPath!)); // Up to the index, when not given.
        Assert.Equal([0.0, 1, 2], saved.Tracks[0].Segments.Select(s => TimeSpan.FromTicks(s.SequenceNumber).TotalSeconds));
        Assert.All(saved.Tracks[0].Segments, s => Assert.Equal(TimeSpan.FromSeconds(1), s.Duration));
        var ranges = _server.RangesFor("/vod/video.mp4").Select(r => (r!.Ranges.Single().From, r.Ranges.Single().To)).ToList();
        int init = VideoInit().Length, index = int.Parse(video.IndexRange.Split('-')[1], System.Globalization.CultureInfo.InvariantCulture) + 1;
        Assert.Equal(5, ranges.Count); // The init, the index and each piece, once.
        Assert.Contains((0L, (long?)init - 1), ranges);
        Assert.Contains(((long?)init, (long?)index - 1), ranges);
        Assert.Contains(((long?)index, (long?)index + video.PieceSizes[0] - 1), ranges);
        Assert.Equal((3 * FramesPerPiece, 3 * AudioFramesPerPiece), Samples(await JoinAsync(saved)));
    }

    [Fact]
    public async Task AnIndexOfIndexes_IsFollowed()
    {
        var pieces = Enumerable.Range(0, 4).Select(n => VideoPiece(n)).ToList();
        byte[] init = VideoInit();
        byte[] first = Sidx(VideoTimescale, 0, [(pieces[0].Length, VideoTimescale), (pieces[1].Length, VideoTimescale)]);
        byte[] second = Sidx(VideoTimescale, 2 * VideoTimescale, [(pieces[2].Length, VideoTimescale), (pieces[3].Length, VideoTimescale)]);
        byte[] top = Sidx(VideoTimescale, 0,
            [(first.Length + pieces[0].Length + pieces[1].Length, 2 * VideoTimescale), (second.Length + pieces[2].Length + pieces[3].Length, 2 * VideoTimescale)],
            isIndex: [true, true]);
        _server.Add("/vod/video.mp4", [.. init, .. top, .. first, .. pieces[0], .. pieces[1], .. second, .. pieces[2], .. pieces[3]]);
        _server.Add("/vod/manifest.mpd", Mpd($"""
            <Period><AdaptationSet mimeType="video/mp4"><Representation id="v" bandwidth="1" codecs="{H264}">
              <BaseURL>video.mp4</BaseURL><SegmentBase indexRange="{init.Length}-{init.Length + top.Length - 1}"/>
            </Representation></AdaptationSet></Period>
            """));

        var downloader = Downloader();
        var saved = await downloader.DownloadAsync(await downloader.PlanAsync(FakeStreamServer.Url("/vod/manifest.mpd")), Folder);

        var track = Assert.Single(saved.Tracks);
        Assert.Equal(4, track.Segments.Count);
        for (int n = 0; n < 4; n++)
            Assert.Equal(pieces[n], await File.ReadAllBytesAsync(track.Segments[n].Path));
        Assert.Equal([0.0, 1, 2, 3], track.Segments.Select(s => TimeSpan.FromTicks(s.SequenceNumber).TotalSeconds));
    }

    [Fact]
    public async Task ASegmentList_IsDownloaded()
    {
        _server.Add("/list/init.mp4", VideoInit());
        var both = VideoPiece(1).Concat(VideoPiece(2)).ToArray();
        _server.Add("/list/first.m4s", VideoPiece(0));
        _server.Add("/list/rest.mp4", both);
        _server.Add("/list/manifest.mpd", Mpd($"""
            <Period><AdaptationSet mimeType="video/mp4"><Representation id="v" bandwidth="1" codecs="{H264}">
              <SegmentList timescale="1000" duration="1000">
                <Initialization sourceURL="init.mp4"/>
                <SegmentURL media="first.m4s"/>
                <SegmentURL media="rest.mp4" mediaRange="0-{VideoPiece(1).Length - 1}"/>
                <SegmentURL media="rest.mp4" mediaRange="{VideoPiece(1).Length}-{both.Length - 1}"/>
              </SegmentList>
            </Representation></AdaptationSet></Period>
            """, "type=\"static\" mediaPresentationDuration=\"PT3S\""));

        var downloader = Downloader();
        var saved = await downloader.DownloadAsync(await downloader.PlanAsync(FakeStreamServer.Url("/list/manifest.mpd")), Folder);

        var track = Assert.Single(saved.Tracks);
        for (int n = 0; n < 3; n++)
            Assert.Equal(VideoPiece(n), await File.ReadAllBytesAsync(track.Segments[n].Path));
        var mp4 = await JoinAsync(saved);
        Assert.Equal(3 * FramesPerPiece, Assert.Single(mp4.Tracks).Samples.Count);
    }

    [Fact]
    public async Task LinksAreResolved_AgainstWhereTheManifestReallyCameFrom()
    {
        Serve(_server, "/cdn/x/", 2);
        _server.Redirect("/go/manifest.mpd", "/cdn/x/manifest.mpd");

        var downloader = Downloader();
        var plan = await downloader.PlanAsync(FakeStreamServer.Url("/go/manifest.mpd"));
        var saved = await downloader.DownloadAsync(plan, Folder);

        Assert.Equal(FakeStreamServer.Url("/go/manifest.mpd"), plan.Manifest);
        Assert.Equal(2, saved.Tracks[0].Segments.Count);
        Assert.Equal(1, _server.Count("/cdn/x/v720/2.m4s"));
    }

    [Fact]
    public async Task RunningAgain_FetchesOnlyWhatIsMissing()
    {
        Serve(_server, "/long/", 12);
        _server.Delay = path => path.EndsWith(".m4s", StringComparison.Ordinal) ? TimeSpan.FromMilliseconds(20) : TimeSpan.Zero;
        var plan = await Downloader().PlanAsync(FakeStreamServer.Url("/long/manifest.mpd"));

        using (var pause = new CancellationTokenSource())
        {
            var first = Downloader(connections: 2).DownloadAsync(plan, Folder, cancellationToken: pause.Token);
            await Wait.UntilAsync(() => Directory.Exists(Path.Combine(Folder, "main")) && Directory.GetFiles(Path.Combine(Folder, "main"), "0*.seg").Length >= 3);
            await pause.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        }

        // Pieces saved so far, by number (a piece's file is named after its start in ticks; piece n starts at n - 1 s).
        int[] Kept(string track) =>
            [.. Directory.GetFiles(Path.Combine(Folder, track), "0*.seg")
                .Select(p => (int)(long.Parse(Path.GetFileNameWithoutExtension(p), System.Globalization.CultureInfo.InvariantCulture) / TimeSpan.TicksPerSecond) + 1)];
        int[] video = Kept("main"), audio = Kept("audio");
        var saved = await Downloader().DownloadAsync(plan, Folder);

        Assert.True(video.Length >= 3);
        Assert.All(video, n => Assert.Equal(1, _server.Count($"/long/v720/{n}.m4s"))); // Saved pieces aren't fetched again.
        Assert.All(audio, n => Assert.Equal(1, _server.Count($"/long/audio/{n}.m4s")));
        Assert.True(Enumerable.Range(1, 12).Sum(n => _server.Count($"/long/v720/{n}.m4s")) <= 12 + 2); // At most those cut short.
        Assert.Equal(1, _server.Count("/long/v720/init.mp4"));
        Assert.Equal((12 * FramesPerPiece, 12 * AudioFramesPerPiece), Samples(await JoinAsync(saved)));
    }

    /// <summary>A live manifest with a SegmentTimeline: <paramref name="window"/> one-second pieces up to the
    /// newest, which moves on <paramref name="step"/> each time it's fetched.</summary>
    private void ServeLiveTimeline(string folder, int first, int window, Func<int>? jump = null, Func<int, string?>? replace = null, int step = 1)
    {
        int fetches = -1;
        _server.Add(folder + "manifest.mpd", () =>
        {
            int fetch = Interlocked.Increment(ref fetches);
            if (replace?.Invoke(fetch) is { } other)
                return other;
            int from = first + fetch * step + (jump?.Invoke() ?? 0);
            string template = $"""
                <SegmentTemplate media="$RepresentationID$/$Number$.m4s" initialization="$RepresentationID$/init.mp4" timescale="1" startNumber="{from + 1}">
                  <SegmentTimeline><S t="{from}" d="1" r="{window - 1}"/></SegmentTimeline>
                </SegmentTemplate>
                """;
            return Mpd(Period(template, ("v720", 720, 3_000_000, H264)),
                $"""type="dynamic" availabilityStartTime="{Start:yyyy-MM-ddTHH:mm:ssZ}" minimumUpdatePeriod="PT1S" timeShiftBufferDepth="PT30S" """);
        });
        AddPieces(_server, folder + "v720/", 400, video: true, seed: 720);
        AddPieces(_server, folder + "audio/", 400, video: false);
    }

    private int[] Requested(string folder) =>
        [.. _server.Requested.Where(p => p.StartsWith(folder, StringComparison.Ordinal) && p.EndsWith(".m4s", StringComparison.Ordinal))
            .Select(p => int.Parse(Path.GetFileNameWithoutExtension(p), System.Globalization.CultureInfo.InvariantCulture)).Distinct().Order()];

    [Fact]
    public async Task ALiveStream_IsRecordedFromNearTheLiveEdge_UntilRecordingIsStopped()
    {
        ServeLiveTimeline("/live/", first: 100, window: 10);
        using var stop = new CancellationTokenSource();
        var reports = new Reports();

        var downloader = Downloader();
        var plan = await downloader.PlanAsync(FakeStreamServer.Url("/live/manifest.mpd"));
        var recording = downloader.DownloadAsync(plan, Folder, reports, stop.Token);
        await Wait.UntilAsync(() => File.Exists(Path.Combine(Folder, "main", "segments.txt")) && File.ReadAllLines(Path.Combine(Folder, "main", "segments.txt")).Length >= 6);
        await stop.CancelAsync();
        var saved = await recording;

        Assert.True(plan.IsLive);
        Assert.True(saved.WasLive);
        Assert.All(reports.All, r => Assert.True(r.IsLive));
        int[] video = Requested("/live/v720/");
        Assert.Equal(video[0], Requested("/live/audio/")[0]);
        Assert.InRange(video[0], 108, 112); // Three pieces back from the newest, not the whole window.
        Assert.Equal(Enumerable.Range(video[0], video.Length), video); // Nothing missed after that.
        var main = saved.Tracks[0].Segments;
        Assert.True(main.Count >= 6);
        Assert.All(main, s => Assert.False(s.Discontinuity));
        Assert.Equal(main.Count, saved.Tracks[1].Segments.Count);
        Assert.Equal((main.Count * FramesPerPiece, main.Count * AudioFramesPerPiece), Samples(await JoinAsync(saved)));
    }

    [Fact]
    public async Task RecordingAgain_KeepsWhatWasRecorded_ThoughTheManifestHasMovedOn_AndMarksTheGap()
    {
        int jump = 0;
        ServeLiveTimeline("/live/", first: 0, window: 4, jump: () => Volatile.Read(ref jump));
        var plan = await Downloader().PlanAsync(FakeStreamServer.Url("/live/manifest.mpd"));
        string list = Path.Combine(Folder, "main", "segments.txt");

        using (var pause = new CancellationTokenSource())
        {
            var first = Downloader().DownloadAsync(plan, Folder, cancellationToken: pause.Token);
            await Wait.UntilAsync(() => File.Exists(list) && File.ReadAllLines(list).Length >= 4);
            await pause.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        }

        int recorded = File.ReadAllLines(list).Length;
        Volatile.Write(ref jump, 200); // Time passes: nothing recorded so far is listed any more.
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync(); // Stopped while paused: save what is there.
        var saved = await Downloader().DownloadAsync(plan, Folder, stopRecording: stopped.Token);

        var main = saved.Tracks[0].Segments;
        Assert.True(main.Count >= recorded + 4, $"{main.Count} pieces, {recorded} recorded before");
        Assert.Single(main, s => s.Discontinuity); // Where the pieces missed while paused were.
        Assert.True(main[recorded].Discontinuity);
        Assert.Equal(main.Count * FramesPerPiece, Samples(await JoinAsync(saved)).Video);
    }

    [Fact]
    public async Task ALiveTemplate_IsWorkedOutFromTheClock()
    {
        var clock = new TestClock(Start.AddSeconds(20));
        int fetches = 0;
        _server.Add("/clock/manifest.mpd", () =>
        {
            if (Interlocked.Increment(ref fetches) > 2)
                clock.Advance(TimeSpan.FromSeconds(1)); // A second passes between reloads (not between planning and the first load).
            return Mpd(Period(NumberTemplate, ("v720", 720, 3_000_000, H264)),
                $"""type="dynamic" availabilityStartTime="{Start:yyyy-MM-ddTHH:mm:ssZ}" minimumUpdatePeriod="PT30S" timeShiftBufferDepth="PT8S" """);
        });
        AddPieces(_server, "/clock/v720/", 100, video: true, seed: 720);
        AddPieces(_server, "/clock/audio/", 100, video: false);
        using var stop = new CancellationTokenSource();

        var downloader = Downloader(clock: clock);
        var plan = await downloader.PlanAsync(FakeStreamServer.Url("/clock/manifest.mpd"));
        var recording = downloader.DownloadAsync(plan, Folder, stopRecording: stop.Token);
        await Wait.UntilAsync(() => Requested("/clock/v720/").Length >= 6);
        await stop.CancelAsync();
        var saved = await recording;

        // 20 s in, less a second's margin: pieces 1..19 have been made; recording starts three back, at 17.
        int[] video = Requested("/clock/v720/");
        Assert.Equal(17, video[0]);
        Assert.Equal(Enumerable.Range(17, video.Length), video);
        Assert.Equal(TimeSpan.FromSeconds(16), TimeSpan.FromTicks(saved.Tracks[0].Segments[0].SequenceNumber));
        Assert.Equal(saved.Tracks[0].Segments.Count * FramesPerPiece, Samples(await JoinAsync(saved)).Video);
    }

    [Fact]
    public async Task ALiveStreamThatEnds_IsSavedToItsEnd()
    {
        ServeLiveTimeline("/ends/", first: 0, window: 3, replace: fetch => fetch < 3 ? null
            : Mpd(Period("""<SegmentTemplate media="$RepresentationID$/$Number$.m4s" initialization="$RepresentationID$/init.mp4" timescale="1" startNumber="1" duration="1"/>""",
                ("v720", 720, 3_000_000, H264)), "type=\"static\" mediaPresentationDuration=\"PT7S\""));

        var downloader = Downloader();
        var saved = await downloader.DownloadAsync(await downloader.PlanAsync(FakeStreamServer.Url("/ends/manifest.mpd")), Folder);

        Assert.True(saved.WasLive);
        Assert.Equal(7, Requested("/ends/v720/").Max());
        Assert.Equal(TimeSpan.FromSeconds(6), TimeSpan.FromTicks(saved.Tracks[0].Segments[^1].SequenceNumber));
    }

    [Fact]
    public async Task ALiveStreamWithAKnownEnd_FinishesThere_ButAPeriodsLengthIsntTheEnd()
    {
        var clock = new TestClock(Start.AddSeconds(40));
        string Manifest(string duration) => Mpd(Period(NumberTemplate, ("v720", 720, 3_000_000, H264)).Replace("<Period id=\"p0\" start=\"PT0S\">", $"<Period id=\"p0\" start=\"PT0S\" {duration}>", StringComparison.Ordinal),
            $"""type="dynamic" availabilityStartTime="{Start:yyyy-MM-ddTHH:mm:ssZ}" timeShiftBufferDepth="PT30S" {(duration.Length == 0 ? "mediaPresentationDuration=\"PT25S\"" : "")}""");
        _server.Add("/ended/manifest.mpd", Manifest(""));
        _server.Add("/more/manifest.mpd", Manifest("duration=\"PT25S\""));
        AddPieces(_server, "/ended/v720/", 30, video: true, seed: 720);
        AddPieces(_server, "/ended/audio/", 30, video: false);
        AddPieces(_server, "/more/v720/", 30, video: true, seed: 720);
        AddPieces(_server, "/more/audio/", 30, video: false);

        var downloader = Downloader(clock: clock);
        var ended = await downloader.DownloadAsync(await downloader.PlanAsync(FakeStreamServer.Url("/ended/manifest.mpd")), Folder);
        var more = Downloader(clock: clock);
        var period = await more.DownloadAsync(await more.PlanAsync(FakeStreamServer.Url("/more/manifest.mpd")), _root.Combine("more"));

        Assert.Equal([23, 24, 25], Requested("/ended/v720/")); // Near the end, which has been reached: nothing more to wait for.
        Assert.Equal(2, _server.Count("/ended/manifest.mpd"));
        Assert.Equal(TimeSpan.FromSeconds(25), TimeSpan.FromTicks(ended.Tracks[0].Segments[^1].SequenceNumber) + ended.Tracks[0].Segments[^1].Duration);
        Assert.Equal([23, 24, 25], Requested("/more/v720/"));
        Assert.Equal(2 + DashDownloader.UnchangedReloadsToEnd, _server.Count("/more/manifest.mpd")); // Waited for another period.
        Assert.Equal(3, period.Tracks[0].Segments.Count);
    }

    [Fact]
    public async Task ALiveStreamThatStopsChanging_IsTakenToHaveEnded()
    {
        ServeLiveTimeline("/stuck/", first: 0, window: 3, step: 0);

        var downloader = Downloader();
        var saved = await downloader.DownloadAsync(await downloader.PlanAsync(FakeStreamServer.Url("/stuck/manifest.mpd")), Folder);

        Assert.Equal(3, saved.Tracks[0].Segments.Count);
        Assert.Equal(1 + 1 + DashDownloader.UnchangedReloadsToEnd, _server.Count("/stuck/manifest.mpd"));
    }

    [Fact]
    public async Task AManifestThatTurnsProtected_IsRefusedOnReload()
    {
        string drm = Mpd("""<Period><AdaptationSet mimeType="video/mp4"><ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cenc"/><Representation id="v720" bandwidth="1"/></AdaptationSet></Period>""");
        ServeLiveTimeline("/turns/", first: 0, window: 3, replace: fetch => fetch >= 3 ? drm : null);

        var downloader = Downloader();
        var plan = await downloader.PlanAsync(FakeStreamServer.Url("/turns/manifest.mpd"));
        var refused = await Assert.ThrowsAsync<ContentProtectedException>(() => downloader.DownloadAsync(plan, Folder));

        Assert.Equal(ContentProtectedException.ProtectedMessage, refused.Message);
        int pieces = Requested("/turns/v720/").Length;
        await Task.Delay(50);
        Assert.Equal(pieces, Requested("/turns/v720/").Length); // Nothing more is fetched.
    }

    [Fact]
    public async Task AProtectedInitSegment_IsRefused_WithNothingSaved()
    {
        Serve(_server, "/drm/", 3);
        _server.Add("/drm/v720/init.mp4", Mp4.Init(Mp4.Track(Mp4.VideoEntry("encv", Mp4.Sinf("avc1"))), Mp4.Pssh(Mp4.Widevine)));

        var downloader = Downloader();
        var plan = await downloader.PlanAsync(FakeStreamServer.Url("/drm/manifest.mpd"));
        var refused = await Assert.ThrowsAsync<ContentProtectedException>(() => downloader.DownloadAsync(plan, Folder));

        Assert.Equal(ProtectionStatus.Protected, refused.Check.Status);
        Assert.Empty(Requested("/drm/v720/"));
        Assert.Empty(Directory.GetFiles(Path.Combine(Folder, "main")));
    }

    [Fact]
    public async Task AProtectedPiece_IsRefused_AndNotSaved()
    {
        Serve(_server, "/drm/", 3);
        _server.Add("/drm/v720/2.m4s", Mp4.MediaSegment(TestData.RandomBytes(64), Mp4.FullBox("senc", new byte[8])));

        var downloader = Downloader(connections: 1);
        var plan = await downloader.PlanAsync(FakeStreamServer.Url("/drm/manifest.mpd"));
        await Assert.ThrowsAsync<ContentProtectedException>(() => downloader.DownloadAsync(plan, Folder));

        Assert.False(File.Exists(StreamFetcher.SegmentPath(Path.Combine(Folder, "main"), TimeSpan.FromSeconds(1).Ticks)));
        Assert.Empty(Directory.GetFiles(Folder, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ALocation_IsWhereTheManifestIsReloadedFrom()
    {
        ServeLiveTimeline("/moved/", first: 0, window: 3);
        string first = Mpd("<Location>/moved/manifest.mpd</Location><BaseURL>/moved/</BaseURL>" + Period(
            """<SegmentTemplate media="$RepresentationID$/$Number$.m4s" initialization="$RepresentationID$/init.mp4" timescale="1" startNumber="1"><SegmentTimeline><S t="0" d="1" r="2"/></SegmentTimeline></SegmentTemplate>""",
            ("v720", 720, 3_000_000, H264)), $"""type="dynamic" availabilityStartTime="{Start:yyyy-MM-ddTHH:mm:ssZ}" """);
        _server.Add("/old/manifest.mpd", first);
        using var stop = new CancellationTokenSource();

        var downloader = Downloader();
        var plan = await downloader.PlanAsync(FakeStreamServer.Url("/old/manifest.mpd"));
        var recording = downloader.DownloadAsync(plan, Folder, stopRecording: stop.Token);
        await Wait.UntilAsync(() => _server.Count("/moved/manifest.mpd") >= 2);
        await stop.CancelAsync();
        await recording;

        Assert.Equal(2, _server.Count("/old/manifest.mpd")); // Planning, and the first load; reloads go where it says.
    }

    [Fact]
    public async Task APeriodChange_IsADiscontinuity_AndTheSameRepresentationIsFollowed()
    {
        _server.Add("/periods/manifest.mpd", Mpd($"""
            <Period id="one" duration="PT2S"><AdaptationSet mimeType="video/mp4">
              <SegmentTemplate media="one/$RepresentationID$/$Number$.m4s" initialization="one/$RepresentationID$/init.mp4" duration="1"/>
              <Representation id="hd" bandwidth="3000000" height="720" codecs="{H264}"/><Representation id="sd" bandwidth="800000" height="360" codecs="{H264}"/>
            </AdaptationSet></Period>
            <Period id="two" duration="PT2S"><AdaptationSet mimeType="video/mp4">
              <SegmentTemplate media="two/$RepresentationID$/$Number$.m4s" initialization="two/$RepresentationID$/init.mp4" duration="1"/>
              <Representation id="advert-hd" bandwidth="2500000" height="720" codecs="{H264}"/><Representation id="advert-sd" bandwidth="700000" height="360" codecs="{H264}"/>
            </AdaptationSet></Period>
            """, "type=\"static\" mediaPresentationDuration=\"PT4S\""));
        AddPieces(_server, "/periods/one/sd/", 2, video: true);
        AddPieces(_server, "/periods/two/advert-sd/", 2, video: true);

        var downloader = Downloader();
        var plan = await downloader.PlanAsync(FakeStreamServer.Url("/periods/manifest.mpd"), maxHeight: 400);
        var saved = await downloader.DownloadAsync(plan, Folder);

        var track = Assert.Single(saved.Tracks);
        Assert.Equal([false, false, true, false], track.Segments.Select(s => s.Discontinuity));
        Assert.Equal([0.0, 1, 2, 3], track.Segments.Select(s => TimeSpan.FromTicks(s.SequenceNumber).TotalSeconds));
        Assert.NotEqual(track.Segments[1].InitPath, track.Segments[2].InitPath);
        Assert.Equal(4 * FramesPerPiece, Assert.Single((await JoinAsync(saved)).Tracks).Samples.Count);
    }

    [Fact]
    public async Task AWebMFile_IsCutIntoWholeClusters_ByItsCues()
    {
        var (file, initEnd, cuesEnd, clusters) = WebMFile(3);
        _server.Add("/webm/video.webm", file);
        _server.Add("/webm/manifest.mpd", Mpd($"""
            <Period><AdaptationSet mimeType="video/webm"><Representation id="vp9" bandwidth="1" height="720" codecs="vp09.00.31.08">
              <BaseURL>video.webm</BaseURL><SegmentBase indexRange="{initEnd}-{cuesEnd - 1}"><Initialization range="0-{initEnd - 1}"/></SegmentBase>
            </Representation></AdaptationSet></Period>
            """, "type=\"static\" mediaPresentationDuration=\"PT3S\""));

        var downloader = Downloader();
        var plan = await downloader.PlanAsync(FakeStreamServer.Url("/webm/manifest.mpd"));
        var saved = await downloader.DownloadAsync(plan, Folder);

        Assert.Equal(StreamContainer.WebM, plan.Container);
        var track = Assert.Single(saved.Tracks);
        Assert.Equal(file[..initEnd], await File.ReadAllBytesAsync(track.Segments[0].InitPath!));
        Assert.Equal(3, track.Segments.Count);
        for (int i = 0; i < 3; i++)
            Assert.Equal(clusters[i], await File.ReadAllBytesAsync(track.Segments[i].Path));
        Assert.Equal([0.0, 1, 2], track.Segments.Select(s => TimeSpan.FromTicks(s.SequenceNumber).TotalSeconds));
        Assert.Equal([1.0, 1, 1], track.Segments.Select(s => s.Duration.TotalSeconds)); // The last from the file's duration.
    }

    /// <summary>
    /// A WebM file as DASH on-demand streams have it: header, Segment (Info, Tracks, Cues, then the clusters), each
    /// cluster a second long. Returns where the init bytes and the Cues end, and each cluster's bytes.
    /// </summary>
    private static (byte[] File, int InitEnd, int CuesEnd, List<byte[]> Clusters) WebMFile(int count)
    {
        var clusters = Enumerable.Range(0, count)
            .Select(i => WebM.Element(WebM.Cluster, WebM.Element(WebM.Timecode, U16((ushort)(i * 1000))), WebM.Element(WebM.SimpleBlock, [0x81, 0, 0, 0x80, .. TestData.RandomBytes(50, i)])))
            .ToList();
        byte[] info = WebM.Element(WebM.Info, WebM.Element(WebM.TimecodeScale, [0x0F, 0x42, 0x40]), WebM.Element(0x4489, F64(count * 1000.0)));
        byte[] tracks = WebM.Element(WebM.Tracks, WebM.Track(1, "V_VP9"));
        byte[] Cues(long[] positions) => WebM.Element(0x1C53BB6B, [.. positions.Select((p, i) =>
            WebM.Element(0xBB, WebM.Element(0xB3, U16((ushort)(i * 1000))), WebM.Element(0xB7, WebM.Uint(0xF7, 1), WebM.Element(0xF1, U64((ulong)p)))))
            .SelectMany(b => b)]);

        int cuesLength = Cues(new long[count]).Length;
        long first = info.Length + tracks.Length + cuesLength; // From the Segment's data start.
        var positions = new long[count];
        for (int i = 0; i < count; i++)
            positions[i] = first + clusters.Take(i).Sum(c => c.Length);
        byte[] segment = WebM.Element(WebM.Segment, [info, tracks, Cues(positions), .. clusters]);
        byte[] file = [.. WebM.Header(), .. segment];
        int segmentData = WebM.Header().Length + 4 + 8;
        int initEnd = segmentData + info.Length + tracks.Length;
        return (file, initEnd, initEnd + cuesLength, clusters);
    }

    private static byte[] U16(ushort value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] U64(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] F64(double value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(bytes, value);
        return bytes;
    }
}
