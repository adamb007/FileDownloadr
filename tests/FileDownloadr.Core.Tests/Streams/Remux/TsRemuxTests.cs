using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Hls;
using FileDownloadr.Core.Streams.Mp4;
using FileDownloadr.Core.Tests.Infrastructure;
using static FileDownloadr.Core.Tests.Streams.Remux.TsBuilder;

namespace FileDownloadr.Core.Tests.Streams.Remux;

/// <summary>MPEG-TS and packed audio segments, joined into one MP4 without re-encoding.</summary>
public sealed class TsRemuxTests : IDisposable
{
    private const int FrameTicks = 3000; // 30 fps on the 90 kHz clock.
    private const int AacTicks = 1920; // 1024 samples at 48 kHz on the 90 kHz clock.
    private readonly TestDirectory _dir = new();
    private int _files;

    public void Dispose() => _dir.Dispose();

    private string Output => _dir.Combine("output.mp4");

    private string Save(byte[] data)
    {
        string path = _dir.Combine($"{++_files}.ts");
        File.WriteAllBytes(path, data);
        return path;
    }

    private HlsSavedTrack Track(HlsTrackKind kind, params byte[][] segments) => Track(kind, segments.Select(s => (s, false)).ToArray());

    private HlsSavedTrack Track(HlsTrackKind kind, params (byte[] Data, bool Discontinuity)[] segments) =>
        new(kind, [.. segments.Select((s, i) => new HlsSavedSegment(i, Save(s.Data), null, TimeSpan.FromSeconds(1), s.Discontinuity))]);

    private async Task<(byte[] File, Mp4Inspector.File Mp4)> RemuxAsync(params HlsSavedTrack[] tracks)
    {
        var container = await StreamRemuxer.RemuxAsync(new HlsDownloadResult(tracks, 0, false), Output);
        Assert.Equal(StreamContainer.Mp4, container);
        byte[] file = await File.ReadAllBytesAsync(Output);
        return (file, Mp4Inspector.Read(file));
    }

    private static byte[] SampleData(byte[] file, Mp4Inspector.Sample sample) => file.AsSpan((int)sample.Offset, sample.Size).ToArray();

    /// <summary>A picture: its NAL units as sent (with an access unit delimiter) and as MP4 should store them.</summary>
    private sealed record Picture(long Dts, long Pts, byte[][] Sent, byte[][] Stored, bool Sync);

    private static readonly byte[] HdSps = Sps(100, 120, 68, cropBottom: 8);
    private static readonly byte[] SmallSps = Sps(66, 80, 45);

    /// <summary>Pictures in decode order, with B-frame-like composition offsets; the first is a keyframe with the
    /// parameter sets, which MP4 keeps in the sample entry instead.</summary>
    private static List<Picture> Pictures(long start, int count, int seed, byte[]? sps = null)
    {
        int[] offsets = [6000, 9000, 3000];
        var pictures = new List<Picture>();
        for (int i = 0; i < count; i++)
        {
            long dts = start + i * FrameTicks;
            byte[] slice = Slice(idr: i == 0, 50 + (i * 37 % 300), seed * 100 + i);
            byte[][] sent = i == 0 ? [Aud, sps ?? HdSps, Pps(), UserDataSei, slice] : [Aud, slice];
            byte[][] stored = i == 0 ? [UserDataSei, slice] : [slice];
            pictures.Add(new Picture(dts, dts + offsets[i % 3], sent, stored, i == 0));
        }

        return pictures;
    }

    private static IEnumerable<(int, byte[])> VideoPes(IEnumerable<Picture> pictures) =>
        pictures.Select(p => (VideoPid, Pes(0xE0, p.Pts, p.Dts, AnnexB(p.Sent), bounded: false)));

    private static List<byte[]> AacFrames(int count, int seed) =>
        [.. Enumerable.Range(0, count).Select(i => TestData.RandomBytes(40 + (i * 13 % 90), seed * 1000 + i))];

