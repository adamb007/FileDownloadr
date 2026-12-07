using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Mp4;
using FileDownloadr.Core.Tests.Infrastructure;
using static FileDownloadr.Core.Tests.Streams.Remux.TsBuilder;
using Fmp4 = FileDownloadr.Core.Tests.Streams.Remux.Fmp4Builder;

namespace FileDownloadr.Core.Tests.Streams.Remux;

/// <summary>H.265 (HEVC) in MPEG-TS, joined into one MP4 (or MKV) with every picture copied unchanged.</summary>
public sealed class HevcTsRemuxTests : IDisposable
{
    private const int FrameTicks = 3000; // 30 fps on the 90 kHz clock.
    private const int AacTicks = 1920;
    private readonly TestDirectory _dir = new();
    private int _files;

    public void Dispose() => _dir.Dispose();

    private string Save(byte[] data, string extension = "ts")
    {
        string path = _dir.Combine($"{++_files}.{extension}");
        File.WriteAllBytes(path, data);
        return path;
    }

    private SavedTrack Track(StreamTrackKind kind, params (byte[] Data, bool Discontinuity)[] segments) =>
        new(kind, [.. segments.Select((s, i) => new SavedSegment(i, Save(s.Data), null, TimeSpan.FromSeconds(1), s.Discontinuity))]);

    private static readonly byte[] Vps = HevcVps();
    private static readonly byte[] HdSps = HevcSps(1920, 1088, crop: (0, 0, 0, 4)); // 1088 cropped by 8 rows to 1080.
    private static readonly byte[] Pps = HevcPps();

    private sealed record Picture(long Dts, long Pts, byte[][] Sent, byte[][] Stored, bool Sync);

    /// <summary>Pictures in decode order: an IRAP with the parameter sets first (which MP4 keeps in the sample entry),
    /// a CRA without them halfway (also a sync sample), the rest trailing pictures with B-frame-like offsets.</summary>
    private static List<Picture> Pictures(long start, int count, int seed, byte[]? sps = null)
    {
        int[] offsets = [6000, 9000, 3000];
        var pictures = new List<Picture>();
        for (int i = 0; i < count; i++)
        {
            long dts = start + i * FrameTicks;
            int type = i == 0 ? HevcIdr : i == 3 ? HevcCra : HevcTrail;
            byte[] slice = HevcSlice(type, 50 + (i * 37 % 300), seed * 100 + i);
            byte[][] sent = i == 0 ? [HevcAud, Vps, sps ?? HdSps, Pps, HevcSei, slice] : [HevcAud, slice];
            byte[][] stored = i == 0 ? [HevcSei, slice] : [slice];
            pictures.Add(new Picture(dts, dts + offsets[i % 3], sent, stored, type != HevcTrail));
        }

        return pictures;
    }

    private static IEnumerable<(int, byte[])> VideoPes(IEnumerable<Picture> pictures) =>
        pictures.Select(p => (VideoPid, Pes(0xE0, p.Pts, p.Dts, AnnexB(p.Sent), bounded: false)));

    private static byte[] SampleData(byte[] file, Mp4Inspector.Sample sample) => file.AsSpan((int)sample.Offset, sample.Size).ToArray();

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

    private static byte[] HvcC(byte[] sps, byte layers = 0x0F, byte[]? constraints = null, byte profile = 0x01, byte[]? compat = null,
        byte level = 120, byte chroma = 0xFD, byte lumaDepth = 0xF8, byte chromaDepth = 0xF8)
    {
        byte[] Array(byte type, byte[] nal) => [(byte)(0x80 | type), 0, 1, 0, (byte)nal.Length, .. nal];
        return
        [
            1, profile, .. compat ?? [0x60, 0, 0, 0], .. constraints ?? [0x90, 0, 0, 0, 0, 0], level, 0xF0, 0x00, 0xFC, chroma, lumaDepth, chromaDepth,
            0, 0, layers, 3, .. Array(32, Vps), .. Array(33, sps), .. Array(34, Pps),
        ];
    }

    [Fact]
    public void ASps_GivesItsPictureSizeProfileAndFormat()
    {
        var sps = Core.Streams.Ts.H265.ReadSps(HdSps);

        Assert.Equal((1920, 1080), (sps.Width, sps.Height));
        Assert.Equal((0, false, 1, 0x60000000u, 120), (sps.ProfileSpace, sps.Tier, sps.ProfileIdc, sps.CompatibilityFlags, sps.LevelIdc));
        Assert.Equal([0x90, 0, 0, 0, 0, 0], sps.ConstraintFlags);
        Assert.Equal((1, 8, 8, 1, true), (sps.ChromaFormat, sps.LumaBitDepth, sps.ChromaBitDepth, sps.MaxSubLayers, sps.TemporalIdNested));
    }

