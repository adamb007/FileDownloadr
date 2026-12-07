using System.Buffers.Binary;
using System.Text;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Streams.Remux;

/// <summary>Builds WebM init and media segments as HLS and DASH deliver them, with the shortest element sizes.</summary>
internal static class WebMBuilder
{
    public const uint EbmlHeader = 0x1A45DFA3;
    public const uint DocType = 0x4282;
    public const uint Segment = 0x18538067;
    public const uint Info = 0x1549A966;
    public const uint TimestampScale = 0x2AD7B1;
    public const uint Tracks = 0x1654AE6B;
    public const uint TrackEntry = 0xAE;
    public const uint TrackNumber = 0xD7;
    public const uint TrackUid = 0x73C5;
    public const uint TrackType = 0x83;
    public const uint CodecId = 0x86;
    public const uint CodecPrivate = 0x63A2;
    public const uint CodecDelay = 0x56AA;
    public const uint SeekPreRoll = 0x56BB;
    public const uint DefaultDuration = 0x23E383;
    public const uint Language = 0x22B59C;
    public const uint Video = 0xE0;
    public const uint PixelWidth = 0xB0;
    public const uint PixelHeight = 0xBA;
    public const uint Audio = 0xE1;
    public const uint SamplingFrequency = 0xB5;
    public const uint Channels = 0x9F;
    public const uint Cluster = 0x1F43B675;
    public const uint Timestamp = 0xE7;
    public const uint SimpleBlock = 0xA3;
    public const uint BlockGroup = 0xA0;
    public const uint Block = 0xA1;
    public const uint BlockDuration = 0x9B;
    public const uint ReferenceBlock = 0xFB;
    public const uint DiscardPadding = 0x75A2;
    public const uint Cues = 0x1C53BB6B;

    /// <summary>A frame of a track: its data and timestamp (in the segment's ticks, milliseconds by default).</summary>
    public sealed record Frame(int Track, long Time, byte[] Data, bool Key = true)
    {
        /// <summary>The block flags' lacing bits (0x02 Xiph, 0x04 fixed size, 0x06 EBML); the data then holds the lacing.</summary>
        public byte Lacing { get; init; }

        /// <summary>Written as a BlockGroup with this duration (and a ReferenceBlock when not a keyframe).</summary>
        public long? Duration { get; init; }

        /// <summary>Written as a BlockGroup with this DiscardPadding (nanoseconds).</summary>
        public long? Discard { get; init; }
    }

    public static byte[] Element(uint id, params byte[][] children)
    {
        byte[] body = [.. children.SelectMany(child => child)];
        return [.. Id(id), .. Size(body.Length), .. body];
    }

    public static byte[] UnknownSize(uint id, params byte[][] children) => [.. Id(id), 0xFF, .. children.SelectMany(child => child)];

    public static byte[] UInt(uint id, ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        int skip = 0;
        while (skip < 7 && bytes[skip] == 0)
            skip++;
        return Element(id, bytes[skip..]);
    }

    public static byte[] Float(uint id, double value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(bytes, value);
        return Element(id, bytes);
    }

    public static byte[] Text(uint id, string value) => Element(id, Encoding.UTF8.GetBytes(value));

    public static byte[] Header(string docType = "webm") =>
        Element(EbmlHeader, UInt(0x4286, 1), UInt(0x42F7, 1), Text(DocType, docType), UInt(0x4287, 4), UInt(0x4285, 2));

    /// <summary>An init segment: the EBML header and a live-style Segment of unknown size with Info and Tracks.</summary>
    public static byte[] Init(params byte[][] trackEntries) => Init(1_000_000, "webm", trackEntries);

    public static byte[] Init(long timestampScale, string docType, params byte[][] trackEntries) =>
    [
        .. Header(docType),
        .. UnknownSize(Segment,
            Element(Info, UInt(TimestampScale, (ulong)timestampScale), Text(0x4D80, "test muxer")),
            Element(Tracks, trackEntries)),
    ];

    public static byte[] VideoTrack(int number, string codec, int width = 1280, int height = 720, byte[]? codecPrivate = null, params byte[][] extra) =>
        Element(TrackEntry,
        [
            UInt(TrackNumber, (ulong)number), UInt(TrackUid, 1000 + (ulong)number), UInt(TrackType, 1), Text(CodecId, codec),
            .. codecPrivate is null ? Array.Empty<byte[]>() : [Element(CodecPrivate, codecPrivate)],
            Element(Video, UInt(PixelWidth, (ulong)width), UInt(PixelHeight, (ulong)height)),
            .. extra,
        ]);