    private static void AssertVideo(byte[] file, Mp4Inspector.Track track, IReadOnlyList<Picture> pictures)
    {
        Assert.Equal(pictures.Count, track.Samples.Count);
        for (int i = 0; i < pictures.Count; i++)
        {
            Assert.Equal(LengthPrefixed(pictures[i].Stored), SampleData(file, track.Samples[i]));
            Assert.Equal((int)(pictures[i].Pts - pictures[i].Dts), track.Samples[i].CompositionOffset);
            Assert.Equal(pictures[i].Sync, track.Samples[i].Sync);
        }
    }

    [Theory]
    [InlineData(900_000L)] // Ten seconds in.
    [InlineData(Wrap - 4 * FrameTicks)] // The 33-bit clock wraps during the first segment.
    public async Task H264AndAac_BecomeMp4_WithEveryFrameCopiedExactly(long start)
    {
        // Two segments; the audio starts 0.1 s after the first picture is shown, and its frames span PES packets.
        var pictures = new[] { Pictures(start, 6, 1), Pictures(start + 6 * FrameTicks, 6, 2) };
        var audio = new[] { AacFrames(9, 1), AacFrames(10, 2) };
        long audioStart = start + 6000 + 9000;
        var audioTimes = new[]
        {
            Enumerable.Range(0, 9).Select(i => audioStart + (long)i * AacTicks).ToList(),
            Enumerable.Range(9, 10).Select(i => audioStart + (long)i * AacTicks).ToList(),
        };
        byte[] Ts(int k) => Segment(H264AndAac,
            [.. VideoPes(pictures[k]), .. AudioPes([.. audio[k].Select(f => Adts(f))], audioTimes[k], chunk: 150)]);

        var (file, mp4) = await RemuxAsync(Track(HlsTrackKind.Main, Ts(0), Ts(1)));

        Assert.Equal(["ftyp", "moov", "mdat"], mp4.TopLevel);
        Assert.False(File.Exists(Output + ".samples")); // The temporary file is gone.
        var (v, a) = (mp4.Tracks[0], mp4.Tracks[1]);

        Assert.Equal(("vide", 90000u), (v.Handler, v.Timescale));
        Assert.Equal(["avc1"], v.EntryTypes);
        AssertVideo(file, v, [.. pictures[0], .. pictures[1]]);
        Assert.All(v.Samples, s => Assert.Equal(3000u, s.Duration));
        Assert.Equal(1920u << 16, v.Width);
        byte[] avc1 = v.Entries[0];
        Assert.Equal((1920, 1080), (avc1[32] << 8 | avc1[33], avc1[34] << 8 | avc1[35])); // Cropped from 1088.
        byte[] pps = Pps();
        byte[] avcC = [1, 100, 0, 40, 0xFF, 0xE1, 0, (byte)HdSps.Length, .. HdSps, 1, 0, (byte)pps.Length, .. pps, 0xFD, 0xF8, 0xF8, 0];
        Assert.Equal([.. "avcC"u8, .. avcC], avc1[^(avcC.Length + 4)..]);
        Assert.Equal([(333L, 6000L)], v.Edits); // Starts at the first picture shown: 0.4 s minus the B-frame delay.

        Assert.Equal(("soun", 48000u), (a.Handler, a.Timescale));
        Assert.Equal(["mp4a"], a.EntryTypes);
        Assert.Equal([.. audio[0], .. audio[1]], a.Samples.Select(s => SampleData(file, s))); // Without their ADTS headers.
        Assert.All(a.Samples, s => Assert.Equal(1024u, s.Duration));
        Assert.Contains((byte[])[0x05, 0x02, 0x11, 0x90], Windows(a.Entries[0], 4)); // AAC-LC, 48 kHz, stereo.
        Assert.Equal([(100L, -1L), (405L, 0L)], a.Edits); // Waits 0.1 s for the first picture.
    }