    [Fact]
    public void ASpsWithSubLayers_SkipsTheirProfilesAndLevels()
    {
        // Three temporal layers: the first with a profile and a level, the second with a level only.
        byte[] nal = HevcSps(1280, 736, crop: (0, 0, 0, 16), chroma: 2, bitDepth: 10, maxSubLayersMinus1: 2,
            subLayers: [(true, true), (false, true), (false, false), default, default, default, default, default], nested: false, id: 3);

        var sps = Core.Streams.Ts.H265.ReadSps(nal);

        Assert.Equal((1280, 720), (sps.Width, sps.Height)); // 4:2:2 only halves the width: 16 rows cropped.
        Assert.Equal((2, 10, 10, 3, false), (sps.ChromaFormat, sps.LumaBitDepth, sps.ChromaBitDepth, sps.MaxSubLayers, sps.TemporalIdNested));
        Assert.Equal(120, sps.LevelIdc);
        Assert.Equal(3, Core.Streams.Ts.H265.ParameterSetId(nal));
    }

    [Fact]
    public void Chroma444_AndCropOnAllSides_ArePicturedCorrectly()
    {
        var sps = Core.Streams.Ts.H265.ReadSps(HevcSps(64, 64, crop: (1, 2, 3, 4), chroma: 3));

        Assert.Equal((64 - 3, 64 - 7), (sps.Width, sps.Height)); // No subsampling: one luma sample per unit.
        Assert.Equal(3, sps.ChromaFormat);
    }

    [Fact]
    public void ParameterSetIds_AreReadFromEachKind()
    {
        Assert.Equal(0, Core.Streams.Ts.H265.ParameterSetId(Vps));
        Assert.Equal(5, Core.Streams.Ts.H265.ParameterSetId(HevcSps(64, 64, id: 5)));
        Assert.Equal(7, Core.Streams.Ts.H265.ParameterSetId(HevcPps(7, 5)));
    }

    [Fact]
    public void ATruncatedSps_IsAFormatError()
    {
        Assert.Throws<StreamFormatException>(() => Core.Streams.Ts.H265.ReadSps(HdSps[..8]));
    }

    [Fact]
    public void TheHvcCBox_HoldsTheProfileLevelAndParameterSets()
    {
        var sps = Core.Streams.Ts.H265.ReadSps(HdSps);

        byte[] config = Core.Streams.Ts.H265.DecoderConfiguration(sps, [Vps], [HdSps], [Pps]);

        Assert.Equal(HvcC(HdSps), config);
    }

    [Fact]
    public async Task HevcAndAac_BecomeMp4_WithEveryPictureCopiedExactly()
    {
        var pictures = new[] { Pictures(900_000, 6, 1), Pictures(900_000 + 6 * FrameTicks, 6, 2) };
        var audio = Enumerable.Range(0, 2).Select(k => Enumerable.Range(0, 9).Select(i => TestData.RandomBytes(40 + i * 7, 500 + k * 10 + i)).ToList()).ToList();
        byte[] Ts(int k) => Segment(HevcAndAac,
        [
            .. VideoPes(pictures[k]),
            .. AudioPes([.. audio[k].Select(f => Adts(f))], [.. Enumerable.Range(0, 9).Select(i => 900_000 + 9000 + 6000 + ((long)k * 9 + i) * AacTicks)], chunk: 150),
        ]);
        string output = _dir.Combine("output.mp4");

        var container = await StreamRemuxer.RemuxAsync(new SavedStream([Track(StreamTrackKind.Main, (Ts(0), false), (Ts(1), false))], 0, false), output);

        Assert.Equal(StreamContainer.Mp4, container);
        byte[] file = await File.ReadAllBytesAsync(output);
        var mp4 = Mp4Inspector.Read(file);
        Assert.Equal(["ftyp", "moov", "mdat"], mp4.TopLevel);
        var (v, a) = (mp4.Tracks[0], mp4.Tracks[1]);
        Assert.Equal(("vide", 90000u), (v.Handler, v.Timescale));
        Assert.Equal(["hvc1"], v.EntryTypes); // The repeated parameter sets didn't make another entry.
        AssertVideo(file, v, [.. pictures[0], .. pictures[1]]);
        Assert.All(v.Samples, s => Assert.Equal(3000u, s.Duration));
        Assert.Equal(1920u << 16, v.Width);
        byte[] entry = v.Entries[0];
        Assert.Equal((1920, 1080), (entry[32] << 8 | entry[33], entry[34] << 8 | entry[35]));
        byte[] hvcC = HvcC(HdSps);
        Assert.Equal([.. (byte[])[0, 0, 0, (byte)(hvcC.Length + 8)], .. "hvcC"u8, .. hvcC], entry[^(hvcC.Length + 8)..]);
        Assert.Equal(["mp4a"], a.EntryTypes);
        Assert.Equal([.. audio[0], .. audio[1]], a.Samples.Select(s => SampleData(file, s)));
    }

