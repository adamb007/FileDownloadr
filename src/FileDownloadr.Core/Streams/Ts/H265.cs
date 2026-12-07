using FileDownloadr.Core.Streams.Mp4;

namespace FileDownloadr.Core.Streams.Ts;

/// <summary>What an H.265 sequence parameter set says about the stream, for its "hvcC" box and the picture size.</summary>
internal sealed record H265Sps(
    int ProfileSpace, bool Tier, int ProfileIdc, uint CompatibilityFlags, byte[] ConstraintFlags, int LevelIdc,
    int MaxSubLayers, bool TemporalIdNested, int ChromaFormat, int LumaBitDepth, int ChromaBitDepth, int Width, int Height);

/// <summary>
/// H.265 (HEVC) as MPEG-TS carries it (Annex B: start codes before each NAL unit) and as MP4 wants it (each NAL unit
/// after its length, parameter sets in the "hvcC" box of the sample entry). Only the framing changes: the coded picture
/// data is copied unchanged.
/// </summary>
internal static class H265
{
    public const int Vps = 32;
    public const int Sps = 33;
    public const int Pps = 34;
    public const int AccessUnitDelimiter = 35;

    /// <summary>The NAL unit's type: bits 1 to 6 of its first byte (the header is two bytes).</summary>
    public static int Type(ReadOnlySpan<byte> nal) => (nal[0] >> 1) & 0x3F;

    /// <summary>Whether a decoder can start here: an IRAP picture (BLA, IDR or CRA).</summary>
    public static bool IsSyncPoint(ReadOnlySpan<byte> nal) => Type(nal) is >= 16 and <= 21;

    /// <summary>The parameter set's id: in a VPS the first four bits after the header, in an SPS the number after its
    /// profile, tier and level, in a PPS the first number.</summary>
    public static int ParameterSetId(ReadOnlySpan<byte> nal)
    {
        if (nal.Length < 3)
            throw new StreamFormatException("the H.265 video's parameter sets couldn't be read");
        int type = Type(nal);
        if (type == Vps)
            return nal[2] >> 4;
        try
        {
            if (type == Sps)
            {
                var r = new RbspReader(nal[2..]);
                ReadProfileTierLevel(ref r, out _);
                return (int)r.Ue();
            }

            return (int)new RbspReader(nal[2..]).Ue();
        }
        catch (InvalidOperationException)
        {
            throw new StreamFormatException("the H.265 video's parameter sets couldn't be read");
        }
    }

    /// <summary>Reads profile_tier_level for a SPS (which has max_sub_layers_minus1 in front of it).</summary>
    private static void ReadProfileTierLevel(ref RbspReader r, out H265Sps? sps)
    {
        r.Skip(4); // sps_video_parameter_set_id
        int maxSubLayersMinus1 = (int)r.Bits(3);
        bool nested = r.Bit();
        int space = (int)r.Bits(2);
        bool tier = r.Bit();
        int idc = (int)r.Bits(5);
        uint compatibility = r.Bits(32);
        byte[] constraints = new byte[6];
        for (int i = 0; i < 6; i++)
            constraints[i] = (byte)r.Bits(8);
        int level = (int)r.Bits(8);

        var profilePresent = new bool[8];
        var levelPresent = new bool[8];
        for (int i = 0; i < maxSubLayersMinus1; i++)
        {
            profilePresent[i] = r.Bit();
            levelPresent[i] = r.Bit();
        }

        if (maxSubLayersMinus1 > 0)
        {
            for (int i = maxSubLayersMinus1; i < 8; i++)
                r.Skip(2); // reserved_zero_2bits
        }

        for (int i = 0; i < maxSubLayersMinus1; i++)
        {
            if (profilePresent[i])
                r.Skip(88); // Sub-layer profile: 2 + 1 + 5 + 32 + 4 + 43 + 1 bits.
            if (levelPresent[i])
                r.Skip(8);
        }

        sps = new H265Sps(space, tier, idc, compatibility, constraints, level, maxSubLayersMinus1 + 1, nested, 1, 8, 8, 0, 0);
    }

