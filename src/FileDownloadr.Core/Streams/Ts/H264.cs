using FileDownloadr.Core.Streams.Mp4;

namespace FileDownloadr.Core.Streams.Ts;

/// <summary>What an H.264 sequence parameter set says about the picture.</summary>
internal sealed record H264Picture(int Width, int Height, int SarWidth, int SarHeight, int ChromaFormat, int LumaBitDepth, int ChromaBitDepth);

/// <summary>
/// H.264 as MPEG-TS carries it (Annex B: start codes before each NAL unit) and as MP4 wants it (each NAL unit after its
/// length, parameter sets in the sample entry). Only the framing changes: the coded picture data is copied unchanged.
/// </summary>
internal static class H264
{
    public const int NonIdrSlice = 1;
    public const int IdrSlice = 5;
    public const int Sei = 6;
    public const int Sps = 7;
    public const int Pps = 8;
    public const int AccessUnitDelimiter = 9;
    private const int RecoveryPointSei = 6;

    private static readonly int[] HighProfiles = [100, 110, 122, 244, 44, 83, 86, 118, 128, 138, 139, 134, 135];

    private static readonly (int W, int H)[] AspectRatios =
    [
        (0, 0), (1, 1), (12, 11), (10, 11), (16, 11), (40, 33), (24, 11), (20, 11), (32, 11),
        (80, 33), (18, 11), (15, 11), (64, 33), (160, 99), (4, 3), (3, 2), (2, 1),
    ];

    /// <summary>The NAL units in an Annex B byte stream, without their start codes or trailing zero bytes.</summary>
    public static List<ArraySegment<byte>> NalUnits(byte[] data)
    {
        var units = new List<ArraySegment<byte>>();
        int start = -1;
        int i = 0;
        while (i + 2 < data.Length)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                if (start >= 0)
                    Add(units, data, start, i);
                i += 3;
                start = i;
            }
            else
            {
                i++;
            }
        }

        if (start >= 0)
            Add(units, data, start, data.Length);
        return units;

        static void Add(List<ArraySegment<byte>> units, byte[] data, int start, int end)
        {
            while (end > start && data[end - 1] == 0)
                end--; // The zero byte of a 4-byte start code, or trailing zeros.
            if (end > start)
                units.Add(new ArraySegment<byte>(data, start, end - start));
        }
    }

    public static int Type(ReadOnlySpan<byte> nal) => nal[0] & 0x1F;

    /// <summary>The parameter set's id: the first number after the NAL header (and, for an SPS, the profile and level).</summary>
    public static int ParameterSetId(ReadOnlySpan<byte> nal)
    {
        try
        {
            var bits = new RbspReader(nal[1..]);
            if (Type(nal) == Sps)
                bits.Skip(24);
            return (int)bits.Ue();
        }
        catch (InvalidOperationException)
        {
            throw new StreamFormatException("the H.264 video's parameter sets couldn't be read");
        }
    }

    /// <summary>Whether a decoder can start here: an IDR picture, or an SEI marking a recovery point.</summary>
    public static bool IsSyncPoint(ReadOnlySpan<byte> nal)
    {
        int type = Type(nal);
        if (type == IdrSlice)
            return true;
        if (type != Sei || nal.Length < 2)
            return false;
        int payloadType = 0;
        int i = 1;
        while (i < nal.Length && nal[i] == 0xFF)
        {
            payloadType += 255;
            i++;
        }

        return i < nal.Length && payloadType + nal[i] == RecoveryPointSei;
    }

    public static H264Picture ReadSps(ReadOnlySpan<byte> nal)
    {
        try
        {
            var r = new RbspReader(nal[1..]);
            int profile = (int)r.Bits(8);
            r.Skip(16); // Constraint flags, level.
            r.Ue(); // seq_parameter_set_id
            int chroma = 1, lumaDepth = 8, chromaDepth = 8;
            bool separatePlanes = false;
            if (Array.IndexOf(HighProfiles, profile) >= 0)
            {
                chroma = (int)r.Ue();
                if (chroma == 3)
                    separatePlanes = r.Bit();
                lumaDepth = 8 + (int)r.Ue();
                chromaDepth = 8 + (int)r.Ue();
                r.Skip(1); // qpprime_y_zero_transform_bypass_flag
                if (r.Bit())
                {
                    for (int i = 0; i < (chroma == 3 ? 12 : 8); i++)
                    {
                        if (r.Bit())
                            SkipScalingList(ref r, i < 6 ? 16 : 64);
                    }
                }
            }

            r.Ue(); // log2_max_frame_num_minus4
            uint pocType = r.Ue();
            if (pocType == 0)
            {
                r.Ue();
            }
            else if (pocType == 1)
            {
                r.Skip(1);
                r.Se();
                r.Se();
                uint cycle = r.Ue();
                for (uint i = 0; i < cycle; i++)
                    r.Se();
            }

            r.Ue(); // max_num_ref_frames
            r.Skip(1); // gaps_in_frame_num_value_allowed_flag
            int widthInMbs = (int)r.Ue() + 1;
            int heightInMapUnits = (int)r.Ue() + 1;
            bool frameMbsOnly = r.Bit();
            if (!frameMbsOnly)
                r.Skip(1);
            r.Skip(1); // direct_8x8_inference_flag
            int cropLeft = 0, cropRight = 0, cropTop = 0, cropBottom = 0;
            if (r.Bit())
            {
                cropLeft = (int)r.Ue();
                cropRight = (int)r.Ue();
                cropTop = (int)r.Ue();
                cropBottom = (int)r.Ue();
            }

            int sarWidth = 1, sarHeight = 1;
            if (r.Bit() && r.Bit()) // VUI, then aspect_ratio_info_present_flag
            {
                int idc = (int)r.Bits(8);
                if (idc == 255)
                {
                    sarWidth = (int)r.Bits(16);
                    sarHeight = (int)r.Bits(16);
                }
                else if (idc > 0 && idc < AspectRatios.Length)
                {
                    (sarWidth, sarHeight) = AspectRatios[idc];
                }

                if (sarWidth == 0 || sarHeight == 0)
                    (sarWidth, sarHeight) = (1, 1);
            }

            int arrayType = separatePlanes ? 0 : chroma;
            int subWidth = arrayType is 1 or 2 ? 2 : 1;
            int subHeight = arrayType == 1 ? 2 : 1;
            int cropX = arrayType == 0 ? 1 : subWidth;
            int cropY = (arrayType == 0 ? 1 : subHeight) * (frameMbsOnly ? 1 : 2);
            int width = widthInMbs * 16 - cropX * (cropLeft + cropRight);
            int height = (frameMbsOnly ? 1 : 2) * heightInMapUnits * 16 - cropY * (cropTop + cropBottom);
            if (width <= 0 || height <= 0)
                throw new StreamFormatException("the H.264 video has an impossible picture size");
            return new H264Picture(width, height, sarWidth, sarHeight, chroma, lumaDepth, chromaDepth);
        }
        catch (InvalidOperationException)
        {
            throw new StreamFormatException("the H.264 video's sequence parameter set couldn't be read");
        }
    }

    private static void SkipScalingList(ref RbspReader r, int size)
    {
        int last = 8, next = 8;
        for (int j = 0; j < size; j++)
        {
            if (next != 0)
                next = (last + r.Se() + 256) % 256;
            last = next == 0 ? last : next;
        }
    }

    /// <summary>An "avc1" sample entry with the parameter sets (lengths of 4 bytes), and a "pasp" box for non-square pixels.</summary>
    public static byte[] SampleEntry(IReadOnlyList<byte[]> spsList, IReadOnlyList<byte[]> ppsList, H264Picture picture)
    {
        byte[] sps = spsList[0];
        var w = new Mp4BoxWriter();
        w.Box("avc1", () =>
        {
            Mp4SampleEntries.VisualHeader(w, picture.Width, picture.Height);
            w.Box("avcC", () =>
            {
                w.U8(1);
                w.U8(sps[1]); // Profile
                w.U8(sps[2]); // Compatibility
                w.U8(sps[3]); // Level
                w.U8(0xFF); // NAL unit lengths of 4 bytes.
                w.U8((byte)(0xE0 | spsList.Count));
                foreach (byte[] set in spsList)
                {
                    w.U16((ushort)set.Length);
                    w.Bytes(set);
                }

                w.U8((byte)ppsList.Count);
                foreach (byte[] set in ppsList)
                {
                    w.U16((ushort)set.Length);
                    w.Bytes(set);
                }

                if (Array.IndexOf(HighProfiles, (int)sps[1]) >= 0)
                {
                    w.U8((byte)(0xFC | picture.ChromaFormat));
                    w.U8((byte)(0xF8 | (picture.LumaBitDepth - 8)));
                    w.U8((byte)(0xF8 | (picture.ChromaBitDepth - 8)));
                    w.U8(0); // No SPS extensions.
                }
            });
            if (picture.SarWidth != picture.SarHeight)
            {
                w.Box("pasp", () =>
                {
                    w.U32((uint)picture.SarWidth);
                    w.U32((uint)picture.SarHeight);
                });
            }
        });
        return w.ToArray();
    }
}

