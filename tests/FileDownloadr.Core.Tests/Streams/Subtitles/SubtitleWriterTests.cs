using System.Text;
using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Mp4;
using FileDownloadr.Core.Streams.Subtitles;
using FileDownloadr.Core.Tests.Infrastructure;
using FileDownloadr.Core.Tests.Streams.Remux;
using static FileDownloadr.Core.Tests.Streams.Mp4;

namespace FileDownloadr.Core.Tests.Streams.Subtitles;

public sealed class SubtitleWriterTests : IDisposable
{
    private readonly TestDirectory _root = new();
    private int _pieces;

    public void Dispose() => _root.Dispose();

    private static TimeSpan S(double seconds) => TimeSpan.FromMilliseconds(Math.Round(seconds * 1000));

    private static readonly StreamSubtitleTrack English = new() { Language = "en" };

    /// <summary>A saved piece: <paramref name="key"/> is its number (HLS) or its start in ticks (DASH).</summary>
    private SavedSegment Piece(byte[] data, long key = 0, string? init = null, bool wholeFile = false)
    {
        string path = _root.Combine($"{_pieces++}.seg");
        File.WriteAllBytes(path, data);
        return new SavedSegment(key, path, wholeFile ? path : init, S(2), false);
    }

    private SavedSegment Piece(string text, long key = 0, bool wholeFile = false) => Piece(Encoding.UTF8.GetBytes(text), key, null, wholeFile);

    private async Task<(string? Extension, string Text)> WriteAsync(
        IEnumerable<SavedSegment> pieces, bool dash, double origin, SubtitleOutput output = SubtitleOutput.AsSent)
    {
        string path = _root.Combine($"out-{Guid.NewGuid():N}");
        string? extension = await SubtitleWriter.WriteAsync(new SavedSubtitles(English, [.. pieces]), output, dash, S(origin), path, default);
        return (extension, File.Exists(path) ? File.ReadAllText(path) : "");
    }

    private static List<SubtitleCue> Cues(string vtt) => [.. WebVtt.Read(vtt).Cues];

    private static string Vtt(string header, params string[] cues) =>
        $"WEBVTT\n{header}\n\n" + string.Join("\n\n", cues) + "\n";

    // HLS

    [Fact]
    public async Task HlsPieces_AreTimedByTheirTimestampMap_FromTheVideosStart_AndRepeatedCuesJoined()
    {
        // The video starts at MPEG-TS time 10 s (900000); every piece maps cue time 0 to it, as packagers usually do.
        const string Map = "X-TIMESTAMP-MAP=MPEGTS:900000,LOCAL:00:00:00.000";
        var pieces = new[]
        {
            Piece(Vtt(Map, "00:00:01.000 --> 00:00:02.000\nOne", "00:00:01.800 --> 00:00:02.000 line:0\nAcross")),
            Piece(Vtt(Map, "00:00:02.000 --> 00:00:02.600 line:0\nAcross", "00:00:03.000 --> 00:00:04.000\nTwo")),
            Piece(Vtt("X-TIMESTAMP-MAP=LOCAL:00:00:10.000,MPEGTS:1350000", "00:00:10.000 --> 00:00:11.000\nThree")), // 15 s - 10 s.
        };

        var (extension, text) = await WriteAsync(pieces, dash: false, origin: 10);

        Assert.Equal(".vtt", extension);
        Assert.Equal(
        [
            new SubtitleCue(S(1), S(2), "One"),
            new SubtitleCue(S(1.8), S(2.6), "Across", "line:0"),
            new SubtitleCue(S(3), S(4), "Two"),
            new SubtitleCue(S(5), S(6), "Three"),
        ], Cues(text));
    }

    [Fact]
    public async Task ATimestampMap_JustPastTheWrap_IsTakenNearTheVideosStart()
    {
        // The video starts at 95443 s, under a second before the 33-bit clock wraps (at 95443.7176 s); the map's
        // timestamp, 25408, is after the wrap: 95444 s.
        var piece = Piece(Vtt("X-TIMESTAMP-MAP=MPEGTS:25408,LOCAL:00:00:00.000", "00:00:00.500 --> 00:00:01.000\nAfter the wrap"));

        var (_, text) = await WriteAsync([piece], dash: false, origin: 95443);

        var cue = Assert.Single(Cues(text));
        Assert.Equal((S(1.5), S(2)), (cue.Start, cue.End));
    }

    [Fact]
    public async Task WithoutATimestampMap_CuesAreTimedFromTheVideosStart()
    {
        var (_, text) = await WriteAsync([Piece(Vtt("", "00:00:01.000 --> 00:00:02.000\nOne"))], dash: false, origin: 10);

        Assert.Equal([new SubtitleCue(S(1), S(2), "One")], Cues(text));
    }