    private static IEnumerable<byte[]> Windows(byte[] data, int size) => Enumerable.Range(0, data.Length - size + 1).Select(i => data[i..(i + size)]);

    [Fact]
    public async Task ADiscontinuity_CarriesOnFromWhereTheLastSegmentEnded_WithTheNewPictureSize()
    {
        var first = Pictures(5_000_000, 6, 1);
        var second = Pictures(0, 6, 2, SmallSps); // The clock starts again, and so does the encoder.

        var (file, mp4) = await RemuxAsync(Track(HlsTrackKind.Main,
            (Segment(H264Only, VideoPes(first)), false), (Segment(H264Only, VideoPes(second)), true)));

        var v = mp4.Tracks.Single();
        AssertVideo(file, v, [.. first, .. second]);
        Assert.All(v.Samples, s => Assert.Equal(3000u, s.Duration));
        Assert.Equal(["avc1", "avc1"], v.EntryTypes);
        Assert.Equal([.. Enumerable.Repeat(1, 6), .. Enumerable.Repeat(2, 6)], v.Samples.Select(s => s.Description));
        Assert.Equal((1280, 720), (v.Entries[1][32] << 8 | v.Entries[1][33], v.Entries[1][34] << 8 | v.Entries[1][35]));
    }

    [Fact]
    public async Task PicturesSplitAcrossPesPackets_AreJoined_AndPicturesBeforeTheParameterSetsLeftOut()
    {
        var pictures = Pictures(900_000, 4, 1);
        byte[] whole = AnnexB(pictures[0].Sent);
        List<(int, byte[])> pes =
        [
            (VideoPid, Pes(0xE0, 890_000, null, AnnexB(Slice(false, 80, 9)), bounded: false)), // Can't be decoded.
            (VideoPid, Pes(0xE0, pictures[0].Pts, pictures[0].Dts, whole[..40], bounded: false)),
            (VideoPid, Pes(0xE0, null, null, whole[40..], bounded: false)), // No timestamp: the same picture.
            .. VideoPes(pictures.Skip(1)),
        ];

        var (file, mp4) = await RemuxAsync(Track(HlsTrackKind.Main, Segment(H264Only, pes)));

        AssertVideo(file, mp4.Tracks.Single(), pictures);
    }

    [Fact]
    public async Task RecoveryPoints_AndNonSquarePixels_AreKept()
    {
        byte[] sps = Sps(77, 45, 36, sar: (4, 3)); // 720x576 at 4:3 pixels: shown 960 wide.
        byte[] slice = Slice(false, 60, 1);
        var pes = new[]
        {
            (VideoPid, Pes(0xE0, 900_000, null, AnnexB(sps, Pps(), RecoveryPointSei, slice), bounded: false)),
            (VideoPid, Pes(0xE0, 903_000, null, AnnexB(Slice(false, 60, 2)), bounded: false)),
        };

        var (_, mp4) = await RemuxAsync(Track(HlsTrackKind.Main, Segment(H264Only, pes)));

        var v = mp4.Tracks.Single();
        Assert.Equal([true, false], v.Samples.Select(s => s.Sync));
        Assert.Equal(960u << 16, v.Width);
        Assert.Equal([.. "pasp"u8, 0, 0, 0, 4, 0, 0, 0, 3], v.Entries[0][^12..]);
        Assert.Empty(v.Edits); // No B-frames: nothing to skip.
    }