    public static H265Sps ReadSps(ReadOnlySpan<byte> nal)
    {
        try
        {
            var r = new RbspReader(nal[2..]);
            ReadProfileTierLevel(ref r, out var sps);
            r.Ue(); // sps_seq_parameter_set_id
            int chroma = (int)r.Ue();
            bool separatePlanes = false;
            if (chroma == 3)
                separatePlanes = r.Bit();
            int width = (int)r.Ue();
            int height = (int)r.Ue();
            int left = 0, right = 0, top = 0, bottom = 0;
            if (r.Bit())
            {
                left = (int)r.Ue();
                right = (int)r.Ue();
                top = (int)r.Ue();
                bottom = (int)r.Ue();
            }

            int lumaDepth = 8 + (int)r.Ue();
            int chromaDepth = 8 + (int)r.Ue();

            int arrayType = separatePlanes ? 0 : chroma;
            int subWidth = arrayType is 1 or 2 ? 2 : 1;
            int subHeight = arrayType == 1 ? 2 : 1;
            width -= subWidth * (left + right);
            height -= subHeight * (top + bottom);
            if (width <= 0 || height <= 0 || chroma > 3 || lumaDepth > 16 || chromaDepth > 16)
                throw new StreamFormatException("the H.265 video has an impossible picture size");
            return sps! with { ChromaFormat = chroma, LumaBitDepth = lumaDepth, ChromaBitDepth = chromaDepth, Width = width, Height = height };
        }
        catch (InvalidOperationException)
        {
            throw new StreamFormatException("the H.265 video's sequence parameter set couldn't be read");
        }
    }

    /// <summary>The "hvcC" box's contents (ISO/IEC 14496-15, 8.3.3): the SPS's profile, tier and level, then the parameter
    /// sets in arrays (complete, as they are all in the sample entry).</summary>
    public static byte[] DecoderConfiguration(H265Sps sps, IReadOnlyList<byte[]> vps, IReadOnlyList<byte[]> spsList, IReadOnlyList<byte[]> pps)
    {
        var w = new Mp4BoxWriter();
        w.U8(1); // configurationVersion
        w.U8((byte)((sps.ProfileSpace << 6) | (sps.Tier ? 0x20 : 0) | sps.ProfileIdc));
        w.U32(sps.CompatibilityFlags);
        w.Bytes(sps.ConstraintFlags);
        w.U8((byte)sps.LevelIdc);
        w.U16(0xF000); // min_spatial_segmentation_idc: unknown.
        w.U8(0xFC); // parallelismType: unknown.
        w.U8((byte)(0xFC | sps.ChromaFormat));
        w.U8((byte)(0xF8 | (sps.LumaBitDepth - 8)));
        w.U8((byte)(0xF8 | (sps.ChromaBitDepth - 8)));
        w.U16(0); // avgFrameRate: unspecified.
        w.U8((byte)((Math.Min(sps.MaxSubLayers, 7) << 3) | (sps.TemporalIdNested ? 0x04 : 0) | 3)); // constantFrameRate 0, NAL lengths of 4 bytes.
        var arrays = new[] { (Vps, vps), (Sps, spsList), (Pps, pps) }.Where(a => a.Item2.Count > 0).ToList();
        w.U8((byte)arrays.Count);
        foreach (var (type, sets) in arrays)
        {
            w.U8((byte)(0x80 | type));
            w.U16((ushort)sets.Count);
            foreach (byte[] set in sets)
            {
                w.U16((ushort)set.Length);
                w.Bytes(set);
            }
        }

        return w.ToArray();
    }

    /// <summary>An "hvc1" sample entry with the parameter sets.</summary>
    public static byte[] SampleEntry(IReadOnlyList<byte[]> vps, IReadOnlyList<byte[]> spsList, IReadOnlyList<byte[]> pps, H265Sps sps)
    {
        byte[] config = DecoderConfiguration(sps, vps, spsList, pps);
        var w = new Mp4BoxWriter();
        w.Box("hvc1", () =>
        {
            Mp4SampleEntries.VisualHeader(w, sps.Width, sps.Height);
            w.Box("hvcC", () => w.Bytes(config));
        });
        return w.ToArray();
    }
}
