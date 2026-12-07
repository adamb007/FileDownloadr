using System.Buffers.Binary;
using System.Text;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Streams;

/// <summary>Builds MP4 boxes for sample init and media segments, clear and protected.</summary>
internal static class Mp4
{
    public static readonly Guid Widevine = new("edef8ba9-79d6-4ace-a3c8-27dcd51d21ed");
    public static readonly Guid PlayReady = new("9a04f079-9840-4286-ab92-e65be0885f95");

    public static byte[] Box(string type, params byte[][] parts)
    {
        byte[] body = [.. parts.SelectMany(part => part)];
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }

    /// <summary>A box with a 64-bit size, as used for very large boxes.</summary>
    public static byte[] LargeBox(string type, params byte[][] parts)
    {
        byte[] body = [.. parts.SelectMany(part => part)];
        var box = new byte[16 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, 1);
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        BinaryPrimitives.WriteUInt64BigEndian(box.AsSpan(8), (ulong)box.Length);
        body.CopyTo(box, 16);
        return box;
    }

    public static byte[] FullBox(string type, params byte[][] parts) => Box(type, [new byte[4], .. parts]);

    public static byte[] Uuid(Guid id, params byte[][] parts)
    {
        var uuid = new byte[16];
        id.TryWriteBytes(uuid, bigEndian: true, out _);
        return Box("uuid", [uuid, .. parts]);
    }

    public static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    public static byte[] Ftyp() => Box("ftyp", Ascii("iso6"), new byte[4], Ascii("iso6cmfcdashmp41"));

    public static byte[] Styp() => Box("styp", Ascii("msdh"), new byte[4], Ascii("msdhmsix"));

    /// <summary>An H.264 sample entry (avc1 when clear, encv when encrypted), with its decoder configuration.</summary>
    public static byte[] VideoEntry(string type, params byte[][] extra) =>
        Box(type, [new byte[78], Box("avcC", [1, 0x64, 0, 0x28, 0xFF, 0xE1, 0, 0]), .. extra]);

    /// <summary>An AAC sample entry (mp4a when clear, enca when encrypted).</summary>
    public static byte[] AudioEntry(string type, params byte[][] extra) =>
        Box(type, [new byte[28], FullBox("esds", [3, 25, 0, 1, 0, 4, 17, 0x40, 0x15]), .. extra]);

    /// <summary>The protection scheme of an encrypted sample entry, with the track's key ID.</summary>
    public static byte[] Sinf(string originalFormat) =>
        Box("sinf",
            Box("frma", Ascii(originalFormat)),
            FullBox("schm", Ascii("cenc"), [0, 1, 0, 0]),
            Box("schi", Tenc()));

    public static byte[] Tenc() => FullBox("tenc", [0, 0, 1, 8], Enumerable.Range(1, 16).Select(i => (byte)i).ToArray());

    public static byte[] Pssh(Guid system)
    {
        var id = new byte[16];
        system.TryWriteBytes(id, bigEndian: true, out _);
        return FullBox("pssh", id, [0, 0, 0, 4], [8, 1, 18, 0]);
    }

    public static byte[] Track(byte[] sampleEntry, params byte[][] extra) =>
        Box("trak", [
            FullBox("tkhd", new byte[80]),
            Box("mdia",
                FullBox("mdhd", new byte[20]),
                FullBox("hdlr", new byte[4], Ascii("vide"), new byte[13]),
                Box("minf",
                    FullBox("vmhd", new byte[8]),
                    Box("dinf", FullBox("dref", [0, 0, 0, 1], FullBox("url ", []))),
                    Box("stbl",
                        FullBox("stsd", [0, 0, 0, 1], sampleEntry),
                        FullBox("stts", new byte[4]),
                        FullBox("stsc", new byte[4]),
                        FullBox("stsz", new byte[8]),
                        FullBox("stco", new byte[4])))),
            .. extra]);

    public static byte[] Init(params byte[][] moovParts) =>
        [.. Ftyp(), .. Box("moov", [FullBox("mvhd", new byte[96]), .. moovParts, Box("mvex", FullBox("trex", new byte[20]))])];

    /// <summary>A clear init segment: one H.264 track and one AAC track.</summary>
    public static byte[] ClearInit() => Init(Track(VideoEntry("avc1")), Track(AudioEntry("mp4a")));

    /// <summary>A media segment: the fragment header, then the media.</summary>
    public static byte[] MediaSegment(byte[] media, params byte[][] trafParts) =>
    [
        .. Styp(),
        .. FullBox("sidx", new byte[24]),
        .. Box("moof",
            FullBox("mfhd", [0, 0, 0, 1]),
            Box("traf", [FullBox("tfhd", [0, 0, 0, 1]), FullBox("tfdt", new byte[4]), FullBox("trun", [0, 0, 0, 1, 0, 0, 0, 0]), .. trafParts])),
        .. Box("mdat", media),
    ];
}

/// <summary>Builds MPEG-TS segments: a program table (PAT), a stream table (PMT) and media packets.</summary>
internal static class Ts
{
    public const int PmtPid = 0x1000;
    public const int VideoPid = 0x100;
    public const int AudioPid = 0x101;