    [Fact]
    public async Task ParameterSetsThatChange_AtADiscontinuity_BecomeAnotherSampleEntry()
    {
        var first = Pictures(5_000_000, 5, 1);
        var second = Pictures(0, 5, 2, HevcSps(1280, 720)); // The clock starts again, and so does the encoder.
        string output = _dir.Combine("output.mp4");

        await StreamRemuxer.RemuxAsync(new SavedStream([Track(StreamTrackKind.Main,
            (Segment(HevcOnly, VideoPes(first)), false), (Segment(HevcOnly, VideoPes(second)), true))], 0, false), output);

        byte[] file = await File.ReadAllBytesAsync(output);
        var v = Mp4Inspector.Read(file).Tracks.Single();
        AssertVideo(file, v, [.. first, .. second]);
        Assert.Equal(["hvc1", "hvc1"], v.EntryTypes);
        Assert.Equal([.. Enumerable.Repeat(1, 5), .. Enumerable.Repeat(2, 5)], v.Samples.Select(s => s.Description));
        Assert.Equal((1280, 720), (v.Entries[1][32] << 8 | v.Entries[1][33], v.Entries[1][34] << 8 | v.Entries[1][35]));
    }

    [Fact]
    public async Task PicturesBeforeTheParameterSets_AreLeftOut_AndAPictureSplitAcrossPesPackets_IsJoined()
    {
        var pictures = Pictures(900_000, 4, 1);
        byte[] whole = AnnexB(pictures[0].Sent);
        List<(int, byte[])> pes =
        [
            (VideoPid, Pes(0xE0, 890_000, null, AnnexB(HevcSlice(HevcTrail, 80, 9)), bounded: false)), // Can't be decoded.
            (VideoPid, Pes(0xE0, pictures[0].Pts, pictures[0].Dts, whole[..40], bounded: false)),
            (VideoPid, Pes(0xE0, null, null, whole[40..], bounded: false)),
            .. VideoPes(pictures.Skip(1)),
        ];
        string output = _dir.Combine("output.mp4");

        await StreamRemuxer.RemuxAsync(new SavedStream([Track(StreamTrackKind.Main, (Segment(HevcOnly, pes), false))], 0, false), output);

        byte[] file = await File.ReadAllBytesAsync(output);
        AssertVideo(file, Mp4Inspector.Read(file).Tracks.Single(), pictures);
    }

    [Fact]
    public async Task HevcWithOpus_BecomesMkv_WithTheHvcCAsItsCodecPrivate()
    {
        var pictures = Pictures(900_000, 6, 1);
        string opusInit = Save(Fmp4.Init(1000, new Fmp4.Track(1, "soun", 48000, CodecEntries.Opus(0))), "seg");
        var opus = Fmp4.Samples(20, 40, 960, seed: 3);
        var audio = new SavedTrack(StreamTrackKind.Audio,
            [new SavedSegment(0, Save(Fmp4.Segment(new Fmp4.Fragment(1, 0, opus)), "seg"), opusInit, TimeSpan.FromSeconds(1), false)]);
        string output = _dir.Combine("output.part");

        var container = await StreamRemuxer.RemuxAsync(new SavedStream(
            [Track(StreamTrackKind.Main, (Segment(HevcOnly, VideoPes(pictures)), false)), audio], 0, false), output);

        Assert.Equal(StreamContainer.Mkv, container);
        var file = MatroskaInspector.Read(await File.ReadAllBytesAsync(output));
        Assert.Equal(["V_MPEGH/ISO/HEVC", "A_OPUS"], file.Tracks.Select(t => t.CodecId));
        Assert.Equal(HvcC(HdSps), file.Tracks[0].CodecPrivate);
        Assert.Equal((1920UL, 1080UL), (file.Tracks[0].Width!.Value, file.Tracks[0].Height!.Value));
        var blocks = file.BlocksOf(1);
        Assert.Equal(pictures.Select(p => LengthPrefixed(p.Stored)), blocks.Select(b => b.Data));
        Assert.Equal(pictures.Select(p => p.Sync), blocks.Select(b => b.Key));
    }

    [Theory]
    [InlineData(0x02, "MPEG-2 video")]
    [InlineData(0x42, "AVS video")]
    public async Task OtherVideo_IsStillRefused(byte streamType, string name)
    {
        var pes = new[] { (VideoPid, Pes(0xE0, 0, null, [1, 2, 3])) };
        var download = new SavedStream([Track(StreamTrackKind.Main, (Segment([(streamType, VideoPid, [])], pes), false))], 0, false);

        var error = await Assert.ThrowsAsync<StreamFormatException>(() => StreamRemuxer.RemuxAsync(download, _dir.Combine("output.mp4")));

        Assert.Equal($"The stream couldn't be saved: its {name} in MPEG-TS can't be saved yet.", error.Message);
    }
}
