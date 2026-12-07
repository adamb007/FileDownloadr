using FileDownloadr.Core.Streams.Matroska;
using FileDownloadr.Core.Streams.Mp4;
using Fmp4 = FileDownloadr.Core.Tests.Streams.Remux.Fmp4Builder;

namespace FileDownloadr.Core.Tests.Streams.Remux;

/// <summary>MP4 sample entries described for Matroska, and the EBML numbers the writer uses.</summary>
public sealed class MatroskaCodecsTests
{
    private static byte[] AudioEntry(string type, ushort channels, uint rate, params byte[][] boxes) =>
        Mp4.Box(type, [new byte[16], Fmp4.U16(channels), Fmp4.U16(16), new byte[4], Fmp4.U32(rate << 16), .. boxes]);

    private static byte[] VideoEntry(string type, params byte[][] boxes) =>
        Mp4.Box(type, [new byte[24], Fmp4.U16(720), Fmp4.U16(576), new byte[50], .. boxes]);

    private static byte[] Esds(byte objectType, params byte[] config)
    {
        byte[] specific = config.Length > 0 ? [5, (byte)config.Length, .. config] : [];
        return Mp4.FullBox("esds", [3, (byte)(3 + 15 + specific.Length), 0, 1, 0,
            4, (byte)(13 + specific.Length), objectType, 0x15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. specific]);
    }

    [Fact]
    public void OpusHead_IsDOpsWithTheMagicAndLittleEndianNumbers()
    {
        byte[] stereo = [0, 2, 0x01, 0x38, 0, 0, 0xAC, 0x44, 0xFF, 0xFE, 0]; // 312 pre-skip, 44.1 kHz input, -2 gain.
        byte[] surround = [0, 6, 0x01, 0x38, 0, 0, 0xBB, 0x80, 0, 0, 1, 4, 2, 0, 4, 1, 2, 3, 5];

        Assert.Equal([.. "OpusHead"u8, 1, 2, 0x38, 0x01, 0x44, 0xAC, 0, 0, 0xFE, 0xFF, 0], MatroskaCodecs.OpusHead(stereo));
        Assert.Equal([.. "OpusHead"u8, 1, 6, 0x38, 0x01, 0x80, 0xBB, 0, 0, 0, 0, 1, 4, 2, 0, 4, 1, 2, 3, 5], MatroskaCodecs.OpusHead(surround));
        Assert.Throws<StreamFormatException>(() => MatroskaCodecs.OpusHead(surround[..^1])); // The channel mapping cut short.
        Assert.Throws<StreamFormatException>(() => MatroskaCodecs.OpusHead([1, .. stereo[1..]])); // A version it doesn't know.
    }

    [Fact]
    public void OpusEntries_GiveTheCodecDelayAndSeekPreRoll()
    {
        var opus = MatroskaCodecs.FromMp4(CodecEntries.Opus(3840), 48000);

        Assert.Equal(("A_OPUS", "opus", 48000.0, 2), (opus.CodecId, opus.Family, opus.SampleRate, opus.Channels));
        Assert.Equal((80_000_000L, 80_000_000L), (opus.CodecDelay, opus.SeekPreRoll)); // 3840 samples at 48 kHz.
    }

    [Theory]
    [InlineData(0x40, "A_AAC", "aac")]
    [InlineData(0x67, "A_AAC", "aac")] // MPEG-2 AAC LC.
    [InlineData(0x6B, "A_MPEG/L3", "mp3")]
    [InlineData(0x69, "A_MPEG/L3", "mp3")]
    public void Mp4aEntries_AreMatchedByObjectType(byte objectType, string codecId, string family)
    {
        var codec = MatroskaCodecs.FromMp4(AudioEntry("mp4a", 2, 44100, Esds(objectType, 0x12, 0x10)), 44100);

        Assert.Equal((codecId, family, 44100.0, 2, false), (codec.CodecId, codec.Family, codec.SampleRate, codec.Channels, codec.IsVideo));
        byte[]? config = family == "aac" ? [0x12, 0x10] : null;
        Assert.Equal(config, codec.Private);
    }

