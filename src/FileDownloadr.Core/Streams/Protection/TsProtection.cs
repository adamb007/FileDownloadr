namespace FileDownloadr.Core.Streams.Protection;

/// <summary>
/// The MPEG-TS rules: scrambled packets, conditional-access descriptors, and the stream types Apple uses for SAMPLE-AES
/// (which the playlist should already have declared).
/// </summary>
internal static class TsProtection
{
    public const int PacketSize = 188;
    private const byte SyncByte = 0x47;
    private const byte ConditionalAccessDescriptor = 0x09;

    /// <summary>H.264, AAC, AC-3 and E-AC-3 encrypted with SAMPLE-AES.</summary>
    private static readonly byte[] SampleAesStreamTypes = [0xDB, 0xCF, 0xC1, 0xC2];

    public static bool LooksLikeTs(ReadOnlySpan<byte> data) =>
        data.Length >= PacketSize && data[0] == SyncByte && (data.Length == PacketSize || data[PacketSize] == SyncByte);

    public static ProtectionCheck Check(ReadOnlySpan<byte> data)
    {
        if (data.Length % PacketSize != 0)
            return ProtectionCheck.Uncertain("The MPEG-TS segment ends part-way through a packet.");

        int? pmtPid = null;
        bool sawProgramMap = false;
        for (int offset = 0; offset < data.Length; offset += PacketSize)
        {
            var packet = data.Slice(offset, PacketSize);
            if (packet[0] != SyncByte)
                return ProtectionCheck.Uncertain("The MPEG-TS segment is damaged (a packet is out of step).");
            if ((packet[3] & 0xC0) != 0)
                return ProtectionCheck.Protected("The MPEG-TS packets are scrambled.");

            bool sectionStarts = (packet[1] & 0x40) != 0;
            int pid = ((packet[1] & 0x1F) << 8) | packet[2];
            if (!sectionStarts || (pid != 0 && pid != pmtPid))
                continue;

            var section = Section(packet);
            if (section.IsEmpty)
                continue;

            if (pid == 0)
            {
                pmtPid = ProgramMapPid(section);
                if (pmtPid is null)
                    return ProtectionCheck.Uncertain("The MPEG-TS program table couldn't be read.");
            }
            else if (CheckProgramMap(section) is { } found)
            {
                return found;
            }
            else
            {
                sawProgramMap = true;
            }
        }

        // Without the stream table, nothing says what the streams are or whether they're encrypted.
        return sawProgramMap
            ? ProtectionCheck.Clear
            : ProtectionCheck.Uncertain("The MPEG-TS segment has no stream table, so it couldn't be checked.");
    }

    /// <summary>The table section starting in this packet, after the adaptation field and pointer.</summary>
    private static ReadOnlySpan<byte> Section(ReadOnlySpan<byte> packet)
    {
        int adaptation = (packet[3] >> 4) & 0x3;
        if ((adaptation & 0x1) == 0)
            return default; // No payload.
        int start = 4;
        if ((adaptation & 0x2) != 0)
            start += 1 + packet[4];
        int pointer = packet[start];
        return packet[(start + 1 + pointer)..];
    }

    private static int? ProgramMapPid(ReadOnlySpan<byte> pat)
    {
        if (pat[0] != 0x00)
            return null;
        int sectionLength = ((pat[1] & 0x0F) << 8) | pat[2];
        int end = 3 + sectionLength - 4; // Without the CRC.
        for (int i = 8; i + 4 <= end; i += 4)
        {
            int program = (pat[i] << 8) | pat[i + 1];
            if (program != 0)
                return ((pat[i + 2] & 0x1F) << 8) | pat[i + 3];
        }

        return null;
    }

    private static ProtectionCheck? CheckProgramMap(ReadOnlySpan<byte> pmt)
    {
        if (pmt[0] != 0x02)
            return ProtectionCheck.Uncertain("The MPEG-TS stream table couldn't be read.");
        int sectionLength = ((pmt[1] & 0x0F) << 8) | pmt[2];
        int end = 3 + sectionLength - 4;
        if (end > pmt.Length)
            return ProtectionCheck.Uncertain("The MPEG-TS stream table is too long to check.");

        int programInfoLength = ((pmt[10] & 0x0F) << 8) | pmt[11];
        if (HasConditionalAccess(pmt.Slice(12, programInfoLength)))
            return ProtectionCheck.Protected("The MPEG-TS segment uses conditional access (encryption).");

        for (int i = 12 + programInfoLength; i + 5 <= end;)
        {
            byte streamType = pmt[i];
            int infoLength = ((pmt[i + 3] & 0x0F) << 8) | pmt[i + 4];
            if (Array.IndexOf(SampleAesStreamTypes, streamType) >= 0)
                return ProtectionCheck.Protected($"The MPEG-TS segment has a stream encrypted with SAMPLE-AES (type 0x{streamType:X2}).");
            if (HasConditionalAccess(pmt.Slice(i + 5, infoLength)))
                return ProtectionCheck.Protected("The MPEG-TS segment uses conditional access (encryption).");
            i += 5 + infoLength;
        }

        return null;
    }

    private static bool HasConditionalAccess(ReadOnlySpan<byte> descriptors)
    {
        for (int i = 0; i + 2 <= descriptors.Length; i += 2 + descriptors[i + 1])
        {
            if (descriptors[i] == ConditionalAccessDescriptor)
                return true;
        }

        return false;
    }
}