    public static byte[] Packet(int pid, bool start, byte[] payload, int scrambling = 0)
    {
        var packet = new byte[188];
        Array.Fill(packet, (byte)0xFF);
        packet[0] = 0x47;
        packet[1] = (byte)((start ? 0x40 : 0) | ((pid >> 8) & 0x1F));
        packet[2] = (byte)pid;
        packet[3] = (byte)((scrambling << 6) | 0x10);
        payload.CopyTo(packet, 4);
        return packet;
    }

    public static byte[] Pat() =>
        Packet(0, true, [0, 0x00, 0xB0, 13, 0, 1, 0xC1, 0, 0, 0, 1, (byte)(0xE0 | (PmtPid >> 8)), PmtPid & 0xFF, 0, 0, 0, 0]);

    public static byte[] Pmt(byte[] programDescriptors, params (byte Type, int Pid, byte[] Descriptors)[] streams)
    {
        byte[] streamBytes =
        [
            .. streams.SelectMany(s => (byte[])
                [s.Type, (byte)(0xE0 | (s.Pid >> 8)), (byte)s.Pid, (byte)(0xF0 | (s.Descriptors.Length >> 8)), (byte)s.Descriptors.Length, .. s.Descriptors]),
        ];
        int sectionLength = 9 + programDescriptors.Length + streamBytes.Length + 4;
        return Packet(PmtPid, true,
        [
            0, 0x02, (byte)(0xB0 | (sectionLength >> 8)), (byte)sectionLength, 0, 1, 0xC1, 0, 0,
            (byte)(0xE0 | (VideoPid >> 8)), VideoPid & 0xFF,
            (byte)(0xF0 | (programDescriptors.Length >> 8)), (byte)programDescriptors.Length, .. programDescriptors,
            .. streamBytes,
            0, 0, 0, 0,
        ]);
    }

    /// <summary>H.264 and AAC, clear.</summary>
    public static byte[] ClearPmt() => Pmt([], (0x1B, VideoPid, []), (0x0F, AudioPid, []));

    public static byte[] Media(int pid, int scrambling = 0) => Packet(pid, true, [0, 0, 1, 0xE0, 0, 0, 0x80, 0x80], scrambling);

    public static byte[] Segment(params byte[][] packets) => [.. packets.SelectMany(packet => packet)];
}

/// <summary>Builds WebM (EBML) elements.</summary>
internal static class WebM
{
    public const uint EbmlHeader = 0x1A45DFA3;
    public const uint DocType = 0x4282;
    public const uint Segment = 0x18538067;
    public const uint Info = 0x1549A966;
    public const uint TimecodeScale = 0x2AD7B1;
    public const uint Tracks = 0x1654AE6B;
    public const uint TrackEntry = 0xAE;
    public const uint TrackNumber = 0xD7;
    public const uint CodecId = 0x86;
    public const uint ContentEncodings = 0x6D80;
    public const uint ContentEncoding = 0x6240;
    public const uint ContentEncodingType = 0x5033;
    public const uint ContentCompression = 0x5034;
    public const uint ContentEncryption = 0x5035;
    public const uint ContentEncAlgo = 0x47E1;
    public const uint ContentEncKeyId = 0x47E2;
    public const uint Cluster = 0x1F43B675;
    public const uint Timecode = 0xE7;
    public const uint SimpleBlock = 0xA3;

    /// <summary>An element with an 8-byte size.</summary>
    public static byte[] Element(uint id, params byte[][] children)
    {
        byte[] body = [.. children.SelectMany(child => child)];
        var size = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(size, (ulong)body.Length);
        size[0] = 0x01;
        return [.. Id(id), .. size, .. body];
    }

    /// <summary>An element whose size is "unknown", as live streams write the segment and clusters.</summary>
    public static byte[] UnknownSize(uint id, params byte[][] children) =>
        [.. Id(id), 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, .. children.SelectMany(child => child)];

    public static byte[] Uint(uint id, byte value) => Element(id, [value]);

    public static byte[] Text(uint id, string value) => Element(id, Encoding.ASCII.GetBytes(value));

    public static byte[] Header() => Element(EbmlHeader, Text(DocType, "webm"));

    public static byte[] Track(int number, string codec, params byte[][] extra) =>
        Element(TrackEntry, [Uint(TrackNumber, (byte)number), Text(CodecId, codec), .. extra]);

    public static byte[] Cluster1() =>
        Element(Cluster, Uint(Timecode, 0), Element(SimpleBlock, [0x81, 0, 0, 0x80, .. TestData.RandomBytes(64)]));

    public static byte[] EncryptedEncoding() =>
        Element(ContentEncodings,
            Element(ContentEncoding,
                Uint(ContentEncodingType, 1),
                Element(ContentEncryption, Uint(ContentEncAlgo, 5), Element(ContentEncKeyId, TestData.RandomBytes(16)))));

    /// <summary>A file or init segment with the given tracks, and a cluster.</summary>
    public static byte[] File(params byte[][] tracks) =>
        [.. Header(), .. Element(Segment, Element(Info, Uint(TimecodeScale, 1)), Element(Tracks, tracks), Cluster1())];

    private static byte[] Id(uint id)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, id);
        return [.. bytes.SkipWhile(b => b == 0)];
    }
}
