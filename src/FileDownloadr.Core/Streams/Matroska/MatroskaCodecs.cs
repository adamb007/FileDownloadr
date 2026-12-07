using System.Buffers.Binary;
using System.Text;
using FileDownloadr.Core.Streams.Mp4;

namespace FileDownloadr.Core.Streams.Matroska;

/// <summary>A codec as Matroska describes it, worked out from an MP4 sample entry.</summary>
/// <param name="Family">The codec, for choosing the container: "avc", "hevc", "av1", "vp8", "vp9", "aac", "mp3", "ac3",
/// "eac3", "opus", "flac".</param>
internal sealed record MatroskaCodec(string CodecId, byte[]? Private, string Family, bool IsVideo)
{
    /// <summary>Nanoseconds the decoder's output starts early by (Opus pre-skip); block timestamps include it.</summary>
    public long CodecDelay { get; init; }

    public long SeekPreRoll { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    /// <summary>The picture's shape when its pixels aren't square: the width it is shown at (with <see cref="Height"/>).</summary>
    public int? DisplayWidth { get; init; }

    public (int Primaries, int Transfer, int Matrix, bool FullRange, int? BitDepth)? Colour { get; init; }

    public double SampleRate { get; init; }

    public int Channels { get; init; }

    /// <summary>The codec's configuration travels with the frames (so a change part-way through needs no new description).</summary>
    public bool ConfiguredInBand => Family is "vp8" or "vp9" or "av1";
}

/// <summary>
/// Turns MP4 sample entries (from fragmented MP4, or built from MPEG-TS) into Matroska track descriptions. The codec
/// configuration is carried over as Matroska defines it for each codec; the frames themselves need no change.
/// </summary>
internal static class MatroskaCodecs
{
    /// <summary>Codecs a WebM file can hold (the rest of Matroska's need an MKV).</summary>
    public static bool IsWebM(string family) => family is "vp8" or "vp9" or "av1" or "opus" or "vorbis";

    /// <summary>The codec family of a Matroska codec ID, as <see cref="MatroskaCodec.Family"/> names them.</summary>
    public static string FamilyOf(string codecId) => codecId switch
    {
        "V_VP8" => "vp8",
        "V_VP9" => "vp9",
        "V_AV1" => "av1",
        "A_OPUS" => "opus",
        "A_VORBIS" => "vorbis",
        "V_MPEG4/ISO/AVC" => "avc",
        "V_MPEGH/ISO/HEVC" => "hevc",
        "A_MPEG/L3" => "mp3",
        "A_AC3" => "ac3",
        "A_EAC3" => "eac3",
        "A_FLAC" => "flac",
        _ when codecId.StartsWith("A_AAC", StringComparison.Ordinal) => "aac",
        _ => codecId,
    };

    /// <summary>Describes an MP4 sample entry; throws <see cref="StreamFormatException"/> for a codec that can't be carried over.</summary>
    /// <param name="timescale">The track's timescale, the sample rate to fall back on for audio.</param>
    public static MatroskaCodec FromMp4(byte[] entry, uint timescale)
    {
        string type = Mp4Writer.EntryType(entry);
        switch (type)
        {
            case "avc1" or "avc3":
                return Video(entry, "V_MPEG4/ISO/AVC", "avc", Config(entry, "avcC", required: true));
            case "hvc1" or "hev1":
                return Video(entry, "V_MPEGH/ISO/HEVC", "hevc", Config(entry, "hvcC", required: true));
            case "av01":
                return Video(entry, "V_AV1", "av1", Config(entry, "av1C", required: true));
            case "vp08" or "vp09":
                return Vp(entry, type == "vp08");
            case "mp4a":
            {
                var (objectType, config) = ReadEsds(entry);
                if (objectType is 0x6B or 0x69)
                    return Audio(entry, timescale, "A_MPEG/L3", "mp3", null);
                if (objectType is 0x40 or 0x66 or 0x67 or 0x68)
                {
                    return Audio(entry, timescale, "A_AAC", "aac",
                        config ?? throw new StreamFormatException("an AAC track has no decoder configuration"));
                }

                throw new StreamFormatException($"its audio (MPEG-4 object type 0x{objectType:X2}) can't be saved in a WebM or MKV file");
            }

            case ".mp3":
                return Audio(entry, timescale, "A_MPEG/L3", "mp3", null);
            case "ac-3":
                return Audio(entry, timescale, "A_AC3", "ac3", null);
            case "ec-3":
                return Audio(entry, timescale, "A_EAC3", "eac3", null);
            case "Opus":
                return Opus(entry);
            case "fLaC":
            {
                byte[] dfla = Config(entry, "dfLa", required: true)!;
                if (dfla.Length < 4)
                    throw new StreamFormatException("a FLAC track's description is damaged");
                return Audio(entry, timescale, "A_FLAC", "flac", [.. "fLaC"u8, .. dfla.AsSpan(4)]); // After the full box's version and flags.
            }

            default:
                throw new StreamFormatException($"its codec ({type}) can't be saved in a WebM or MKV file");
        }
    }

