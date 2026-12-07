using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Streams.Remux;

/// <summary>Builds MPEG-TS segments and the H.264 and audio frames inside them, independently of the app's readers.</summary>
internal static class TsBuilder
{
    public const int PmtPid = 0x1000;
    public const int VideoPid = 0x100;
    public const int AudioPid = 0x101;
    public const long Wrap = 1L << 33;

    /// <summary>Writes bits, Exp-Golomb numbers included, for parameter sets.</summary>
    public sealed class Bits
    {
        private readonly List<bool> _bits = [];

        public Bits U(int count, long value)
        {
            for (int i = count - 1; i >= 0; i--)
                _bits.Add(((value >> i) & 1) == 1);
            return this;
        }

        public Bits Ue(uint value)
        {
            ulong v = (ulong)value + 1;
            int length = 64 - System.Numerics.BitOperations.LeadingZeroCount(v);
            U(length - 1, 0);
            return U(length, (long)v);
        }

        public Bits Se(int value) => Ue(value > 0 ? (uint)(2 * value - 1) : (uint)(-2 * value));

        /// <summary>The bytes, with the stop bit and padding (rbsp_trailing_bits).</summary>
        public byte[] Rbsp()
        {
            var bits = new List<bool>(_bits) { true };
            while (bits.Count % 8 != 0)
                bits.Add(false);
            var bytes = new byte[bits.Count / 8];
            for (int i = 0; i < bits.Count; i++)
            {
                if (bits[i])
                    bytes[i / 8] |= (byte)(0x80 >> (i % 8));
            }

            return bytes;
        }
    }

    /// <summary>Adds emulation prevention bytes: 00 00 followed by 00-03 gets a 03 between.</summary>
    public static byte[] Escape(byte[] rbsp)
    {
        var output = new List<byte>();
        int zeros = 0;
        foreach (byte b in rbsp)
        {
            if (zeros >= 2 && b <= 3)
            {
                output.Add(3);
                zeros = 0;
            }

            output.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }

        return [.. output];
    }

    /// <summary>An SPS. High profile (100) has the chroma and bit depth fields, and here a scaling list to skip.</summary>
    public static byte[] Sps(int profile, int widthMbs, int heightMbs, int cropBottom = 0, (int W, int H)? sar = null, uint id = 0, int level = 40)
    {
        var bits = new Bits().U(8, profile).U(8, 0).U(8, level).Ue(id);
        if (profile == 100)
        {
            bits.Ue(1).Ue(0).Ue(0).U(1, 0); // 4:2:0, 8 bits, no transform bypass.
            bits.U(1, 1).U(1, 1).Se(-8); // A scaling list (that ends straight away)...
            bits.U(7, 0); // ...and seven that aren't there.
        }

        bits.Ue(0).Ue(0).Ue(2); // log2_max_frame_num, POC type 0, log2_max_poc_lsb
        bits.Ue(4).U(1, 0); // References, no gaps.
        bits.Ue((uint)widthMbs - 1).Ue((uint)heightMbs - 1);
        bits.U(1, 1).U(1, 1); // Frames only, direct 8x8.
        if (cropBottom > 0)
            bits.U(1, 1).Ue(0).Ue(0).Ue(0).Ue((uint)cropBottom / 2);
        else
            bits.U(1, 0);
        if (sar is { } s)
            bits.U(1, 1).U(1, 1).U(8, 255).U(16, s.W).U(16, s.H).U(1, 0).U(1, 0).U(1, 0).U(1, 0).U(1, 0).U(1, 0).U(1, 0).U(1, 0);
        else
            bits.U(1, 0);
        return [0x67, .. Escape(bits.Rbsp())];
    }

    public static byte[] Pps(uint id = 0) => [0x68, .. Escape(new Bits().Ue(id).Ue(0).U(1, 0).U(1, 0).Ue(0).Ue(0).Ue(0).U(1, 0).U(2, 0).Se(0).Se(0).Se(0).U(3, 0).Rbsp())];

    public static byte[] Aud => [0x09, 0xF0];

