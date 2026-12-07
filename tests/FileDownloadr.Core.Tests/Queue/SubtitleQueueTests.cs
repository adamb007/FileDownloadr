using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Queue;
using FileDownloadr.Core.Storage;
using FileDownloadr.Core.Streams.Subtitles;
using FileDownloadr.Core.Tests.Infrastructure;
using FileDownloadr.Core.Tests.Streams.Dash;
using FileDownloadr.Core.Tests.Streams.Remux;

namespace FileDownloadr.Core.Tests.Queue;

/// <summary>A stream's subtitles, saved beside it when asked for: every language, timed from the video's start.</summary>
public sealed class SubtitleQueueTests : IAsyncLifetime
{
    private readonly FakeStreamServer _server = new();
    private readonly TestDirectory _root = new();
    private readonly HttpClient _http;
    private readonly DownloadDatabase _database;
    private readonly DownloadEngine _engine;
    private DownloadManager? _manager;

    public SubtitleQueueTests()
    {
        _http = new HttpClient(_server);
        _database = new DownloadDatabase(_root.Combine("data", "downloads.db"));
        _engine = new DownloadEngine(_http, _database.States, _root.Combine("temp"), EngineHarness.FastOptions)
        {
            StreamReloadInterval = TimeSpan.FromMilliseconds(20),
        };
    }

    private string Downloads => _root.Combine("downloads");

    private DownloadManager Manager => _manager!;

    public async Task InitializeAsync()
    {
        _manager = await DownloadManager.LoadAsync(_engine, _database.History);
        _manager.Start();
    }

    public async Task DisposeAsync()
    {
        if (_manager is not null)
            await _manager.DisposeAsync();
        _http.Dispose();
        _root.Dispose();
    }

    private Task<DownloadItem> AddAsync(string path, SubtitleOutput subtitles, StreamOutput output = StreamOutput.Remux) =>
        Manager.AddAsync(new DownloadRequest
        {
            Url = FakeStreamServer.Url(path),
            DestinationDirectory = Downloads,
            Subtitles = subtitles,
            StreamOutput = output,
        });

    private async Task<DownloadItem> FinishedAsync(Guid id)
    {
        await Wait.UntilAsync(() => Manager.Find(id)?.Status is DownloadStatus.Completed or DownloadStatus.Failed);
        var item = Manager.Find(id)!;
        Assert.True(item.Status == DownloadStatus.Completed, item.Error);
        return item;
    }

    private string[] SavedFiles() => [.. Directory.GetFiles(Downloads).Select(Path.GetFileName).Order(StringComparer.Ordinal).OfType<string>()];

    private static List<SubtitleCue> Cues(string path) => [.. WebVtt.Read(File.ReadAllText(path)).Cues];

    /// <summary>An HLS stream (the video from MPEG-TS time 10 s) with English and forced French subtitles in WebVTT
    /// pieces mapped to that time, and German subtitles whose playlist isn't there.</summary>
    private void ServeHls()
    {
        _server.Add("/show/master.m3u8", """
            #EXTM3U
            #EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID="subs",NAME="English",LANGUAGE="en",DEFAULT=YES,URI="subs/en.m3u8"
            #EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID="subs",NAME="Français",LANGUAGE="fr",FORCED=YES,URI="subs/fr.m3u8"
            #EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID="subs",NAME="Deutsch",LANGUAGE="de",URI="subs/missing.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360,CODECS="avc1.42c00d,mp4a.40.2",SUBTITLES="subs"
            360p/index.m3u8
            """);
        SampleStream.Serve(_server, "/show/360p/", 3);
        foreach (string language in new[] { "en", "fr" })
        {
            _server.Add($"/show/subs/{language}.m3u8",
                "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:0.3,\n" + language + "0.vtt\n#EXTINF:0.3,\n" + language + "1.vtt\n#EXT-X-ENDLIST\n");
            const string Map = "WEBVTT\nX-TIMESTAMP-MAP=MPEGTS:900000,LOCAL:00:00:00.000\n\n";
            _server.Add($"/show/subs/{language}0.vtt", Map + $"00:00:00.100 --> 00:00:00.300\n{language}: hello\n");
            _server.Add($"/show/subs/{language}1.vtt", Map + $"00:00:00.300 --> 00:00:00.500\n{language}: goodbye\n");
        }
    }

