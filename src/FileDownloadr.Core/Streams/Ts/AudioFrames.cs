using FileDownloadr.Core.Streams.Mp4;

namespace FileDownloadr.Core.Streams.Ts;

internal enum AudioCodec
{
    /// <summary>AAC in ADTS frames.</summary>
    Aac,

    /// <summary>MPEG-1/2 audio layers I-III (MP3).</summary>
    MpegAudio,

    Ac3,

    Eac3,
}

/// <summary>One audio frame's header.</summary>
/// <param name="Length">The whole frame, header included.</param>
/// <param name="Skip">Header bytes not stored in MP4 (an ADTS header); the rest is copied unchanged.</param>
/// <param name="Samples">Audio samples (per channel) it holds.</param>
/// <param name="Config">What the sample entry depends on: a change means another sample entry.</param>
internal readonly record struct AudioFrame(int Length, int Skip, int Samples, int SampleRate, int Channels, long Config);

/// <summary>Reads the headers of audio frames as MPEG-TS and HLS packed audio carry them, and describes them for MP4.</summary>
internal static class AudioFrames
{
    private static readonly int[] AacRates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    private static readonly int[][] MpegBitrates =
    [
        [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448], // MPEG-1 layer I
        [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384], // MPEG-1 layer II
        [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320], // MPEG-1 layer III
        [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256], // MPEG-2/2.5 layer I
        [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160], // MPEG-2/2.5 layers II and III
    ];

    private static readonly int[] Ac3Bitrates = [32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 448, 512, 576, 640];

    private static readonly int[] Ac3Rates = [48000, 44100, 32000];

    private static readonly int[] Ac3Channels = [2, 1, 2, 3, 3, 4, 4, 5];

    /// <summary>The codec of packed audio, from its first frame.</summary>
    public static AudioCodec? Detect(ReadOnlySpan<byte> data)
    {
        if (data.Length < 6)
            return null;
        if (data[0] == 0x0B && data[1] == 0x77)
            return (data[5] >> 3) > 10 ? AudioCodec.Eac3 : AudioCodec.Ac3;
        if (data[0] == 0xFF && (data[1] & 0xF6) == 0xF0)
            return AudioCodec.Aac; // Sync, then layer 00.
        if (data[0] == 0xFF && (data[1] & 0xE0) == 0xE0 && (data[1] & 0x06) != 0)
            return AudioCodec.MpegAudio;
        return null;
    }

    /// <summary>The frame starting at the beginning of <paramref name="data"/>, or null if no valid header is there.</summary>
    public static AudioFrame? Read(AudioCodec codec, ReadOnlySpan<byte> data) => codec switch
    {
        AudioCodec.Aac => ReadAdts(data),
        AudioCodec.MpegAudio => ReadMpegAudio(data),
        AudioCodec.Ac3 => ReadAc3(data),
        _ => ReadEac3(data),
    };

    private static AudioFrame? ReadAdts(ReadOnlySpan<byte> d)
    {
        if (d.Length < 7 || d[0] != 0xFF || (d[1] & 0xF6) != 0xF0)
            return null;
        bool crc = (d[1] & 0x01) == 0;
        int profile = d[2] >> 6;
        int rateIndex = (d[2] >> 2) & 0x0F;
        int channelConfig = ((d[2] & 0x01) << 2) | (d[3] >> 6);
        int length = ((d[3] & 0x03) << 11) | (d[4] << 3) | (d[5] >> 5);
        int rawBlocks = d[6] & 0x03;
        int header = crc ? 9 : 7;
        if (rateIndex >= AacRates.Length || length <= header)
            return null;
        if (rawBlocks != 0)
            throw new StreamFormatException("its AAC audio packs several blocks into each frame, which can't be saved yet");
        int channels = channelConfig switch { 0 => 2, 7 => 8, _ => channelConfig };
        return new AudioFrame(length, header, 1024, AacRates[rateIndex], channels, (profile << 8) | (rateIndex << 4) | channelConfig);
    }

