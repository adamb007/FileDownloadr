using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Mp4;
using FileDownloadr.Core.Tests.Infrastructure;
using static FileDownloadr.Core.Tests.Streams.Remux.WebMBuilder;
using Fmp4 = FileDownloadr.Core.Tests.Streams.Remux.Fmp4Builder;

namespace FileDownloadr.Core.Tests.Streams.Remux;

/// <summary>MP4 sample entries for codecs that go in WebM or MKV, and for AV1 and AAC with a full description.</summary>
internal static class CodecEntries
{
    /// <summary>VP9 profile 0, level 3.1, 8 bits, 4:2:0, BT.709.</summary>
    public static byte[] Vp9(int width = 1280, int height = 720) =>
        Mp4.Box("vp09", [new byte[24], Fmp4.U16((ushort)width), Fmp4.U16((ushort)height), new byte[50],
            Mp4.Box("vpcC", [1, 0, 0, 0], [0, 31, (8 << 4) | (1 << 1), 1, 1, 1, 0, 0])]);

    public static byte[] Opus(ushort preSkip = 312) =>
        Mp4.Box("Opus", [new byte[16], Fmp4.U16(2), Fmp4.U16(16), new byte[4], Fmp4.U32(48000u << 16),
            Mp4.Box("dOps", [0, 2, (byte)(preSkip >> 8), (byte)preSkip], Fmp4.U32(48000), [0, 0, 0])]);

    public static readonly byte[] Av1Config = [0x81, 0x08, 0x0C, 0x00];

    public static byte[] Av1() =>
        Mp4.Box("av01", [new byte[24], Fmp4.U16(1920), Fmp4.U16(1080), new byte[50], Mp4.Box("av1C", Av1Config)]);

    /// <summary>AAC-LC, 48 kHz stereo, with its AudioSpecificConfig (0x11 0x90).</summary>
    public static byte[] Aac() =>
        Mp4.Box("mp4a", [new byte[16], Fmp4.U16(2), Fmp4.U16(16), new byte[4], Fmp4.U32(48000u << 16),
            Mp4.FullBox("esds", [3, 25, 0, 1, 0, 4, 17, 0x40, 0x15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 5, 2, 0x11, 0x90, 6, 1, 2])]);
}

/// <summary>Streams saved as WebM or MKV: written by the app's own Matroska writer and read back independently.</summary>
public sealed class MatroskaRemuxTests : IDisposable
{
    private readonly TestDirectory _dir = new();
    private int _files;

    public void Dispose() => _dir.Dispose();

    private string Output => _dir.Combine("output.part");

    private string Save(byte[] data)
    {
        string path = _dir.Combine($"{++_files}.seg");
        File.WriteAllBytes(path, data);
        return path;
    }

    private static SavedStream Download(params SavedTrack[] tracks) => new(tracks, 0, false);

    private SavedTrack Saved(StreamTrackKind kind, string? initPath, params byte[][] segments) =>
        new(kind, [.. segments.Select((data, i) => new SavedSegment(i, Save(data), initPath, TimeSpan.FromSeconds(1), false))]);

    private async Task<MatroskaInspector.File> ReadOutputAsync() => MatroskaInspector.Read(await File.ReadAllBytesAsync(Output));