    /// <summary>
    /// An MP4 track (read from fragmented MP4 or MPEG-TS) as a Matroska track: the same samples, each block presented at
    /// the sample's composition time on the movie's timeline (its edit list's delay and skipped start applied, as MP4
    /// players do), plus any codec delay, which Matroska players take off again.
    /// </summary>
    public static MatroskaTrack FromMp4Track(Mp4OutputTrack track, uint movieTimescale)
    {
        var codecs = track.SampleEntries.Select(entry => FromMp4(entry, track.Timescale)).ToList();
        var codec = codecs[0];
        foreach (var other in codecs.Skip(1))
        {
            bool samePrivate = (other.Private ?? []).AsSpan().SequenceEqual(codec.Private ?? []);
            if (other.CodecId != codec.CodecId || (!samePrivate && !codec.ConfiguredInBand))
                throw new StreamFormatException("its codec settings change part-way through, which one WebM or MKV track can't hold");
        }

        long delay = 0, mediaTime = 0;
        foreach (var edit in track.Edits)
        {
            if (edit.MediaTime != -1)
            {
                mediaTime = edit.MediaTime;
                break;
            }

            delay += Nanoseconds(edit.Duration, movieTimescale);
        }

        var output = new MatroskaTrack
        {
            IsVideo = codec.IsVideo,
            Family = codec.Family,
            Entry = TrackEntry(codec, Language(track.Language), track.Enabled, ConstantDuration(track)),
        };
        long decodeTime = 0;
        foreach (var sample in track.Samples)
        {
            long start = delay + codec.CodecDelay;
            output.Blocks.Add(new MatroskaBlock(
                sample.Source,
                sample.Offset,
                sample.Size,
                Time: start + Nanoseconds(decodeTime + sample.CompositionOffset - mediaTime, track.Timescale),
                Order: start + Nanoseconds(decodeTime - mediaTime, track.Timescale),
                Duration: Nanoseconds(sample.Duration, track.Timescale),
                sample.IsSync,
                Flags: 0));
            decodeTime += sample.Duration;
        }

        return output;
    }

    /// <summary>The samples' duration in nanoseconds when every one but the last is as long.</summary>
    private static long? ConstantDuration(Mp4OutputTrack track)
    {
        var samples = track.Samples;
        if (samples.Count < 2 || samples.Take(samples.Count - 1).Any(s => s.Duration != samples[0].Duration))
            return null;
        return Nanoseconds(samples[0].Duration, track.Timescale);
    }

    public static long Nanoseconds(long value, uint timescale) =>
        (long)((Int128)value * 1_000_000_000 / timescale);