    [Fact]
    public async Task CuesOverBeforeTheVideoStarts_AreLeftOut_AndOneRunningOnStartsAtZero()
    {
        const string Map = "X-TIMESTAMP-MAP=MPEGTS:0,LOCAL:00:00:00.000";
        var piece = Piece(Vtt(Map, "00:00:01.000 --> 00:00:02.000\nGone", "00:00:04.000 --> 00:00:06.000\nCut", "00:00:07.000 --> 00:00:08.000\nKept"));

        var (_, text) = await WriteAsync([piece], dash: false, origin: 5);

        Assert.Equal([new SubtitleCue(TimeSpan.Zero, S(1), "Cut"), new SubtitleCue(S(2), S(3), "Kept")], Cues(text));
    }

    [Fact]
    public async Task StylesAndRegions_FromTheFirstPiece_AreKept()
    {
        var piece = Piece(Vtt("", "STYLE\n::cue { color: lime }", "00:00:01.000 --> 00:00:02.000\nOne"));

        var (_, text) = await WriteAsync([piece], dash: false, origin: 0);

        Assert.Equal("WEBVTT\n\nSTYLE\n::cue { color: lime }\n\n00:00:01.000 --> 00:00:02.000\nOne\n", text);
    }

    [Fact]
    public async Task AsSubRip_TheSameCuesAreWritten()
    {
        var piece = Piece(Vtt("", "00:00:01.000 --> 00:00:02.000 line:0\n<i>One</i> &amp; <c.x>two</c>"));

        var (extension, text) = await WriteAsync([piece], dash: false, origin: 0, SubtitleOutput.Srt);

        Assert.Equal(".srt", extension);
        Assert.Equal("1\r\n00:00:01,000 --> 00:00:02,000\r\n<i>One</i> & two\r\n", text);
    }

    [Fact]
    public async Task NoCues_NoFile()
    {
        var (extension, text) = await WriteAsync([Piece("WEBVTT\n\nNOTE nothing here\n")], dash: false, origin: 0);

        Assert.Null(extension);
        Assert.Equal("", text);
    }

    // DASH

    [Fact]
    public async Task ADashFile_IsTimedFromItsPeriod_AndTemplatedPiecesFromTheManifestsTimeline()
    {
        // A whole file in a period starting at 30 s; the video was saved from 30 s.
        var whole = Piece(Vtt("", "00:00:01.000 --> 00:00:02.000\nOne"), key: S(30).Ticks, wholeFile: true);
        var (_, fromPeriod) = await WriteAsync([whole], dash: true, origin: 30);
        Assert.Equal([new SubtitleCue(S(1), S(2), "One")], Cues(fromPeriod));

        // Pieces of a template: cue times on the manifest's timeline; the video was saved from 4 s.
        var pieces = new[]
        {
            Piece(Vtt("", "00:00:04.500 --> 00:00:05.000\nA"), key: S(4).Ticks),
            Piece(Vtt("", "00:00:06.500 --> 00:00:07.000\nB"), key: S(6).Ticks),
        };
        var (_, fromTimeline) = await WriteAsync(pieces, dash: true, origin: 4);
        Assert.Equal([new SubtitleCue(S(0.5), S(1), "A"), new SubtitleCue(S(2.5), S(3), "B")], Cues(fromTimeline));
    }

    private static byte[] WebVttEntry() => Box("wvtt", new byte[6], Fmp4Builder.U16(1), Box("vttC", Ascii("WEBVTT")));

    private static byte[] StppEntry() => Box("stpp", new byte[6], Fmp4Builder.U16(1), Ascii("http://www.w3.org/ns/ttml\0\0\0"));

    private static byte[] TextInit(byte[] entry) => Fmp4Builder.Init(1000, new Fmp4Builder.Track(1, "text", 1000, entry));

    private static byte[] Cue(string text, string settings = "", string id = "") =>
        Box("vttc", [.. id.Length > 0 ? [Box("iden", Ascii(id))] : Array.Empty<byte[]>(),
            .. settings.Length > 0 ? [Box("sttg", Ascii(settings))] : Array.Empty<byte[]>(), Box("payl", Encoding.UTF8.GetBytes(text))]);

    [Fact]
    public async Task WebVttInMp4_IsReadFromItsSamples_AndTimedFromThePiecesStart()
    {
        string init = _root.Combine("init.mp4");
        File.WriteAllBytes(init, TextInit(WebVttEntry()));
        // Media time 100 s (a presentation time offset), which is 10 s on the manifest's timeline.
        byte[] segment = Fmp4Builder.Segment(new Fmp4Builder.Fragment(1, 100_000,
        [
            new Fmp4Builder.Sample(Cue("Hi", "line:0", "c1"), 1000),
            new Fmp4Builder.Sample(Box("vtte"), 500),
            new Fmp4Builder.Sample([.. Cue("Bye"), .. Cue("Both")], 1000),
            new Fmp4Builder.Sample(Cue("Both"), 500),
        ]));

        var (extension, dash) = await WriteAsync([Piece(segment, key: S(10).Ticks, init)], dash: true, origin: 10);
        var (_, hls) = await WriteAsync([Piece(segment, init: init)], dash: false, origin: 100);

        Assert.Equal(".vtt", extension);
        List<SubtitleCue> expected =
        [
            new(S(0), S(1), "Hi", "line:0", "c1"),
            new(S(1.5), S(2.5), "Bye"),
            new(S(1.5), S(3), "Both"),
        ];
        Assert.Equal(expected, Cues(dash));
        Assert.Equal(expected, Cues(hls));
    }