    [Fact]
    public void OtherAudioEntries_AreDescribed()
    {
        Assert.Equal("A_AC3", MatroskaCodecs.FromMp4(AudioEntry("ac-3", 6, 48000, Mp4.Box("dac3", [0x10, 0x3D, 0xC0])), 48000).CodecId);
        Assert.Equal("A_EAC3", MatroskaCodecs.FromMp4(AudioEntry("ec-3", 6, 48000, Mp4.Box("dec3", [0, 0, 0x20, 0x0F, 0])), 48000).CodecId);
        Assert.Equal("A_MPEG/L3", MatroskaCodecs.FromMp4(AudioEntry(".mp3", 2, 44100), 44100).CodecId);

        byte[] streamInfo = [0x80, 0, 0, 34, .. new byte[34]]; // The last metadata block: STREAMINFO.
        var flac = MatroskaCodecs.FromMp4(AudioEntry("fLaC", 2, 96000, Mp4.FullBox("dfLa", streamInfo)), 96000);
        Assert.Equal(("A_FLAC", "flac"), (flac.CodecId, flac.Family));
        Assert.Equal([.. "fLaC"u8, .. streamInfo], flac.Private!);

        var noRate = MatroskaCodecs.FromMp4(AudioEntry("ac-3", 2, 0), 32000);
        Assert.Equal(32000.0, noRate.SampleRate); // From the track's timescale.

        // A QuickTime version 1 entry has 16 more bytes before its boxes.
        byte[] v1 = Mp4.Box("mp4a", [new byte[8], Fmp4.U16(1), new byte[6], Fmp4.U16(2), Fmp4.U16(16), new byte[4], Fmp4.U32(48000u << 16), new byte[16], Esds(0x40, 0x11, 0x90)]);
        Assert.Equal([0x11, 0x90], MatroskaCodecs.FromMp4(v1, 48000).Private!);
    }

    [Fact]
    public void VideoEntries_CarryTheirConfiguration_AndThePictureShape()
    {
        byte[] hvcC = [1, 2, 3, 4, 5];
        var hevc = MatroskaCodecs.FromMp4(VideoEntry("hev1", Mp4.Box("hvcC", hvcC), Mp4.Box("pasp", Fmp4.U32(16), Fmp4.U32(11)),
            Mp4.Box("colr", Mp4.Ascii("nclx"), Fmp4.U16(9), Fmp4.U16(16), Fmp4.U16(9), [0x80])), 90000);

        Assert.Equal(("V_MPEGH/ISO/HEVC", "hevc", true), (hevc.CodecId, hevc.Family, hevc.IsVideo));
        Assert.Equal(hvcC, hevc.Private!);
        Assert.Equal((720, 576, 1047), (hevc.Width, hevc.Height, hevc.DisplayWidth!.Value)); // 720 × 16/11.
        Assert.Equal((9, 16, 9, true, (int?)null), hevc.Colour!.Value); // BT.2020 with PQ, full range.
        Assert.Equal("V_VP8", MatroskaCodecs.FromMp4(VideoEntry("vp08"), 90000).CodecId);
        Assert.Null(MatroskaCodecs.FromMp4(VideoEntry("avc1", Mp4.Box("avcC", [1, 2, 3]), Mp4.Box("pasp", Fmp4.U32(1), Fmp4.U32(1))), 90000).DisplayWidth);
        Assert.Throws<StreamFormatException>(() => MatroskaCodecs.FromMp4(VideoEntry("avc1"), 90000)); // No avcC.
    }

    [Theory]
    [InlineData("mp4v")]
    [InlineData("dvh1")]
    [InlineData("tx3g")]
    public void CodecsThatCantBeCarriedOver_AreRefusedByName(string type)
    {
        var error = Assert.Throws<StreamFormatException>(() => MatroskaCodecs.FromMp4(VideoEntry(type), 90000));

        Assert.Contains($"({type})", error.Message);
    }

    [Fact]
    public void Mp4aWithAnotherObjectType_IsRefused()
    {
        var error = Assert.Throws<StreamFormatException>(() => MatroskaCodecs.FromMp4(AudioEntry("mp4a", 2, 48000, Esds(0xA9)), 48000));

        Assert.Contains("0xA9", error.Message);
    }

    [Theory]
    [InlineData(0x55C4, "und")]
    [InlineData(0x15C7, "eng")]
    [InlineData(0x1A41, "fra")]
    [InlineData(0, "und")]
    public void Languages_AreUnpacked(int packed, string code)
    {
        Assert.Equal(code, MatroskaCodecs.Language((ushort)packed));
    }

    [Theory]
    [InlineData(0L, 1)]
    [InlineData(126L, 1)]
    [InlineData(127L, 2)] // All ones would mean "unknown".
    [InlineData(16382L, 2)]
    [InlineData(16383L, 3)]
    [InlineData(5L * 1024 * 1024 * 1024, 5)] // Over 4 GB.
    public void SizeLengths_AreTheShortestThatAreNotUnknown(long size, int length)
    {
        Assert.Equal(length, Ebml.SizeLength(size));
        Assert.Equal(8, Ebml.SizeLength(size, large: true));

        var bytes = new byte[8];
        Ebml.WriteSize(bytes, size, length);
        Assert.True(EbmlRead.TryVint(bytes, keepMarker: false, out int read, out ulong value));
        Assert.Equal((length, (ulong)size), (read, value));
    }

    [Theory]
    [InlineData(0L, 1)]
    [InlineData(127L, 1)]
    [InlineData(128L, 2)]
    [InlineData(-128L, 1)]
    [InlineData(-129L, 2)]
    [InlineData(6_500_000L, 3)]
    [InlineData(long.MinValue, 8)]
    public void SignedIntegers_TakeTheFewestBytes(long value, int length)
    {
        Assert.Equal(length, Ebml.IntLength(value));
    }
}