    public static byte[] RecoveryPointSei => [0x06, 0x06, 0x01, 0x80, 0x80];

    public static byte[] UserDataSei => [0x06, 0x05, 0x02, 0x11, 0x22, 0x80];

    /// <summary>A slice NAL unit; its bytes never contain a start code (no zeros).</summary>
    public static byte[] Slice(bool idr, int length, int seed)
    {
        byte[] body = TestData.RandomBytes(length, seed);
        for (int i = 0; i < body.Length; i++)
            body[i] = (byte)(body[i] | 1);
        return [idr ? (byte)0x65 : (byte)0x41, .. body];
    }

    /// <summary>NAL units with start codes (4 bytes for the first, 3 for the rest).</summary>
    public static byte[] AnnexB(params byte[][] nals) =>
        [.. nals.SelectMany((nal, i) => i == 0 ? (byte[])[0, 0, 0, 1, .. nal] : [0, 0, 1, .. nal])];

    /// <summary>The same NAL units as MP4 stores them: each after its 4-byte length.</summary>
    public static byte[] LengthPrefixed(params byte[][] nals) =>
        [.. nals.SelectMany(nal => (byte[])[(byte)(nal.Length >> 24), (byte)(nal.Length >> 16), (byte)(nal.Length >> 8), (byte)nal.Length, .. nal])];

    public static byte[] Adts(byte[] raw, int profile = 1, int rateIndex = 3, int channels = 2)
    {
        int length = raw.Length + 7;
        return
        [
            0xFF, 0xF1, (byte)((profile << 6) | (rateIndex << 2) | (channels >> 2)), (byte)(((channels & 3) << 6) | (length >> 11)),
            (byte)(length >> 3), (byte)(((length & 7) << 5) | 0x1F), 0xFC, .. raw,
        ];
    }

    /// <summary>A PES packet. Video ones are usually unbounded (length 0).</summary>
    public static byte[] Pes(byte streamId, long? pts, long? dts, byte[] payload, bool bounded = true)
    {
        var header = new List<byte>();
        if (pts is { } p)
            header.AddRange(Timestamp(dts is null ? 0x2 : 0x3, p));
        if (dts is { } d)
            header.AddRange(Timestamp(0x1, d));
        int length = 3 + header.Count + payload.Length;
        int declared = bounded && length <= 0xFFFF ? length : 0;
        byte flags = (byte)(pts is null ? 0 : dts is null ? 0x80 : 0xC0);
        return [0, 0, 1, streamId, (byte)(declared >> 8), (byte)declared, 0x80, flags, (byte)header.Count, .. header, .. payload];
    }

    private static byte[] Timestamp(int prefix, long value)
    {
        long t = value & (Wrap - 1);
        return
        [
            (byte)((prefix << 4) | (int)((t >> 29) & 0x0E) | 1), (byte)(t >> 22), (byte)(((t >> 14) & 0xFE) | 1), (byte)(t >> 7), (byte)(((t << 1) & 0xFE) | 1),
        ];
    }

    /// <summary>Splits a PES packet (or a table section, with its pointer field) into TS packets, padding the last.</summary>
    public static IEnumerable<byte[]> Packets(int pid, byte[] payload, int scrambling = 0)
    {
        int offset = 0;
        bool first = true;
        while (offset < payload.Length)
        {
            int take = Math.Min(184, payload.Length - offset);
            var packet = new byte[188];
            packet[0] = 0x47;
            packet[1] = (byte)((first ? 0x40 : 0) | (pid >> 8));
            packet[2] = (byte)pid;
            int start = 4;
            if (take < 184)
            {
                int adaptation = 183 - take;
                packet[3] = (byte)((scrambling << 6) | 0x30);
                packet[4] = (byte)adaptation;
                if (adaptation > 0)
                {
                    packet[5] = 0;
                    packet.AsSpan(6, adaptation - 1).Fill(0xFF);
                }

                start = 5 + adaptation;
            }
            else
            {
                packet[3] = (byte)((scrambling << 6) | 0x10);
            }

            payload.AsSpan(offset, take).CopyTo(packet.AsSpan(start));
            offset += take;
            first = false;
            yield return packet;
        }
    }

