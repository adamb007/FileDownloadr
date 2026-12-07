using System.Text;
using FileDownloadr.Core.Tests.Infrastructure;
using static FileDownloadr.Core.Tests.Streams.Mp4;
using static FileDownloadr.Core.Tests.Streams.Remux.Fmp4Builder;

namespace FileDownloadr.Core.Tests.Streams.Dash;

/// <summary>
/// A small DASH stream that can really be saved: fragmented MP4 video (H.264) and audio (AAC) representations, one
/// second a piece, each piece carrying on from the one before, so any run of them joins into a playable MP4.
/// </summary>
internal static class SampleDash
{
    public const int FramesPerPiece = 5;
    public const int AudioFramesPerPiece = 10;
    public const uint VideoTimescale = 90_000;
    public const uint AudioTimescale = 48_000;
    public const string H264 = "avc1.64001f";
    public const string Aac = "mp4a.40.2";

    public static byte[] VideoInit() => Init(1000, new Track(1, "vide", VideoTimescale, VideoEntry()));

    public static byte[] AudioInit() => Init(1000, new Track(1, "soun", AudioTimescale, AudioEntry()));

    /// <summary>Video piece <paramref name="n"/> (from 0): a key frame and four more, 1 s from n s.</summary>
    public static byte[] VideoPiece(int n, int seed = 0) =>
        Segment(new Fragment(1, (ulong)n * VideoTimescale, Samples(FramesPerPiece, 40, VideoTimescale / FramesPerPiece, seed * 10_000 + n + 1, everyFrameSync: false)));

    public static byte[] AudioPiece(int n) =>
        Segment(new Fragment(1, (ulong)n * AudioTimescale, Samples(AudioFramesPerPiece, 12, AudioTimescale / AudioFramesPerPiece, 5000 + n)));

    /// <summary>A whole on-demand file: init, sidx and every piece, with where the init and index are.</summary>
    public static (byte[] File, string InitRange, string IndexRange, int[] PieceSizes) SingleFile(byte[] init, IEnumerable<byte[]> pieces, uint timescale)
    {
        var all = pieces.ToList();
        byte[] sidx = Sidx(timescale, 0, [.. all.Select(p => (p.Length, timescale))]);
        byte[] file = [.. init, .. sidx, .. all.SelectMany(p => p)];
        return (file, $"0-{init.Length - 1}", $"{init.Length}-{init.Length + sidx.Length - 1}", [.. all.Select(p => p.Length)]);
    }

    /// <summary>A segment index: each reference (size, duration), from <paramref name="firstOffset"/> after the box.</summary>
    public static byte[] Sidx(uint timescale, uint earliestTime, (int Size, uint Duration)[] references, uint firstOffset = 0, bool[]? isIndex = null) =>
        FullBox("sidx", U32(1), U32(timescale), U32(earliestTime), U32(firstOffset), U16(0), U16((ushort)references.Length),
            [.. references.SelectMany((r, i) => U32((uint)r.Size | (isIndex?[i] == true ? 0x80000000u : 0)).Concat(U32(r.Duration)).Concat(U32(0x90000000)))]);

    /// <summary>A static manifest.</summary>
    public static string Mpd(string periods, string attributes = "type=\"static\" mediaPresentationDuration=\"PT4S\"") =>
        $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" {attributes} minBufferTime="PT2S" profiles="urn:mpeg:dash:profile:isoff-live:2011">
        {periods}
        </MPD>
        """;

    /// <summary>A video adaptation set with the given representations ((id, height, bandwidth, codecs)), and an
    /// English AAC audio set (representation "audio"), all addressed by <paramref name="template"/>.</summary>
    public static string Period(string template, params (string Id, int Height, long Bandwidth, string Codecs)[] video) =>
        $"""
          <Period id="p0" start="PT0S">
            <AdaptationSet contentType="video" mimeType="video/mp4" segmentAlignment="true">
              {template}
              {string.Concat(video.Select(v => $"<Representation id=\"{v.Id}\" bandwidth=\"{v.Bandwidth}\" width=\"{v.Height * 16 / 9}\" height=\"{v.Height}\" frameRate=\"25\" codecs=\"{v.Codecs}\"/>"))}
            </AdaptationSet>
            <AdaptationSet contentType="audio" mimeType="audio/mp4" lang="en">
              <Role schemeIdUri="urn:mpeg:dash:role:2011" value="main"/>
              {template}
              <Representation id="audio" bandwidth="128000" codecs="{Aac}" audioSamplingRate="48000"/>
            </AdaptationSet>
          </Period>
        """;

    /// <summary>Numbered pieces: <c>{id}/init.mp4</c> and <c>{id}/{n}.m4s</c> from 1, a second each.</summary>
    public const string NumberTemplate =
        """<SegmentTemplate media="$RepresentationID$/$Number$.m4s" initialization="$RepresentationID$/init.mp4" startNumber="1" timescale="1" duration="1"/>""";

    /// <summary>A static stream of <paramref name="count"/> seconds at <paramref name="folder"/> (such as "/show/"): its
    /// manifest as manifest.mpd, each video representation's pieces and the audio's.</summary>
    public static void Serve(FakeStreamServer server, string folder, int count, params (string Id, int Height, long Bandwidth, string Codecs)[] video)
    {
        if (video.Length == 0)
            video = [("v720", 720, 3_000_000, H264)];
        server.Add(folder + "manifest.mpd", Mpd(Period(NumberTemplate, video), $"type=\"static\" mediaPresentationDuration=\"PT{count}S\""));
        foreach (var v in video)
            AddPieces(server, $"{folder}{v.Id}/", count, video: true, seed: v.Height);
        AddPieces(server, folder + "audio/", count, video: false);
    }

    /// <summary>Init and pieces 1..<paramref name="count"/> (piece n holds second n - 1).</summary>
    public static void AddPieces(FakeStreamServer server, string folder, int count, bool video, int seed = 0, int first = 1)
    {
        server.Add(folder + "init.mp4", video ? VideoInit() : AudioInit());
        for (int n = first; n < first + count; n++)
            server.Add($"{folder}{n}.m4s", video ? VideoPiece(n - 1, seed) : AudioPiece(n - 1));
    }

    public static string Text(byte[] data) => Encoding.UTF8.GetString(data);
}

/// <summary>A clock that only moves when told to, for working out which live pieces exist.</summary>
internal sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    private long _ticks = start.UtcTicks;

    public DateTimeOffset Now => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}
