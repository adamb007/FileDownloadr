namespace FileDownloadr.Core.Streams.Mp4;

/// <summary>The common parts of sample entries (ISO/IEC 14496-12), for codecs whose description is built here.</summary>
internal static class Mp4SampleEntries
{
    /// <summary>A VisualSampleEntry's fields, before its codec configuration box.</summary>
    public static void VisualHeader(Mp4BoxWriter w, int width, int height)
    {
        w.Zeros(6);
        w.U16(1); // data_reference_index
        w.Zeros(16);
        w.U16((ushort)Math.Min(width, ushort.MaxValue));
        w.U16((ushort)Math.Min(height, ushort.MaxValue));
        w.U32(0x00480000); // 72 dpi
        w.U32(0x00480000);
        w.U32(0);
        w.U16(1); // frame_count
        w.Zeros(32); // compressorname
        w.U16(0x0018); // depth
        w.U16(0xFFFF); // pre_defined = -1
    }

    /// <summary>An AudioSampleEntry's fields, before its codec configuration box.</summary>
    public static void AudioHeader(Mp4BoxWriter w, int channels, int sampleRate)
    {
        w.Zeros(6);
        w.U16(1); // data_reference_index
        w.Zeros(8);
        w.U16((ushort)channels);
        w.U16(16); // samplesize
        w.U32(0);
        w.U32(sampleRate <= ushort.MaxValue ? (uint)sampleRate << 16 : 0);
    }

    /// <summary>An "mp4a" entry: MPEG-4 audio (AAC, with its AudioSpecificConfig) or MPEG-1/2 audio (MP3).</summary>
    /// <param name="objectType">0x40 for MPEG-4 audio, 0x6B for MPEG-1 audio, 0x69 for MPEG-2 audio.</param>
    public static byte[] Mp4a(int channels, int sampleRate, byte objectType, byte[]? decoderConfig)
    {
        var w = new Mp4BoxWriter();
        w.Box("mp4a", () =>
        {
            AudioHeader(w, channels, sampleRate);
            w.FullBox("esds", 0, 0, () =>
            {
                int configLength = decoderConfig is null ? 0 : 2 + decoderConfig.Length;
                int decoderLength = 13 + configLength;
                Descriptor(w, 0x03, 3 + 2 + decoderLength + 3);
                w.U16(0); // ES_ID
                w.U8(0); // No dependencies, URL or OCR stream.
                Descriptor(w, 0x04, decoderLength);
                w.U8(objectType);
                w.U8(0x15); // Audio stream, upstream 0, reserved 1.
                w.U24(0); // bufferSizeDB
                w.U32(0); // maxBitrate
                w.U32(0); // avgBitrate
                if (decoderConfig is not null)
                {
                    Descriptor(w, 0x05, decoderConfig.Length);
                    w.Bytes(decoderConfig);
                }

                Descriptor(w, 0x06, 1);
                w.U8(0x02); // SL config: predefined for MP4.
            });
        });
        return w.ToArray();
    }

    private static void Descriptor(Mp4BoxWriter w, byte tag, int length)
    {
        if (length > 127)
            throw new InvalidOperationException("Descriptor too long.");
        w.U8(tag);
        w.U8((byte)length);
    }
}