    [Fact]
    public async Task PackedAudio_InItsOwnTrack_StaysInSyncByItsId3Timestamp()
    {
        var pictures = Pictures(900_000, 6, 1);
        var frames = new[] { AacFrames(5, 1), AacFrames(5, 2) };
        long audioStart = 900_000 + 6000 + 3000; // 1/30 s after the first picture is shown.
        byte[] Packed(int k, long time) => [.. Id3Timestamp(time), .. frames[k].SelectMany(f => Adts(f))];

        var (file, mp4) = await RemuxAsync(
            Track(HlsTrackKind.Main, Segment(H264Only, VideoPes(pictures))),
            Track(HlsTrackKind.Audio, Packed(0, audioStart), Packed(1, audioStart + 5 * AacTicks + 100))); // Off by about 1 ms: not a gap.

        var a = mp4.Tracks[1];
        Assert.Equal([.. frames[0], .. frames[1]], a.Samples.Select(s => SampleData(file, s)));
        Assert.All(a.Samples, s => Assert.Equal(1024u, s.Duration));
        Assert.Equal((33L, -1L), a.Edits[0]);
    }

    [Fact]
    public async Task AGapInTheAudio_IsKept()
    {
        var frames = AacFrames(6, 1);
        long[] times = [0, AacTicks, 2 * AacTicks, 12 * AacTicks, 13 * AacTicks, 14 * AacTicks]; // Nine frames missing.

        var (_, mp4) = await RemuxAsync(Track(HlsTrackKind.Main,
            Segment([(0x0F, AudioPid, [])], AudioPes([.. frames.Select(f => Adts(f))], times, chunk: 0))));

        Assert.Equal([1024u, 1024u, 10 * 1024u, 1024u, 1024u, 1024u], mp4.Tracks.Single().Samples.Select(s => s.Duration));
    }

    public static TheoryData<string, byte, byte[], string, uint, uint, byte[]> AudioCodecs => new()
    {
        // MP3: MPEG-1 layer III, 128 kbit/s, 44.1 kHz; MP4 keeps its headers.
        { "mp3", 0x03, [], "mp4a", 44100, 1152, [0x04, 0x0D, 0x6B, 0x15] },
        // AC-3, 5.1 at 112 kbit/s, by stream type (ATSC) and by descriptor (DVB).
        { "ac3", 0x81, [], "ac-3", 48000, 1536, [.. "dac3"u8, 0x10, 0x3C, 0xE0] },
        { "ac3", 0x06, [0x6A, 0x01, 0x00], "ac-3", 48000, 1536, [.. "dac3"u8, 0x10, 0x3C, 0xE0] },
        // E-AC-3 stereo at 96 kbit/s: frames of six blocks, and of three (two to a sample).
        { "eac3", 0x87, [], "ec-3", 48000, 1536, [.. "dec3"u8, 0x03, 0x00, 0x20, 0x04, 0x00] },
        { "eac3-3", 0x06, [0x05, 0x04, .. "EAC3"u8], "ec-3", 48000, 1536, [.. "dec3"u8, 0x03, 0x00, 0x20, 0x04, 0x00] },
    };

    private static byte[] AudioFrame(string codec, int seed)
    {
        (byte[] header, int length) = codec switch
        {
            "mp3" => (new byte[] { 0xFF, 0xFB, 0x90, 0x44 }, 417),
            "ac3" => ([0x0B, 0x77, 0x12, 0x34, 0x0E, 0x40, 0xE1, 0x00], 448),
            "eac3" => ([0x0B, 0x77, 0x00, 0xBF, 0x34, 0x80], 384),
            _ => ([0x0B, 0x77, 0x00, 0x5F, 0x24, 0x80], 192),
        };
        byte[] body = TestData.RandomBytes(length - header.Length, seed);
        for (int i = 0; i < body.Length; i++)
            body[i] &= 0x7F; // No false frame headers.
        return [.. header, .. body];
    }