    /// <summary>
    /// Opus's identification header, as Matroska and Ogg carry it, from MP4's "dOps" box: the same fields, with the
    /// magic signature and version 1 in front and the numbers little-endian.
    /// </summary>
    public static byte[] OpusHead(ReadOnlySpan<byte> dOps)
    {
        if (dOps.Length < 11 || dOps[0] != 0)
            throw new StreamFormatException("an Opus track's description is damaged");
        int channels = dOps[1];
        int family = dOps[10];
        int mappingLength = family == 0 ? 0 : 2 + channels;
        if (dOps.Length < 11 + mappingLength)
            throw new StreamFormatException("an Opus track's description is damaged");

        var head = new byte[19 + mappingLength];
        "OpusHead"u8.CopyTo(head);
        head[8] = 1;
        head[9] = (byte)channels;
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), BinaryPrimitives.ReadUInt16BigEndian(dOps[2..]));
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), BinaryPrimitives.ReadUInt32BigEndian(dOps[4..]));
        BinaryPrimitives.WriteInt16LittleEndian(head.AsSpan(16), BinaryPrimitives.ReadInt16BigEndian(dOps[8..]));
        head[18] = (byte)family;
        dOps.Slice(11, mappingLength).CopyTo(head.AsSpan(19)); // Stream count, coupled count, channel mapping.
        return head;
    }

    /// <summary>
    /// The TrackEntry's elements apart from its number and UID: the codec and its configuration, the picture or sound,
    /// the language, whether it is the default, and the frame duration when every frame is as long.
    /// </summary>
    public static byte[] TrackEntry(MatroskaCodec codec, string language, bool isDefault, long? defaultDuration)
    {
        var w = new EbmlWriter();
        w.UInt(EbmlId.TrackType, codec.IsVideo ? 1u : 2u);
        w.UInt(EbmlId.FlagDefault, isDefault ? 1u : 0u);
        w.String(EbmlId.Language, language);
        w.String(EbmlId.CodecId, codec.CodecId);
        if (codec.Private is { Length: > 0 } config)
            w.Binary(EbmlId.CodecPrivate, config);
        if (codec.CodecDelay > 0)
            w.UInt(EbmlId.CodecDelay, (ulong)codec.CodecDelay);
        if (codec.SeekPreRoll > 0)
            w.UInt(EbmlId.SeekPreRoll, (ulong)codec.SeekPreRoll);
        if (defaultDuration is > 0 and var duration)
            w.UInt(EbmlId.DefaultDuration, (ulong)duration);

        if (codec.IsVideo)
        {
            w.Master(EbmlId.Video, () =>
            {
                w.UInt(EbmlId.PixelWidth, (ulong)codec.Width);
                w.UInt(EbmlId.PixelHeight, (ulong)codec.Height);
                if (codec.DisplayWidth is { } displayWidth)
                {
                    w.UInt(EbmlId.DisplayWidth, (ulong)displayWidth);
                    w.UInt(EbmlId.DisplayHeight, (ulong)codec.Height);
                }

                if (codec.Colour is { } colour)
                {
                    w.Master(EbmlId.Colour, () =>
                    {
                        w.UInt(EbmlId.MatrixCoefficients, (ulong)colour.Matrix);
                        if (colour.BitDepth is { } depth)
                            w.UInt(EbmlId.BitsPerChannel, (ulong)depth);
                        w.UInt(EbmlId.Range, colour.FullRange ? 2u : 1u);
                        w.UInt(EbmlId.TransferCharacteristics, (ulong)colour.Transfer);
                        w.UInt(EbmlId.Primaries, (ulong)colour.Primaries);
                    });
                }
            });
        }
        else
        {
            w.Master(EbmlId.Audio, () =>
            {
                w.Float(EbmlId.SamplingFrequency, codec.SampleRate);
                w.UInt(EbmlId.Channels, (ulong)Math.Max(1, codec.Channels));
            });
        }

        return w.ToArray();
    }

    /// <summary>A language as MP4 packs it (three letters of five bits each) as a code: "eng", or "und" when unknown.</summary>
    public static string Language(ushort packed)
    {
        Span<char> letters = stackalloc char[3];
        for (int i = 0; i < 3; i++)
        {
            int value = (packed >> (10 - 5 * i)) & 0x1F;
            if (value is 0 or > 26)
                return "und";
            letters[i] = (char)(0x60 + value);
        }

        return new string(letters);
    }

    private static MatroskaCodec Video(byte[] entry, string codecId, string family, byte[]? config)
    {
        var children = Children(entry, 86);
        int width = Mp4Read.U16(entry, 32), height = Mp4Read.U16(entry, 34);
        int? displayWidth = null;
        if (Mp4Read.Find(children, "pasp") is { } pasp && pasp.Size >= 16)
        {
            uint h = Mp4Read.U32(entry, pasp.Body), v = Mp4Read.U32(entry, pasp.Body + 4);
            if (h > 0 && v > 0 && h != v)
                displayWidth = (int)Math.Round((double)width * h / v);
        }

        (int, int, int, bool, int?)? colour = null;
        if (Mp4Read.Find(children, "colr") is { } colr && colr.Size >= 19 && Encoding.ASCII.GetString(entry, colr.Body, 4) == "nclx")
        {
            colour = (Mp4Read.U16(entry, colr.Body + 4), Mp4Read.U16(entry, colr.Body + 6), Mp4Read.U16(entry, colr.Body + 8),
                (entry[colr.Body + 10] & 0x80) != 0, null);
        }

        return new MatroskaCodec(codecId, config, family, IsVideo: true)
        {
            Width = width,
            Height = height,
            DisplayWidth = displayWidth,
            Colour = colour,
        };
    }

    /// <summary>VP8 or VP9: no configuration is needed, but VP9's profile, level, bit depth and chroma subsampling are
    /// given as Matroska's codec features, and the colour description is kept.</summary>
    private static MatroskaCodec Vp(byte[] entry, bool vp8)
    {
        var codec = Video(entry, vp8 ? "V_VP8" : "V_VP9", vp8 ? "vp8" : "vp9", null);
        var children = Children(entry, 86);
        if (Mp4Read.Find(children, "vpcC") is not { } vpcc || vpcc.Size < 20 || entry[vpcc.Body] != 1)
            return codec;

        int at = vpcc.Body + 4;
        int profile = entry[at], level = entry[at + 1], bitDepth = entry[at + 2] >> 4, chroma = (entry[at + 2] >> 1) & 7;
        bool fullRange = (entry[at + 2] & 1) != 0;
        return codec with
        {
            Private = vp8 ? null : [1, 1, (byte)profile, 2, 1, (byte)level, 3, 1, (byte)bitDepth, 4, 1, (byte)chroma],
            Colour = codec.Colour ?? (entry[at + 3], entry[at + 4], entry[at + 5], fullRange, bitDepth),
        };
    }

    private static MatroskaCodec Audio(byte[] entry, uint timescale, string codecId, string family, byte[]? config)
    {
        var (channels, sampleRate, _) = AudioHeader(entry);
        return new MatroskaCodec(codecId, config, family, IsVideo: false)
        {
            Channels = channels,
            SampleRate = sampleRate > 0 ? sampleRate : timescale,
        };
    }

    private static MatroskaCodec Opus(byte[] entry)
    {
        byte[] dOps = Config(entry, "dOps", required: true)!;
        byte[] head = OpusHead(dOps);
        int preSkip = BinaryPrimitives.ReadUInt16BigEndian(dOps.AsSpan(2));
        return new MatroskaCodec("A_OPUS", head, "opus", IsVideo: false)
        {
            Channels = dOps[1],
            SampleRate = 48000, // Opus always decodes at 48 kHz; the input rate is only for information.
            CodecDelay = preSkip * 1_000_000_000L / 48000,
            SeekPreRoll = 80_000_000, // 80 ms, as the Opus mapping recommends.
        };
    }

    /// <summary>An AudioSampleEntry's channels, sample rate and where its boxes start (QuickTime versions 1 and 2 are longer).</summary>
    private static (int Channels, double SampleRate, int ChildrenAt) AudioHeader(byte[] entry)
    {
        int version = Mp4Read.U16(entry, 16);
        return version switch
        {
            2 => (Mp4Read.I32(entry, 48), BitConverter.Int64BitsToDouble((long)Mp4Read.U64(entry, 40)), 72),
            1 => (Mp4Read.U16(entry, 24), Mp4Read.U32(entry, 32) >> 16, 52),
            _ => (Mp4Read.U16(entry, 24), Mp4Read.U32(entry, 32) >> 16, 36),
        };
    }

    /// <summary>The body of a configuration box in the entry ("avcC", "esds"...).</summary>
    private static byte[]? Config(byte[] entry, string type, bool required)
    {
        bool audio = Mp4Writer.EntryType(entry) is "mp4a" or ".mp3" or "ac-3" or "ec-3" or "Opus" or "fLaC";
        var children = Children(entry, audio ? AudioHeader(entry).ChildrenAt : 86);
        if (Mp4Read.Find(children, type) is { } box)
            return entry[box.Body..box.End];
        return required ? throw new StreamFormatException($"a track's codec description has no \"{type}\" box") : null;
    }

    private static List<Mp4Box> Children(byte[] entry, int start) =>
        start >= entry.Length ? [] : Mp4Read.Children(entry, start, entry.Length);

    /// <summary>The object type and decoder configuration in an "esds" box's descriptors.</summary>
    private static (byte ObjectType, byte[]? Config) ReadEsds(byte[] entry)
    {
        byte[] esds = Config(entry, "esds", required: true)!;
        byte objectType = 0;
        byte[]? config = null;
        int p = 4; // After the full box's version and flags.
        while (p < esds.Length)
        {
            byte tag = esds[p++];
            int size = 0;
            for (int i = 0; i < 4 && p < esds.Length; i++)
            {
                byte b = esds[p++];
                size = (size << 7) | (b & 0x7F);
                if ((b & 0x80) == 0)
                    break;
            }

            int start = p, end = Math.Min(esds.Length, start + size);
            switch (tag)
            {
                case 0x03: // ES_Descriptor: the decoder configuration is inside, after its own fields.
                    if (start + 3 > esds.Length)
                        return (objectType, config);
                    byte flags = esds[start + 2];
                    p = start + 3;
                    if ((flags & 0x80) != 0)
                        p += 2;
                    if ((flags & 0x40) != 0 && p < esds.Length)
                        p += 1 + esds[p];
                    if ((flags & 0x20) != 0)
                        p += 2;
                    break;
                case 0x04: // DecoderConfigDescriptor: the decoder specific info is inside, after its own fields.
                    if (start < esds.Length)
                        objectType = esds[start];
                    p = start + 13;
                    break;
                case 0x05:
                    config = esds[start..end];
                    p = end;
                    break;
                default:
                    p = end;
                    break;
            }
        }

        return (objectType, config);
    }
}