    [Fact]
    public async Task HlsSubtitles_AreSavedBesideTheVideo_ByLanguage_AndOneThatCantBeHad_IsLeftOut()
    {
        ServeHls();

        var added = await AddAsync("/show/master.m3u8", SubtitleOutput.AsSent);
        var done = await FinishedAsync(added.Id);

        Assert.Equal(Path.Combine(Downloads, "show.mp4"), done.FinalPath);
        Assert.Equal(["show.en.vtt", "show.fr.forced.vtt", "show.mp4"], SavedFiles());
        Assert.Equal(
            [new SubtitleCue(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(300), "en: hello"),
             new SubtitleCue(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(500), "en: goodbye")],
            Cues(Path.Combine(Downloads, "show.en.vtt")));
        Assert.Empty(Directory.GetFiles(_root.Combine("temp"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task AsSubRip_TheSubtitlesAreConverted_AlsoBesideAStreamInItsOwnFormat()
    {
        ServeHls();

        var added = await AddAsync("/show/master.m3u8", SubtitleOutput.Srt, StreamOutput.Original);
        await FinishedAsync(added.Id);

        Assert.Equal(["show.en.srt", "show.fr.forced.srt", "show.ts"], SavedFiles());
        Assert.Equal("1\r\n00:00:00,100 --> 00:00:00,300\r\nen: hello\r\n\r\n2\r\n00:00:00,300 --> 00:00:00,500\r\nen: goodbye\r\n",
            File.ReadAllText(Path.Combine(Downloads, "show.en.srt")));
    }

    [Fact]
    public async Task ByDefault_NoSubtitlesAreFetched()
    {
        ServeHls();

        var added = await AddAsync("/show/master.m3u8", SubtitleOutput.None);
        await FinishedAsync(added.Id);

        Assert.Equal(["show.mp4"], SavedFiles());
        Assert.DoesNotContain(_server.Requested, r => r.Contains("/subs/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProtectedSubtitles_RefuseTheWholeDownload()
    {
        ServeHls();
        _server.Add("/show/subs/fr.m3u8",
            "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"skd://key\",KEYFORMAT=\"com.apple.streamingkeydelivery\"\n#EXTINF:0.3,\nfr0.vtt\n#EXT-X-ENDLIST\n");

        var added = await AddAsync("/show/master.m3u8", SubtitleOutput.AsSent);
        await Wait.UntilAsync(() => Manager.Find(added.Id)?.Status is DownloadStatus.Completed or DownloadStatus.Failed);

        var item = Manager.Find(added.Id)!;
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Contains("DRM", item.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(Downloads, "show.mp4")));
    }

    [Fact]
    public async Task DashSubtitles_FromATextAdaptationSet_AreSavedBesideTheVideo()
    {
        SampleDash.Serve(_server, "/dash/", 3);
        string manifest = SampleDash.Mpd(
            SampleDash.Period(SampleDash.NumberTemplate, ("v720", 720, 3_000_000, SampleDash.H264)).Replace("</Period>", """
                <AdaptationSet contentType="text" mimeType="text/vtt" lang="en">
                  <Role schemeIdUri="urn:mpeg:dash:role:2011" value="caption"/>
                  <Representation id="subs-en" bandwidth="1000"><BaseURL>subs/en.vtt</BaseURL></Representation>
                </AdaptationSet>
                <AdaptationSet contentType="text" mimeType="application/ttml+xml" lang="sv">
                  <Representation id="subs-sv" bandwidth="1000"><BaseURL>subs/sv.ttml</BaseURL></Representation>
                </AdaptationSet>
                <AdaptationSet contentType="text" mimeType="application/mp4" codecs="stpp.ttml.im1i" lang="ja">
                  <Representation id="subs-ja" bandwidth="1000"><BaseURL>subs/ja.mp4</BaseURL></Representation>
                </AdaptationSet>
              </Period>
              """, StringComparison.Ordinal),
            "type=\"static\" mediaPresentationDuration=\"PT3S\"");
        _server.Add("/dash/manifest.mpd", manifest);
        _server.Add("/dash/subs/en.vtt", "WEBVTT\n\n00:00:01.000 --> 00:00:02.000\nHello\n");
        const string Ttml = """<tt xmlns="http://www.w3.org/ns/ttml" xml:lang="sv"><body><div><p begin="1s" end="2s">Hej</p></div></body></tt>""";
        _server.Add("/dash/subs/sv.ttml", Ttml);

        var added = await AddAsync("/dash/manifest.mpd", SubtitleOutput.AsSent);
        await FinishedAsync(added.Id);

        Assert.Equal(["stream.en.sdh.vtt", "stream.mp4", "stream.sv.ttml"], SavedFiles());
        Assert.Equal([new SubtitleCue(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Hello")], Cues(Path.Combine(Downloads, "stream.en.sdh.vtt")));
        Assert.Equal(Ttml, File.ReadAllText(Path.Combine(Downloads, "stream.sv.ttml"))); // Kept exactly as sent.
        Assert.DoesNotContain("/dash/subs/ja.mp4", _server.Requested); // Pictures, not text: not offered.
    }
}