    public static byte[] Pat() =>
        [.. Packets(0, [0, 0x00, 0xB0, 13, 0, 1, 0xC1, 0, 0, 0, 1, (byte)(0xE0 | (PmtPid >> 8)), PmtPid & 0xFF, 0, 0, 0, 0]).Single()];

    public static byte[] Pmt(params (byte Type, int Pid, byte[] Descriptors)[] streams)
    {
        byte[] streamBytes =
        [
            .. streams.SelectMany(s => (byte[])
                [s.Type, (byte)(0xE0 | (s.Pid >> 8)), (byte)s.Pid, (byte)(0xF0 | (s.Descriptors.Length >> 8)), (byte)s.Descriptors.Length, .. s.Descriptors]),
        ];
        int sectionLength = 9 + streamBytes.Length + 4;
        return [.. Packets(PmtPid,
        [
            0, 0x02, (byte)(0xB0 | (sectionLength >> 8)), (byte)sectionLength, 0, 1, 0xC1, 0, 0,
            (byte)(0xE0 | (VideoPid >> 8)), VideoPid & 0xFF, 0xF0, 0, .. streamBytes, 0, 0, 0, 0,
        ]).SelectMany(p => p)];
    }

    /// <summary>A segment: the tables, then each PES packet's TS packets in the order given.</summary>
    public static byte[] Segment((byte Type, int Pid, byte[] Descriptors)[] streams, IEnumerable<(int Pid, byte[] Pes)> pes) =>
        [.. Pat(), .. Pmt(streams), .. pes.SelectMany(p => Packets(p.Pid, p.Pes).SelectMany(packet => packet))];

    public static readonly (byte, int, byte[])[] H264AndAac = [(0x1B, VideoPid, []), (0x0F, AudioPid, [])];

    public static readonly (byte, int, byte[])[] H264Only = [(0x1B, VideoPid, [])];

    /// <summary>
    /// Audio frames as PES packets cut at the given sizes (so frames span packets; 0 for one per frame), each packet timestamped with the
    /// time of the first frame starting in it.
    /// </summary>
    public static IEnumerable<(int Pid, byte[] Pes)> AudioPes(IReadOnlyList<byte[]> frames, IReadOnlyList<long> times, int chunk, byte streamId = 0xC0)
    {
        byte[] all = [.. frames.SelectMany(f => f)];
        var starts = new List<int>();
        int at = 0;
        foreach (var frame in frames)
        {
            starts.Add(at);
            at += frame.Length;
        }

        if (chunk <= 0)
        {
            for (int i = 0; i < frames.Count; i++)
                yield return (AudioPid, Pes(streamId, times[i], null, frames[i]));
            yield break;
        }

        for (int offset = 0; offset < all.Length; offset += chunk)
        {
            int end = Math.Min(all.Length, offset + chunk);
            int first = starts.FindIndex(s => s >= offset && s < end);
            yield return (AudioPid, Pes(streamId, first < 0 ? null : times[first], null, all[offset..end]));
        }
    }

    /// <summary>An ID3 tag with the PRIV frame that gives packed audio its MPEG-TS timestamp.</summary>
    public static byte[] Id3Timestamp(long timestamp)
    {
        byte[] owner = [.. "com.apple.streaming.transportStreamTimestamp"u8, 0];
        byte[] body = [.. owner, 0, 0, 0, (byte)(timestamp >> 32), (byte)(timestamp >> 24), (byte)(timestamp >> 16), (byte)(timestamp >> 8), (byte)timestamp];
        byte[] frame = [.. "PRIV"u8, .. Syncsafe(body.Length), 0, 0, .. body];
        return [.. "ID3"u8, 4, 0, 0, .. Syncsafe(frame.Length), .. frame];
    }

    private static byte[] Syncsafe(int value) => [(byte)((value >> 21) & 0x7F), (byte)((value >> 14) & 0x7F), (byte)((value >> 7) & 0x7F), (byte)(value & 0x7F)];
}