    /// <summary>The track's blocks, in the order written, have exactly these timestamps, keyframe flags and contents.</summary>
    private static void AssertBlocks(MatroskaInspector.File file, ulong track, IReadOnlyList<(long Time, bool Key, byte[] Data)> expected)
    {
        var blocks = file.BlocksOf(track);
        Assert.Equal(expected.Count, blocks.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Time, blocks[i].Time);
            Assert.Equal(expected[i].Key, blocks[i].Key);
            Assert.Equal(expected[i].Data, blocks[i].Data);
        }
    }

    private static List<(long, bool, byte[])> Expected(IEnumerable<Frame> frames, long shift = 0) =>
        [.. frames.Select(f => (f.Time + shift, f.Key, f.Data))];

    private sealed class Recorder : IProgress<double>
    {
        public List<double> Reports { get; } = [];

        public void Report(double value) => Reports.Add(value);
    }

    [Fact]
    public async Task Vp9AndOpusWebMSegments_BecomeOneWebM_WithEveryBlockCopiedExactly()
    {
        string videoInit = Save(Init(VideoTrack(1, "V_VP9", extra: UInt(DefaultDuration, 40_000_000))));
        string audioInit = Save(Init(AudioTrack(1, "A_OPUS", OpusHead(), UInt(CodecDelay, 6_500_000), UInt(SeekPreRoll, 80_000_000))));
        var video = Enumerable.Range(0, 3).Select(k => Frames(1, 10, k * 400, 40, 300, seed: k, keyEvery: 10)).ToList();
        var audio = Enumerable.Range(0, 3).Select(k => Frames(1, 20, k * 400, 20, 60, seed: 10 + k)).ToList();
        var progress = new Recorder();

        var container = await StreamRemuxer.RemuxAsync(Download(
            Saved(StreamTrackKind.Main, videoInit, [.. video.Select(ClusterOf)]),
            Saved(StreamTrackKind.Audio, audioInit, [.. audio.Select(ClusterOf)])), Output, progress);

        Assert.Equal(StreamContainer.WebM, container);
        var file = await ReadOutputAsync();
        Assert.Equal(("webm", 4UL, 1_000_000UL), (file.DocType, file.DocTypeVersion, file.TimestampScale));
        Assert.Equal(1200, file.Duration);
        Assert.Equal(("FileDownloadr", "FileDownloadr"), (file.MuxingApp, file.WritingApp));
        // The header first, so it seeks straight away; then the clusters.
        Assert.Equal([0x114D9B74u, 0x1549A966u, 0x1654AE6Bu, 0x1C53BB6Bu], file.SegmentChildren.Take(4));
        Assert.All(file.SegmentChildren.Skip(4), id => Assert.Equal(0x1F43B675u, id));

        var (v, a) = (file.Tracks[0], file.Tracks[1]);
        Assert.Equal((1UL, 1UL, "V_VP9", 1280UL, 720UL, 40_000_000UL), (v.Number, v.Type, v.CodecId, v.Width!.Value, v.Height!.Value, v.DefaultDuration!.Value));
        Assert.Equal((2UL, 2UL, "A_OPUS", 6_500_000UL, 80_000_000UL), (a.Number, a.Type, a.CodecId, a.CodecDelay!.Value, a.SeekPreRoll!.Value));
        Assert.Equal(OpusHead(), a.CodecPrivate);
        Assert.Equal((48000.0, 2UL), (a.SamplingFrequency, a.Channels));
        Assert.NotEqual(v.Uid, a.Uid);
        AssertBlocks(file, 1, Expected(video.SelectMany(f => f)));
        AssertBlocks(file, 2, Expected(audio.SelectMany(f => f)));

        // A cluster at each keyframe, each one cued; the tracks interleaved by time.
        Assert.Equal([0UL, 400UL, 800UL], file.Cues.Select(c => c.Time));
        Assert.All(file.Cues, cue => Assert.Equal(1UL, cue.Track));
        Assert.Equal(3, file.Clusters.Count);
        Assert.Equal(file.Blocks.Select(b => b.Time).Order(), file.Blocks.Select(b => b.Time));
        Assert.Equal(1.0, progress.Reports[^1]);
    }

    [Fact]
    public async Task Vp9AndOpusInFragmentedMp4_BecomeWebM_WithTheOpusHeadBuiltFromDOps()
    {
        string init = Save(Fmp4.Init(1000,
            new Fmp4.Track(1, "vide", 90000, CodecEntries.Vp9()),
            new Fmp4.Track(2, "soun", 48000, CodecEntries.Opus(312)) { Edits = [(0, 312)] })); // The pre-skip, as MP4 gives it.
        var video = Enumerable.Range(0, 2).Select(k => Fmp4.Samples(10, 200, 3600, seed: k, everyFrameSync: false)).ToList();
        var audio = Enumerable.Range(0, 2).Select(k => Fmp4.Samples(20, 50, 960, seed: 10 + k)).ToList();
        var segments = Enumerable.Range(0, 2).Select(k => Fmp4.Segment(
            new Fmp4.Fragment(1, (ulong)(k * 36000), video[k]), new Fmp4.Fragment(2, (ulong)(k * 19200), audio[k])));

        var container = await StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, init, [.. segments])), Output);

        Assert.Equal(StreamContainer.WebM, container);
        var file = await ReadOutputAsync();
        var (v, a) = (file.Tracks[0], file.Tracks[1]);
        Assert.Equal(("V_VP9", "eng", 40_000_000UL), (v.CodecId, v.Language, v.DefaultDuration!.Value));
        Assert.Equal([1, 1, 0, 2, 1, 31, 3, 1, 8, 4, 1, 1], v.CodecPrivate); // Profile, level, bit depth, chroma subsampling.
        Assert.Equal([1], v.Colour[0x55B1]); // BT.709 matrix,
        Assert.Equal([1], v.Colour[0x55B9]); // limited range,
        Assert.Equal([8], v.Colour[0x55B2]); // 8 bits.
        Assert.Equal(("A_OPUS", 48000.0, 2UL), (a.CodecId, a.SamplingFrequency, a.Channels));
        Assert.Equal(OpusHead(312), a.CodecPrivate);
        Assert.Equal((6_500_000UL, 80_000_000UL, 20_000_000UL), (a.CodecDelay!.Value, a.SeekPreRoll!.Value, a.DefaultDuration!.Value));

        AssertBlocks(file, 1, [.. video.SelectMany(s => s).Select((s, i) => ((long)i * 40, s.Sync, s.Data))]);
        // Each frame at its time less the pre-skip, plus the codec delay that players take off again.
        AssertBlocks(file, 2, [.. audio.SelectMany(s => s).Select((s, i) => ((long)i * 20, true, s.Data))]);
        Assert.Equal(800, file.Duration);
    }

    [Fact]
    public async Task H264WithBFramesAndOpus_BecomeMkv_WithEachFramePresentedAtItsTime()
    {
        string init = Save(Fmp4.Init(1000,
            new Fmp4.Track(1, "vide", 90000, Fmp4.VideoEntry()) { Edits = [(0, 3000)] }, // The first picture is shown at 0.
            new Fmp4.Track(2, "soun", 48000, CodecEntries.Opus(0))));
        int[] offsets = [3000, 9000, 0, 0]; // I P B B in decode order: shown I B B P.
        var video = Fmp4.Samples(8, 100, 3000, seed: 1, everyFrameSync: false)
            .Select((s, i) => s with { CompositionOffset = offsets[i % 4], Sync = i % 4 == 0 }).ToList();
        var audio = Fmp4.Samples(14, 40, 960, seed: 2);

        var container = await StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, init,
            Fmp4.Segment(new Fmp4.Fragment(1, 0, video), new Fmp4.Fragment(2, 0, audio)))), Output);

        Assert.Equal(StreamContainer.Mkv, container);
        var file = await ReadOutputAsync();
        Assert.Equal("matroska", file.DocType);
        var v = file.Tracks[0];
        Assert.Equal("V_MPEG4/ISO/AVC", v.CodecId);
        Assert.Equal([1, 0x64, 0, 0x28, 0xFF, 0xE1, 0, 0], v.CodecPrivate); // The avcC box's contents.
        Assert.Null(file.Tracks[1].CodecDelay); // No pre-skip.
        AssertBlocks(file, 1, [.. video.Select((s, i) => ((long)Math.Round((i * 3000 + s.CompositionOffset - 3000) / 90.0), s.Sync, s.Data))]);
        Assert.Equal([0L, 100, 33, 67, 133, 233, 167, 200], file.BlocksOf(1).Select(b => b.Time)); // Decode order, presentation times.
        Assert.Equal([0UL, 133UL], file.Cues.Select(c => c.Time));
        AssertBlocks(file, 2, [.. audio.Select((s, i) => ((long)i * 20, true, s.Data))]);
    }

    [Fact]
    public async Task Av1WithAac_StaysMp4_AndAv1WithOpus_BecomesWebM()
    {
        string withAac = Save(Fmp4.Init(1000, new Fmp4.Track(1, "vide", 90000, CodecEntries.Av1()), new Fmp4.Track(2, "soun", 48000, CodecEntries.Aac())));
        string withOpus = Save(Fmp4.Init(1000, new Fmp4.Track(1, "vide", 90000, CodecEntries.Av1()), new Fmp4.Track(2, "soun", 48000, CodecEntries.Opus())));
        var video = Fmp4.Samples(5, 100, 3000, seed: 1);
        var audio = Fmp4.Samples(5, 30, 1024, seed: 2);
        byte[] segment = Fmp4.Segment(new Fmp4.Fragment(1, 0, video), new Fmp4.Fragment(2, 0, audio));

        Assert.Equal(StreamContainer.Mp4, await StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, withAac, segment)), Output));
        var mp4 = Mp4Inspector.Read(await File.ReadAllBytesAsync(Output));
        Assert.Equal(["av01", "mp4a"], mp4.Tracks.Select(t => t.EntryTypes.Single()));

        Assert.Equal(StreamContainer.WebM, await StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, withOpus, segment)), Output));
        var webm = await ReadOutputAsync();
        Assert.Equal(("V_AV1", "A_OPUS"), (webm.Tracks[0].CodecId, webm.Tracks[1].CodecId));
        Assert.Equal(CodecEntries.Av1Config, webm.Tracks[0].CodecPrivate);
        Assert.Equal([.. video.Select(s => s.Data)], webm.BlocksOf(1).Select(b => b.Data));
    }

    [Fact]
    public async Task MpegTsVideoWithSeparateOpusAudio_BecomesMkv_WithTheSameFramesAsTheMp4Would()
    {
        var ts = new SavedTrack(StreamTrackKind.Main,
            [.. Enumerable.Range(0, 2).Select(n => new SavedSegment(n, Save(SampleStream.Segment(n)), null, TimeSpan.FromSeconds(0.2), false))]);
        string opusInit = Save(Fmp4.Init(1000, new Fmp4.Track(1, "soun", 48000, CodecEntries.Opus(0))));
        var opus = Fmp4.Samples(20, 40, 960, seed: 3);

        await StreamRemuxer.RemuxAsync(Download(ts), Output);
        byte[] alone = await File.ReadAllBytesAsync(Output);
        var mp4 = Mp4Inspector.Read(alone);
        var container = await StreamRemuxer.RemuxAsync(Download(ts,
            Saved(StreamTrackKind.Audio, opusInit, Fmp4.Segment(new Fmp4.Fragment(1, 10 * 48000, opus)))), Output);

        Assert.Equal(StreamContainer.Mkv, container);
        var file = await ReadOutputAsync();
        Assert.Equal(["V_MPEG4/ISO/AVC", "A_AAC", "A_OPUS"], file.Tracks.Select(t => t.CodecId));
        for (int t = 0; t < 2; t++)
        {
            var samples = mp4.Tracks[t].Samples;
            Assert.Equal(samples.Select(s => alone[(int)s.Offset..((int)s.Offset + s.Size)]), file.BlocksOf((ulong)t + 1).Select(b => b.Data));
            Assert.Equal(samples.Select(s => s.Sync), file.BlocksOf((ulong)t + 1).Select(b => b.Key));
        }

        // The parameter sets went into the sample entry: they are the codec's configuration here too.
        byte[] entry = mp4.Tracks[0].Entries[0];
        int avcC = entry.AsSpan().IndexOf("avcC"u8);
        Assert.Equal(entry[(avcC + 4)..(avcC - 4 + (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(entry.AsSpan(avcC - 4)))], file.Tracks[0].CodecPrivate);
        Assert.Equal([0x11, 0x90], file.Tracks[1].CodecPrivate); // AAC-LC, 48 kHz, stereo.
    }

    [Fact]
    public async Task ANewInitAfterADiscontinuity_CarriesOnTheTimeline()
    {
        string small = Save(Init(VideoTrack(1, "V_VP9", 640, 360)));
        string large = Save(Init(VideoTrack(1, "V_VP9", 1280, 720)));
        var parts = Enumerable.Range(0, 4).Select(k => Frames(1, 10, (k % 2) * 400, 40, 100, seed: k, keyEvery: 10)).ToList();
        var download = Download(new SavedTrack(StreamTrackKind.Main,
        [
            new SavedSegment(0, Save(ClusterOf(parts[0])), small, TimeSpan.FromSeconds(0.4), false),
            new SavedSegment(1, Save(ClusterOf(parts[1])), small, TimeSpan.FromSeconds(0.4), false),
            new SavedSegment(2, Save(ClusterOf(parts[2])), large, TimeSpan.FromSeconds(0.4), true), // Starts again at 0.
            new SavedSegment(3, Save(ClusterOf(parts[3])), large, TimeSpan.FromSeconds(0.4), false),
        ]));

        Assert.Equal(StreamContainer.WebM, await StreamRemuxer.RemuxAsync(download, Output));

        var file = await ReadOutputAsync();
        var track = Assert.Single(file.Tracks);
        Assert.Equal(640UL, track.Width); // VP9 carries its picture size in every keyframe.
        AssertBlocks(file, 1, [.. parts.SelectMany((frames, k) => Expected(frames, k * 400 - (k % 2) * 400))]);
        Assert.Equal([0UL, 400UL, 800UL, 1200UL], file.Cues.Select(c => c.Time));
    }

    [Fact]
    public async Task ACodecConfigurationThatChanges_IsRefusedForCodecsThatNeedIt()
    {
        string high = Save(Init(1_000_000, "matroska", VideoTrack(1, "V_MPEG4/ISO/AVC", codecPrivate: [1, 0x64, 0, 0x28, 0xFF, 0xE0, 0])));
        string main = Save(Init(1_000_000, "matroska", VideoTrack(1, "V_MPEG4/ISO/AVC", codecPrivate: [1, 0x4D, 0, 0x28, 0xFF, 0xE0, 0])));
        var download = Download(new SavedTrack(StreamTrackKind.Main,
        [
            new SavedSegment(0, Save(ClusterOf(Frames(1, 3, 0, 40, 50, seed: 1))), high, TimeSpan.FromSeconds(1), false),
            new SavedSegment(1, Save(ClusterOf(Frames(1, 3, 0, 40, 50, seed: 2))), main, TimeSpan.FromSeconds(1), true),
        ]));
        string mp4Init = Save(Fmp4.Init(1000, new Fmp4.Track(1, "vide", 90000, Fmp4.VideoEntry(0x64)), new Fmp4.Track(2, "soun", 48000, CodecEntries.Opus())));
        string mp4Advert = Save(Fmp4.Init(1000, new Fmp4.Track(1, "vide", 90000, Fmp4.VideoEntry(0x4D)), new Fmp4.Track(2, "soun", 48000, CodecEntries.Opus())));
        byte[] fragment = Fmp4.Segment(new Fmp4.Fragment(1, 0, Fmp4.Samples(2, 50, 3000, 1)), new Fmp4.Fragment(2, 0, Fmp4.Samples(3, 20, 960, 2)));
        var fromMp4 = Download(new SavedTrack(StreamTrackKind.Main,
        [
            new SavedSegment(0, Save(fragment), mp4Init, TimeSpan.FromSeconds(1), false),
            new SavedSegment(1, Save(fragment), mp4Advert, TimeSpan.FromSeconds(1), true),
        ]));

        var error = await Assert.ThrowsAsync<StreamFormatException>(() => StreamRemuxer.RemuxAsync(download, Output));
        var mp4Error = await Assert.ThrowsAsync<StreamFormatException>(() => StreamRemuxer.RemuxAsync(fromMp4, Output));

        Assert.Contains("codec settings change part-way through", error.Message);
        Assert.Contains("codec settings change part-way through", mp4Error.Message);
    }

    [Fact]
    public async Task ATrackThatStartsLater_Waits()
    {
        string videoInit = Save(Init(VideoTrack(1, "V_VP9")));
        string audioInit = Save(Init(AudioTrack(1, "A_OPUS", OpusHead())));
        var video = Frames(1, 25, 10_000, 40, 100, seed: 1, keyEvery: 25);
        var audio = Frames(1, 25, 10_500, 20, 30, seed: 2);

        await StreamRemuxer.RemuxAsync(Download(
            Saved(StreamTrackKind.Main, videoInit, ClusterOf(video)),
            Saved(StreamTrackKind.Audio, audioInit, ClusterOf(audio))), Output);

        var file = await ReadOutputAsync();
        AssertBlocks(file, 1, Expected(video, -10_000));
        AssertBlocks(file, 2, Expected(audio, -10_000)); // Half a second after the video, as in the stream.
        Assert.Equal(1000, file.Duration);
    }

    [Fact]
    public async Task LacedBlocks_AndBlockGroups_AreCopiedAsTheyAre()
    {
        string init = Save(Init(AudioTrack(1, "A_OPUS", OpusHead())));
        byte[][] three = [TestData.RandomBytes(300, 1), TestData.RandomBytes(20, 2), TestData.RandomBytes(40, 3)];
        byte[][] same = [TestData.RandomBytes(25, 4), TestData.RandomBytes(25, 5)];
        Frame[] frames =
        [
            new(1, 0, XiphLaced(three)) { Lacing = 0x02 },
            new(1, 60, FixedLaced(same)) { Lacing = 0x04 },
            new(1, 100, TestData.RandomBytes(30, 6)),
            new(1, 120, TestData.RandomBytes(30, 7)) { Duration = 13, Discard = 6_500_000 }, // The end trimmed off.
        ];

        await StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, init, ClusterOf(frames))), Output);

        var file = await ReadOutputAsync();
        AssertBlocks(file, 1, Expected(frames));
        var blocks = file.BlocksOf(1);
        Assert.Equal([0x02, 0x04, 0, 0], blocks.Select(b => b.Flags & 0x06));
        Assert.Null(blocks[0].Group);
        var group = blocks[3].Group!;
        Assert.Equal([13], group[BlockDuration]);
        Assert.Equal(new byte[] { 0x63, 0x2E, 0xA0 }, group[DiscardPadding]); // 6 500 000 ns, unchanged.
        Assert.Equal(133, file.Duration);
    }

    [Fact]
    public async Task AWholeFileInOnePiece_IsSaved()
    {
        var video = Frames(1, 5, 0, 40, 80, seed: 1, keyEvery: 5);
        var audio = Frames(2, 10, 0, 20, 20, seed: 2);
        byte[] file =
        [
            .. Header(),
            .. Element(Segment,
                Element(Info, UInt(TimestampScale, 1_000_000)),
                Element(Tracks, VideoTrack(1, "V_VP8"), AudioTrack(2, "A_VORBIS", [2, 30, 40, .. TestData.RandomBytes(100, 9)])),
                ClusterOf(0, [.. video.Concat(audio).OrderBy(f => f.Time)]),
                Element(Cues, TestData.RandomBytes(10, 3))), // The source's own cues mean nothing in the new file.
        ];

        var container = await StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, null, file)), Output);

        Assert.Equal(StreamContainer.WebM, container);
        var output = await ReadOutputAsync();
        Assert.Equal(["V_VP8", "A_VORBIS"], output.Tracks.Select(t => t.CodecId));
        AssertBlocks(output, 1, Expected(video));
        AssertBlocks(output, 2, Expected(audio));
    }

    [Fact]
    public async Task MatroskaCodecsFromWebMSegments_BecomeMkv()
    {
        string videoInit = Save(Init(1_000_000, "matroska", VideoTrack(1, "V_MPEG4/ISO/AVC", codecPrivate: [1, 0x64, 0, 0x28, 0xFF, 0xE0, 0])));
        string audioInit = Save(Init(AudioTrack(1, "A_OPUS", OpusHead())));

        var container = await StreamRemuxer.RemuxAsync(Download(
            Saved(StreamTrackKind.Main, videoInit, ClusterOf(Frames(1, 4, 0, 40, 50, seed: 1, keyEvery: 4))),
            Saved(StreamTrackKind.Audio, audioInit, ClusterOf(Frames(1, 8, 0, 20, 20, seed: 2)))), Output);

        Assert.Equal(StreamContainer.Mkv, container);
        Assert.Equal("matroska", (await ReadOutputAsync()).DocType);
    }

    [Fact]
    public async Task LargeFiles_UseEightByteSizes()
    {
        string init = Save(Init(VideoTrack(1, "V_VP9"), AudioTrack(2, "A_OPUS", OpusHead())));
        var frames = Frames(1, 12, 0, 40, 500, seed: 4, keyEvery: 6).Concat(Frames(2, 24, 0, 20, 30, seed: 5)).OrderBy(f => f.Time).ToList();

        await StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, init, ClusterOf(frames))), Output, null, alwaysLarge: true, CancellationToken.None);

        byte[] data = await File.ReadAllBytesAsync(Output);
        var file = MatroskaInspector.Read(data);
        AssertBlocks(file, 1, Expected(frames.Where(f => f.Track == 1)));
        AssertBlocks(file, 2, Expected(frames.Where(f => f.Track == 2)));
        Assert.Equal(8, MatroskaInspector.SizeLengthAt(data, 0)); // The EBML header,
        int cluster = data.AsSpan().IndexOf(Id(Cluster));
        Assert.Equal(8, MatroskaInspector.SizeLengthAt(data, cluster)); // the clusters,
        Assert.Equal(8, MatroskaInspector.SizeLengthAt(data, cluster + 12 + 10)); // and the blocks, after the cluster's timestamp (ID, 8-byte size, 0).
    }

    [Fact]
    public async Task AProtectedWebMInit_IsRefusedAgain_AndNothingIsWritten()
    {
        string init = Save(Init(VideoTrack(1, "V_VP9", extra: Streams.WebM.EncryptedEncoding())));

        var refused = await Assert.ThrowsAsync<ContentProtectedException>(() =>
            StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, init, ClusterOf(Frames(1, 2, 0, 40, 20, seed: 1)))), Output));

        Assert.Equal(ProtectionStatus.Protected, refused.Check.Status);
        Assert.False(File.Exists(Output));
    }

    [Fact]
    public async Task AProtectedWebMMediaSegment_IsRefusedAgain()
    {
        string init = Save(Init(VideoTrack(1, "V_VP9")));
        byte[] encrypted =
        [
            .. Header(),
            .. Element(Segment, Element(Tracks, VideoTrack(1, "V_VP9", extra: Streams.WebM.EncryptedEncoding())), ClusterOf(Frames(1, 2, 0, 40, 20, seed: 2))),
        ];

        var refused = await Assert.ThrowsAsync<ContentProtectedException>(() => StreamRemuxer.RemuxAsync(
            Download(Saved(StreamTrackKind.Main, init, ClusterOf(Frames(1, 2, 0, 40, 20, seed: 1)), encrypted)), Output));

        Assert.Equal(ProtectionStatus.Protected, refused.Check.Status);
        Assert.False(File.Exists(Output));
    }

    [Fact]
    public async Task AnEncryptedBlockInACluster_IsRefused()
    {
        string init = Save(Init(VideoTrack(1, "V_VP9")));
        byte[] cluster = Element(Cluster, UInt(Timestamp, 0), Element(0xAF, [0x81, 0, 0, 0x80, .. TestData.RandomBytes(32, 1)]));

        var refused = await Assert.ThrowsAsync<ContentProtectedException>(() =>
            StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, init, cluster)), Output));

        Assert.Equal(ProtectionStatus.Protected, refused.Check.Status);
        Assert.False(File.Exists(Output));
    }

    [Fact]
    public async Task AClusterCutAcrossTwoPieces_IsRefused()
    {
        string init = Save(Init(VideoTrack(1, "V_VP9")));
        byte[] cluster = ClusterOf(Frames(1, 10, 0, 40, 100, seed: 1, keyEvery: 10));

        var refused = await Assert.ThrowsAsync<ContentProtectedException>(() => StreamRemuxer.RemuxAsync(
            Download(Saved(StreamTrackKind.Main, init, cluster[..500], cluster[500..])), Output));

        Assert.Equal(ProtectionStatus.Uncertain, refused.Check.Status); // Neither piece can be checked whole.
    }

    public static TheoryData<string, byte[]> DamagedClusters => new()
    {
        { "a block too short", Element(Cluster, UInt(Timestamp, 0), Element(SimpleBlock, [0x81, 0])) },
        { "a block of a track not described", Element(Cluster, UInt(Timestamp, 0), Element(SimpleBlock, [0x85, 0, 0, 0x80, 1, 2, 3])) },
        { "an element that can't be read", Element(Cluster, UInt(Timestamp, 0), new byte[] { 0x00, 0x00, 0x00 }) },
        { "an element running past the cluster", Element(Cluster, UInt(Timestamp, 0), new byte[] { 0xA3, 0x90, 0x81 }) },
        { "a block before the timestamp", Element(Cluster, Element(SimpleBlock, [0x81, 0, 0, 0x80, 1]), UInt(Timestamp, 0)) },
    };

    [Theory]
    [MemberData(nameof(DamagedClusters))]
    public async Task DamagedWebM_SaysSo(string what, byte[] cluster)
    {
        string init = Save(Init(VideoTrack(1, "V_VP9")));

        var error = await Assert.ThrowsAsync<StreamFormatException>(() =>
            StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, init, cluster)), Output));

        Assert.True(error.Message.StartsWith("The stream couldn't be saved: ", StringComparison.Ordinal), what);
    }

    [Fact]
    public async Task AWebMInitWithNoTracks_SaysSo()
    {
        string init = Save([.. Header(), .. UnknownSize(Segment, Element(Info, UInt(TimestampScale, 1_000_000)))]);

        var error = await Assert.ThrowsAsync<StreamFormatException>(() =>
            StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, init, ClusterOf(Frames(1, 2, 0, 40, 20, seed: 1)))), Output));

        Assert.Contains("no track descriptions", error.Message);
    }
}