    [Theory]
    [MemberData(nameof(AudioCodecs))]
    public async Task OtherAudioCodecs_AreDescribedForMp4(string codec, byte streamType, byte[] descriptors, string entry, uint timescale, uint duration, byte[] config)
    {
        var frames = Enumerable.Range(0, 8).Select(i => AudioFrame(codec, i)).ToList();
        long tick = codec == "mp3" ? 1152L * 90000 / 44100 : codec == "eac3-3" ? 768 * 90000 / 48000 : 1536 * 90000 / 48000;
        var times = Enumerable.Range(0, 8).Select(i => i * tick).ToList();

        var (file, mp4) = await RemuxAsync(Track(HlsTrackKind.Main,
            Segment([(streamType, AudioPid, descriptors)], AudioPes(frames, times, chunk: 500, streamId: 0xBD))));

        var a = mp4.Tracks.Single();
        Assert.Equal((entry, timescale), (a.EntryTypes.Single(), a.Timescale));
        Assert.Contains(config, Windows(a.Entries[0], config.Length));
        var expected = codec == "eac3-3" ? frames.Chunk(2).Select(pair => (byte[])[.. pair[0], .. pair[1]]).ToList() : frames;
        Assert.Equal(expected, a.Samples.Select(s => SampleData(file, s)));
        Assert.All(a.Samples, s => Assert.Equal(duration, s.Duration));
    }

    [Theory]
    [InlineData(0x24, "H.265 (HEVC) video")]
    [InlineData(0x02, "MPEG-2 video")]
    [InlineData(0x90, "audio or video of MPEG-TS stream type 0x90")]
    public async Task VideoAndAudioThatCantBeSavedYet_AreRefused_NotLeftOut(byte streamType, string name)
    {
        var pes = new[] { (VideoPid, Pes(0xE0, 0, null, [1, 2, 3])) };
        var download = new HlsDownloadResult([Track(HlsTrackKind.Main, Segment([(streamType, VideoPid, [])], pes))], 0, false);

        var error = await Assert.ThrowsAsync<StreamFormatException>(() => StreamRemuxer.RemuxAsync(download, Output));

        Assert.Equal($"The stream couldn't be saved: its {name} in MPEG-TS can't be saved yet.", error.Message);
    }

    [Fact]
    public async Task OtherStreams_SuchAsTimedMetadata_AreLeftOut()
    {
        var pictures = Pictures(900_000, 3, 1);
        var pes = VideoPes(pictures).Append((0x102, Pes(0xBD, 900_000, null, [.. "ID3"u8, 4, 0, 0, 0, 0, 0, 0])));

        var (file, mp4) = await RemuxAsync(Track(HlsTrackKind.Main, Segment([(0x1B, VideoPid, []), (0x15, 0x102, [])], pes)));

        AssertVideo(file, mp4.Tracks.Single(), pictures);
    }

    [Fact]
    public async Task ASampleAesStream_IsRefusedAgain()
    {
        var pes = VideoPes(Pictures(0, 2, 1));
        var download = new HlsDownloadResult([Track(HlsTrackKind.Main, Segment([(0xDB, VideoPid, [])], pes))], 0, false);

        await Assert.ThrowsAsync<ContentProtectedException>(() => StreamRemuxer.RemuxAsync(download, Output));

        Assert.False(File.Exists(Output));
    }

    [Fact]
    public async Task ATrackMixingFragmentedMp4AndTs_IsRefused()
    {
        string init = Save(Fmp4Builder.Init(1000, new Fmp4Builder.Track(1, "vide", 90000, Fmp4Builder.VideoEntry())));
        byte[] fragment = Fmp4Builder.Segment(new Fmp4Builder.Fragment(1, 0, Fmp4Builder.Samples(2, 10, 3000, 1)));
        var track = new HlsSavedTrack(HlsTrackKind.Main,
        [
            new HlsSavedSegment(0, Save(fragment), init, TimeSpan.FromSeconds(1), false),
            new HlsSavedSegment(1, Save(Segment(H264Only, VideoPes(Pictures(0, 2, 1)))), null, TimeSpan.FromSeconds(1), false),
        ]);

        var error = await Assert.ThrowsAsync<StreamFormatException>(() => StreamRemuxer.RemuxAsync(new HlsDownloadResult([track], 0, false), Output));

        Assert.Contains("mixes fragmented MP4 and MPEG-TS", error.Message);
    }
}