    private static AudioFrame? ReadMpegAudio(ReadOnlySpan<byte> d)
    {
        if (d.Length < 4 || d[0] != 0xFF || (d[1] & 0xE0) != 0xE0)
            return null;
        int version = (d[1] >> 3) & 0x3; // 0 = 2.5, 2 = 2, 3 = 1
        int layer = (d[1] >> 1) & 0x3; // 1 = III, 2 = II, 3 = I
        int bitrateIndex = d[2] >> 4;
        int rateIndex = (d[2] >> 2) & 0x3;
        int padding = (d[2] >> 1) & 0x1;
        if (version == 1 || layer == 0 || bitrateIndex is 0 or 15 || rateIndex == 3)
            return null;

        bool mpeg1 = version == 3;
        int table = mpeg1 ? 3 - layer : layer == 3 ? 3 : 4;
        int bitrate = MpegBitrates[table][bitrateIndex] * 1000;
        int rate = rateIndex switch
        {
            0 => mpeg1 ? 44100 : version == 2 ? 22050 : 11025,
            1 => mpeg1 ? 48000 : version == 2 ? 24000 : 12000,
            _ => mpeg1 ? 32000 : version == 2 ? 16000 : 8000,
        };
        int samples = layer == 3 ? 384 : layer == 2 || mpeg1 ? 1152 : 576;
        int length = layer == 3
            ? (12 * bitrate / rate + padding) * 4
            : samples / 8 * bitrate / rate + padding;
        int channels = (d[3] >> 6) == 3 ? 1 : 2;
        return new AudioFrame(length, 0, samples, rate, channels, (version << 8) | (rate << 12) | channels);
    }

    private static AudioFrame? ReadAc3(ReadOnlySpan<byte> d)
    {
        if (d.Length < 8 || d[0] != 0x0B || d[1] != 0x77)
            return null;
        int fscod = d[4] >> 6;
        int frmsizecod = d[4] & 0x3F;
        int bsid = d[5] >> 3;
        if (fscod == 3 || frmsizecod >= 38 || bsid > 10)
            return null;
        int bitrate = Ac3Bitrates[frmsizecod >> 1];
        int length = fscod switch
        {
            0 => bitrate * 4,
            1 => (bitrate * 320 / 147 + (frmsizecod & 1)) * 2,
            _ => bitrate * 6,
        };
        var (acmod, lfeon) = Ac3Modes(d);
        return new AudioFrame(length, 0, 1536, Ac3Rates[fscod], Ac3Channels[acmod] + lfeon, Ac3Config(d));
    }

    /// <summary>acmod and lfeon of an AC-3 header (lfeon's position depends on acmod).</summary>
    private static (int Acmod, int Lfeon) Ac3Modes(ReadOnlySpan<byte> d)
    {
        int bits = (d[6] << 8) | d[7];
        int acmod = bits >> 13;
        int position = 3;
        if ((acmod & 1) != 0 && acmod != 1)
            position += 2;
        if ((acmod & 4) != 0)
            position += 2;
        if (acmod == 2)
            position += 2;
        return (acmod, (bits >> (15 - position)) & 1);
    }

    private static long Ac3Config(ReadOnlySpan<byte> d)
    {
        var (acmod, lfeon) = Ac3Modes(d);
        int fscod = d[4] >> 6;
        int bsid = d[5] >> 3;
        int bsmod = d[5] & 0x7;
        int bitRateCode = (d[4] & 0x3F) >> 1;
        // The "dac3" box's 19 bits.
        return (fscod << 22) | (bsid << 17) | (bsmod << 14) | (acmod << 11) | (lfeon << 10) | (bitRateCode << 5);
    }