/// <summary>Reads bits from a NAL unit's payload, skipping emulation prevention bytes (00 00 03).</summary>
internal ref struct RbspReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private int _byte;
    private int _bit;
    private int _zeros;
    private byte _current;
    private bool _loaded;

    public bool Bit() => Bits(1) == 1;

    public uint Bits(int count)
    {
        uint value = 0;
        for (int i = 0; i < count; i++)
        {
            if (!_loaded)
                Load();
            value = (value << 1) | (uint)((_current >> (7 - _bit)) & 1);
            if (++_bit == 8)
            {
                _bit = 0;
                _loaded = false;
            }
        }

        return value;
    }

    public void Skip(int count) => Bits(count);

    /// <summary>An unsigned Exp-Golomb number.</summary>
    public uint Ue()
    {
        int zeros = 0;
        while (!Bit())
        {
            if (++zeros > 31)
                throw new InvalidOperationException("An Exp-Golomb number is too long.");
        }

        return zeros == 0 ? 0 : (uint)((1L << zeros) - 1 + Bits(zeros));
    }

    /// <summary>A signed Exp-Golomb number.</summary>
    public int Se()
    {
        uint k = Ue();
        return (k & 1) == 1 ? (int)((k + 1) / 2) : -(int)(k / 2);
    }

    private void Load()
    {
        if (_byte >= _data.Length)
            throw new InvalidOperationException("The parameter set ends too soon.");
        byte b = _data[_byte++];
        if (_zeros >= 2 && b == 3)
        {
            _zeros = 0;
            if (_byte >= _data.Length)
                throw new InvalidOperationException("The parameter set ends too soon.");
            b = _data[_byte++];
        }

        _zeros = b == 0 ? _zeros + 1 : 0;
        _current = b;
        _loaded = true;
    }
}