    [Fact]
    public async Task TtmlInMp4_IsRead_WhetherItsTimesAreTheTracksOrTheSamples()
    {
        string init = _root.Combine("init.mp4");
        File.WriteAllBytes(init, TextInit(StppEntry()));
        static byte[] Document(string begin, string end) => Encoding.UTF8.GetBytes(
            $"""<tt xmlns="http://www.w3.org/ns/ttml"><body><div><p begin="{begin}" end="{end}">Text</p></div></body></tt>""");
        byte[] trackTimes = Fmp4Builder.Segment(new Fmp4Builder.Fragment(1, 100_000, [new Fmp4Builder.Sample(Document("100.5s", "101s"), 2000)]));
        byte[] sampleTimes = Fmp4Builder.Segment(new Fmp4Builder.Fragment(1, 102_000, [new Fmp4Builder.Sample(Document("0.5s", "1s"), 2000)]));

        var (extension, text) = await WriteAsync(
            [Piece(trackTimes, key: S(10).Ticks, init), Piece(sampleTimes, key: S(12).Ticks, init)], dash: true, origin: 10);

        Assert.Equal(".ttml", extension);
        var cues = Ttml.Read(Encoding.UTF8.GetBytes(text));
        Assert.Equal([new SubtitleCue(S(0.5), S(1), "Text"), new SubtitleCue(S(2.5), S(3), "Text")], cues);
    }

    [Fact]
    public async Task OneTtmlDocument_NeedingNoChange_IsKeptExactlyAsSent()
    {
        byte[] sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Streams", "Samples", "subtitles", "imsc.ttml"));

        var (extension, kept) = await WriteAsync([Piece(sample, key: 0, wholeFile: true)], dash: true, origin: 0);
        var (_, moved) = await WriteAsync([Piece(sample, key: S(60).Ticks, wholeFile: true)], dash: true, origin: 0);

        Assert.Equal(".ttml", extension);
        Assert.Equal(Encoding.UTF8.GetString(sample), kept);
        Assert.NotEqual(Encoding.UTF8.GetString(sample), moved); // Its times had to change: written again.
        Assert.Equal(S(61), Ttml.Read(Encoding.UTF8.GetBytes(moved))[0].Start);
    }

    // Protection and failures

    [Fact]
    public async Task APieceThatFailsTheCheck_IsRefused()
    {
        string init = _root.Combine("protected.mp4");
        File.WriteAllBytes(init, Init(Track(VideoEntry("enct", Sinf("wvtt")))));

        await Assert.ThrowsAsync<ContentProtectedException>(() => WriteAsync([Piece("WEBVTTX\n\n")], dash: false, origin: 0));
        byte[] segment = Fmp4Builder.Segment(new Fmp4Builder.Fragment(1, 0, [new Fmp4Builder.Sample(Cue("Hidden"), 1000)]));
        await Assert.ThrowsAsync<ContentProtectedException>(() => WriteAsync([Piece(segment, init: init)], dash: false, origin: 0));
    }

    [Fact]
    public async Task WriteAll_NamesEachFile_AndLeavesOutOnesThatCantBeRead()
    {
        var segments = new SavedTrack(StreamTrackKind.Main, [new SavedSegment(0, _root.Combine("missing.seg"), null, S(2), false)]);
        SavedSubtitles Track(StreamSubtitleTrack track, string text) => new(track, [Piece(text)]);
        string good = Vtt("", "00:00:01.000 --> 00:00:02.000\nOne");
        var download = new SavedStream([segments], 0, false)
        {
            Subtitles =
            [
                Track(English, good),
                Track(English with { IsForHearingImpaired = true }, good),
                Track(English with { IsForced = true }, good),
                Track(English, good),
                Track(new StreamSubtitleTrack { Language = "pt/BR" }, good),
                Track(new StreamSubtitleTrack(), good),
                Track(English, """<tt xmlns="http://www.w3.org/ns/ttml"><body><p begin="soon">Bad</p></body></tt>"""),
            ],
        };

        var files = await SubtitleWriter.WriteAllAsync(download, SubtitleOutput.AsSent, dash: true, _root.Combine("work"));

        Assert.Equal([".en.vtt", ".en.sdh.vtt", ".en.forced.vtt", ".en.2.vtt", ".ptBR.vtt", ".und.vtt"], files.Select(f => f.Suffix));
        Assert.All(files, f => Assert.Equal(Cues(good), Cues(File.ReadAllText(f.Path))));
    }
}
