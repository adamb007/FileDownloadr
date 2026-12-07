using System.Text;
using FileDownloadr.Core.Tests.Infrastructure;
using static FileDownloadr.Core.Tests.Streams.Remux.TsBuilder;

namespace FileDownloadr.Core.Tests.Streams.Remux;

/// <summary>
/// A small HLS stream that can really be saved: H.264 video and AAC audio in MPEG-TS segments, each carrying on from the
/// one before, so any run of them joins into a playable MP4.
/// </summary>
internal static class SampleStream
{
    public const int FramesPerSegment = 6;
    public const int AudioFramesPerSegment = 10;

    /// <summary>Segment <paramref name="n"/>: a keyframe (with the parameter sets) and five more pictures, and ten AAC frames.</summary>
    public static byte[] Segment(int n) => Segment(n, hevc: false);

    public static byte[] Segment(int n, bool hevc)
    {
        long videoStart = 900_000 + (long)n * FramesPerSegment * 3000; // 30 fps on the 90 kHz clock.
        var video = Enumerable.Range(0, FramesPerSegment).Select(i =>
        {
            long time = videoStart + i * 3000L;
            byte[] picture = i == 0
                ? hevc ? AnnexB(HevcAud, HevcVps(), HevcSps(320, 240), HevcPps(), HevcSlice(HevcIdr, 80, n * 100 + i)) : AnnexB(Aud, Sps(66, 20, 15), Pps(), Slice(idr: true, 80, n * 100 + i))
                : hevc ? AnnexB(HevcAud, HevcSlice(HevcTrail, 40, n * 100 + i)) : AnnexB(Aud, Slice(idr: false, 40, n * 100 + i));
            return (VideoPid, Pes(0xE0, time, null, picture, bounded: false));
        });

        long audioStart = 900_000 + (long)n * AudioFramesPerSegment * 1920; // 1024 samples at 48 kHz.
        var frames = Enumerable.Range(0, AudioFramesPerSegment).Select(i => Adts(TestData.RandomBytes(30, 50_000 + n * 100 + i))).ToList();
        var times = Enumerable.Range(0, AudioFramesPerSegment).Select(i => audioStart + i * 1920L).ToList();
        return TsBuilder.Segment(hevc ? HevcAndAac : H264AndAac, [.. video, .. AudioPes(frames, times, chunk: 0)]);
    }

    /// <summary>A media playlist of segments <c>{n}.ts</c>, ended unless it is live.</summary>
    public static string Playlist(IEnumerable<int> segments, bool ended = true)
    {
        var list = segments.ToList();
        var text = new StringBuilder($"#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-MEDIA-SEQUENCE:{(list.Count > 0 ? list[0] : 0)}\n");
        foreach (int n in list)
            text.Append($"#EXTINF:0.2,\n{n}.ts\n");
        if (ended)
            text.Append("#EXT-X-ENDLIST\n");
        return text.ToString();
    }

    /// <summary>Serves a stream of <paramref name="count"/> segments in <paramref name="folder"/> (such as "/show/720p/"),
    /// its playlist as index.m3u8.</summary>
    public static void Serve(FakeStreamServer server, string folder, int count, bool hevc = false)
    {
        server.Add(folder + "index.m3u8", Playlist(Enumerable.Range(0, count)));
        AddSegments(server, folder, count, hevc);
    }

    public static void AddSegments(FakeStreamServer server, string folder, int count, bool hevc = false)
    {
        for (int n = 0; n < count; n++)
            server.Add($"{folder}{n}.ts", Segment(n, hevc));
    }

    /// <summary>A master playlist offering the given qualities, each in its own folder ("1080p/index.m3u8").</summary>
    public static string Master(params (int Height, long Bandwidth, string Codecs)[] qualities) =>
        "#EXTM3U\n" + string.Concat(qualities.Select(q =>
            $"#EXT-X-STREAM-INF:BANDWIDTH={q.Bandwidth},RESOLUTION={q.Height * 16 / 9}x{q.Height},CODECS=\"{q.Codecs}\"\n{q.Height}p/index.m3u8\n"));

    public const string H264Aac = "avc1.42c00d,mp4a.40.2";

    public const string HevcAac = "hvc1.1.6.L120.90,mp4a.40.2";
}