    public static byte[] AudioTrack(int number, string codec, byte[]? codecPrivate = null, params byte[][] extra) =>
        Element(TrackEntry,
        [
            UInt(TrackNumber, (ulong)number), UInt(TrackUid, 1000 + (ulong)number), UInt(TrackType, 2), Text(CodecId, codec),
            .. codecPrivate is null ? Array.Empty<byte[]>() : [Element(CodecPrivate, codecPrivate)],
            Element(Audio, Float(SamplingFrequency, 48000), UInt(Channels, 2)),
            .. extra,
        ]);

    /// <summary>An Opus identification header: two channels, the given pre-skip, 48 kHz input.</summary>
    public static byte[] OpusHead(ushort preSkip = 312) =>
        [.. "OpusHead"u8, 1, 2, (byte)preSkip, (byte)(preSkip >> 8), 0x80, 0xBB, 0, 0, 0, 0, 0];

    /// <summary>A cluster holding the frames, its timestamp the first frame's.</summary>
    public static byte[] ClusterOf(IReadOnlyList<Frame> frames) => ClusterOf(frames[0].Time, frames);

    public static byte[] ClusterOf(long timestamp, IReadOnlyList<Frame> frames) =>
        Element(Cluster, [UInt(Timestamp, (ulong)timestamp), .. frames.Select(f => BlockFor(f, timestamp))]);

    private static byte[] BlockFor(Frame frame, long clusterTime)
    {
        byte[] header = [(byte)(0x80 | frame.Track), .. I16(checked((short)(frame.Time - clusterTime)))];
        if (frame.Duration is null && frame.Discard is null)
            return Element(SimpleBlock, [.. header, (byte)((frame.Key ? 0x80 : 0) | frame.Lacing), .. frame.Data]);

        return Element(BlockGroup,
        [
            Element(Block, [.. header, frame.Lacing, .. frame.Data]),
            .. frame.Duration is { } duration ? [UInt(BlockDuration, (ulong)duration)] : Array.Empty<byte[]>(),
            .. frame.Key ? Array.Empty<byte[]>() : [Element(ReferenceBlock, [0xD8])], // -40
            .. frame.Discard is { } discard ? [Element(DiscardPadding, I64Minimal(discard))] : Array.Empty<byte[]>(),
        ]);
    }

    /// <summary>Frames of one track with distinct contents, every <paramref name="keyEvery"/>th a keyframe.</summary>
    public static List<Frame> Frames(int track, int count, long start, long step, int size, int seed, int keyEvery = 1) =>
        [.. Enumerable.Range(0, count).Select(i => new Frame(track, start + i * step, TestData.RandomBytes(size + i % 5, seed * 1000 + i), i % keyEvery == 0))];

    /// <summary>Xiph lacing: the number of frames less one, each frame's size but the last's (in 255s), then the frames.</summary>
    public static byte[] XiphLaced(params byte[][] frames)
    {
        var bytes = new List<byte> { (byte)(frames.Length - 1) };
        foreach (byte[] frame in frames[..^1])
        {
            int size = frame.Length;
            for (; size >= 255; size -= 255)
                bytes.Add(255);
            bytes.Add((byte)size);
        }

        return [.. bytes, .. frames.SelectMany(f => f)];
    }

    /// <summary>Fixed-size lacing: the number of frames less one, then the frames, all the same size.</summary>
    public static byte[] FixedLaced(params byte[][] frames) => [(byte)(frames.Length - 1), .. frames.SelectMany(f => f)];

    public static byte[] Id(uint id)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, id);
        return [.. bytes.SkipWhile(b => b == 0)];
    }

    private static byte[] Size(long size)
    {
        int length = 1;
        while ((ulong)size >= (1UL << (7 * length)) - 1)
            length++;
        var bytes = new byte[length];
        ulong value = (ulong)size | (1UL << (7 * length));
        for (int i = length - 1; i >= 0; i--, value >>= 8)
            bytes[i] = (byte)value;
        return bytes;
    }

    private static byte[] I16(short value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteInt16BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] I64Minimal(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        int skip = 0;
        while (skip < 7 && ((bytes[skip] == 0 && bytes[skip + 1] < 0x80) || (bytes[skip] == 0xFF && bytes[skip + 1] >= 0x80)))
            skip++;
        return bytes[skip..];
    }
}
