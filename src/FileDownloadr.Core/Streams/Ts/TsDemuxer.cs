using FileDownloadr.Core.Streams.Mp4;
using FileDownloadr.Core.Streams.Protection;

namespace FileDownloadr.Core.Streams.Ts;

/// <summary>One PES packet: a timestamped piece of an elementary stream (90 kHz clock, 33 bits, as sent).</summary>
internal sealed record TsPes(long? Pts, long? Dts, byte StreamId, byte[] Payload);

/// <summary>An elementary stream of an MPEG-TS segment, as its stream table describes it, and its PES packets.</summary>
internal sealed class TsElementaryStream(int pid, byte streamType, byte[] descriptors)
{
    public int Pid { get; } = pid;

    public byte StreamType { get; } = streamType;

    public byte[] Descriptors { get; } = descriptors;

    public List<TsPes> Packets { get; } = [];
}

/// <summary>
/// Splits an MPEG-TS segment into its elementary streams. Only the first program is read, as HLS has one. The segment
/// has already passed the content-protection check; scrambled packets are refused here again all the same.
/// </summary>
internal static class TsDemuxer
{
    private const int PacketSize = TsProtection.PacketSize;
    private const byte SyncByte = 0x47;

    public static List<TsElementaryStream> Read(ReadOnlySpan<byte> data)
    {
        if (data.Length % PacketSize != 0)
            throw new StreamFormatException("an MPEG-TS segment ends part-way through a packet");

        int? pmtPid = null;
        Dictionary<int, TsElementaryStream>? streams = null;
        var order = new List<TsElementaryStream>();
        var pesBuffers = new Dictionary<int, MemoryStream>();
        var sections = new Dictionary<int, MemoryStream>();

        for (int offset = 0; offset < data.Length; offset += PacketSize)
        {
            var packet = data.Slice(offset, PacketSize);
            if (packet[0] != SyncByte)
                throw new StreamFormatException("an MPEG-TS segment is damaged (a packet is out of step)");
            if ((packet[3] & 0xC0) != 0)
                throw new ContentProtectedException(ProtectionCheck.Protected("The MPEG-TS packets are scrambled."));

            bool unitStarts = (packet[1] & 0x40) != 0;
            int pid = ((packet[1] & 0x1F) << 8) | packet[2];
            int adaptation = (packet[3] >> 4) & 0x3;
            if ((adaptation & 0x1) == 0)
                continue; // No payload.
            int start = 4;
            if ((adaptation & 0x2) != 0)
                start += 1 + packet[4];
            if (start >= PacketSize)
                continue;
            var payload = packet[start..];

            if (pid == 0 || (pmtPid is { } p && pid == p && streams is null))
            {
                if (Section(sections, pid, unitStarts, payload) is not { } section)
                    continue;
                if (pid == 0)
                    pmtPid ??= ProgramMapPid(section);
                else
                {
                    streams = ReadProgramMap(section);
                    order.AddRange(streams.Values);
                }

                continue;
            }

            if (streams is null || !streams.TryGetValue(pid, out var stream))
                continue; // Before the stream table, or not one of the program's streams.

            if (unitStarts)
            {
                if (pesBuffers.Remove(pid, out var finished))
                    AddPes(stream, finished);
                pesBuffers[pid] = new MemoryStream();
            }

            if (pesBuffers.TryGetValue(pid, out var buffer))
                buffer.Write(payload);
        }

        foreach (var (pid, buffer) in pesBuffers)
            AddPes(streams![pid], buffer);

        if (streams is null)
            throw new StreamFormatException("an MPEG-TS segment has no stream table");
        return order;
    }

    /// <summary>A whole table section once it has arrived (it may span packets), else null.</summary>
    private static byte[]? Section(Dictionary<int, MemoryStream> sections, int pid, bool unitStarts, ReadOnlySpan<byte> payload)
    {
        if (unitStarts)
        {
            int pointer = payload[0];
            if (1 + pointer >= payload.Length)
                return null;
            var buffer = new MemoryStream();
            buffer.Write(payload[(1 + pointer)..]);
            sections[pid] = buffer;
        }
        else if (sections.TryGetValue(pid, out var buffer))
        {
            buffer.Write(payload);
        }
        else
        {
            return null;
        }

        var current = sections[pid];
        if (current.Length < 3)
            return null;
        byte[] bytes = current.ToArray();
        int length = 3 + (((bytes[1] & 0x0F) << 8) | bytes[2]);
        if (bytes.Length < length)
            return null;
        sections.Remove(pid);
        return bytes[..length];
    }

    private static int? ProgramMapPid(byte[] pat)
    {
        if (pat[0] != 0x00)
            throw new StreamFormatException("an MPEG-TS program table couldn't be read");
        int end = pat.Length - 4; // Without the CRC.
        for (int i = 8; i + 4 <= end; i += 4)
        {
            int program = (pat[i] << 8) | pat[i + 1];
            if (program != 0)
                return ((pat[i + 2] & 0x1F) << 8) | pat[i + 3];
        }

        return null;
    }

    private static Dictionary<int, TsElementaryStream> ReadProgramMap(byte[] pmt)
    {
        if (pmt[0] != 0x02 || pmt.Length < 16)
            throw new StreamFormatException("an MPEG-TS stream table couldn't be read");
        int end = pmt.Length - 4;
        int programInfoLength = ((pmt[10] & 0x0F) << 8) | pmt[11];
        var streams = new Dictionary<int, TsElementaryStream>();
        for (int i = 12 + programInfoLength; i + 5 <= end;)
        {
            byte type = pmt[i];
            int pid = ((pmt[i + 1] & 0x1F) << 8) | pmt[i + 2];
            int infoLength = ((pmt[i + 3] & 0x0F) << 8) | pmt[i + 4];
            if (i + 5 + infoLength > end)
                throw new StreamFormatException("an MPEG-TS stream table couldn't be read");
            streams.TryAdd(pid, new TsElementaryStream(pid, type, pmt[(i + 5)..(i + 5 + infoLength)]));
            i += 5 + infoLength;
        }

        return streams;
    }

    private static void AddPes(TsElementaryStream stream, MemoryStream buffer)
    {
        byte[] pes = buffer.ToArray();
        if (pes.Length < 9 || pes[0] != 0 || pes[1] != 0 || pes[2] != 1)
            return; // Not a PES packet (or cut off before its header): nothing usable.
        byte streamId = pes[3];
        int declared = (pes[4] << 8) | pes[5];
        int flags = pes[7] >> 6;
        int headerLength = pes[8];
        int payloadStart = 9 + headerLength;
        if (payloadStart > pes.Length)
            return;

        long? pts = null, dts = null;
        if ((flags & 0x2) != 0 && headerLength >= 5)
            pts = Timestamp(pes, 9);
        if (flags == 0x3 && headerLength >= 10)
            dts = Timestamp(pes, 14);

        int payloadEnd = declared == 0 ? pes.Length : Math.Min(pes.Length, 6 + declared);
        if (payloadEnd < payloadStart)
            return;
        stream.Packets.Add(new TsPes(pts, dts, streamId, pes[payloadStart..payloadEnd]));
    }

    private static long Timestamp(byte[] b, int at) =>
        ((long)(b[at] & 0x0E) << 29) | ((long)b[at + 1] << 22) | ((long)(b[at + 2] & 0xFE) << 14) | ((long)b[at + 3] << 7) | ((long)b[at + 4] >> 1);
}