    private static AudioFrame? ReadEac3(ReadOnlySpan<byte> d)
    {
        if (d.Length < 6 || d[0] != 0x0B || d[1] != 0x77)
            return null;
        int bsid = d[5] >> 3;
        if (bsid is <= 10 or > 16)
            return null;
        int streamType = d[2] >> 6;
        int substream = (d[2] >> 3) & 0x7;
        if (streamType == 1 || substream != 0)
            throw new StreamFormatException("its E-AC-3 audio has more channels than 5.1, which can't be saved yet");
        int length = ((((d[2] & 0x7) << 8) | d[3]) + 1) * 2;
        int fscod = d[4] >> 6;
        int blocks, rate;
        if (fscod == 3)
        {
            int fscod2 = (d[4] >> 4) & 0x3;
            if (fscod2 == 3)
                return null;
            rate = Ac3Rates[fscod2] / 2;
            blocks = 6;
        }
        else
        {
            rate = Ac3Rates[fscod];
            blocks = ((d[4] >> 4) & 0x3) switch { 0 => 1, 1 => 2, 2 => 3, _ => 6 };
        }

        int acmod = (d[4] >> 1) & 0x7;
        int lfeon = d[4] & 0x1;
        long dataRate = (long)length * 8 * rate / (blocks * 256) / 1000;
        return new AudioFrame(length, 0, blocks * 256, rate, Ac3Channels[acmod] + lfeon,
            (dataRate << 16) | ((long)fscod << 12) | ((long)bsid << 4) | ((long)acmod << 1) | (long)lfeon);
    }

    /// <summary>The sample entry for frames with this header.</summary>
    public static byte[] SampleEntry(AudioCodec codec, AudioFrame frame, ReadOnlySpan<byte> header)
    {
        switch (codec)
        {
            case AudioCodec.Aac:
            {
                int profile = header[2] >> 6;
                int rateIndex = (header[2] >> 2) & 0x0F;
                int channelConfig = ((header[2] & 0x01) << 2) | (header[3] >> 6);
                byte[] config = [(byte)(((profile + 1) << 3) | (rateIndex >> 1)), (byte)(((rateIndex & 1) << 7) | (channelConfig << 3))];
                return Mp4SampleEntries.Mp4a(frame.Channels, frame.SampleRate, 0x40, config);
            }

            case AudioCodec.MpegAudio:
                return Mp4SampleEntries.Mp4a(frame.Channels, frame.SampleRate, ((header[1] >> 3) & 0x3) == 3 ? (byte)0x6B : (byte)0x69, null);

            case AudioCodec.Ac3:
            {
                long bits = frame.Config; // fscod .. bit_rate_code, then 5 reserved bits.
                var w = new Mp4BoxWriter();
                w.Box("ac-3", () =>
                {
                    Mp4SampleEntries.AudioHeader(w, frame.Channels, frame.SampleRate);
                    w.Box("dac3", () => w.U24((uint)bits));
                });
                return w.ToArray();
            }

            default:
            {
                long dataRate = frame.Config >> 16;
                long fscod = (frame.Config >> 12) & 0x3, bsid = (frame.Config >> 4) & 0x1F, acmod = (frame.Config >> 1) & 0x7, lfeon = frame.Config & 0x1;
                // data_rate(13) num_ind_sub(3) fscod(2) bsid(5) reserved(1) asvc(1) bsmod(3) acmod(3) lfeon(1) reserved(3)
                // num_dep_sub(4) reserved(1): one independent substream, no dependent ones.
                ulong bits = ((ulong)Math.Min(dataRate, 0x1FFF) << 27) | ((ulong)fscod << 22) | ((ulong)bsid << 17) | ((ulong)acmod << 9) | ((ulong)lfeon << 8);
                var w = new Mp4BoxWriter();
                w.Box("ec-3", () =>
                {
                    Mp4SampleEntries.AudioHeader(w, frame.Channels, frame.SampleRate);
                    w.Box("dec3", () =>
                    {
                        w.U32((uint)(bits >> 8));
                        w.U8((byte)bits);
                    });
                });
                return w.ToArray();
            }
        }
    }
}
