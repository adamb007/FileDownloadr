namespace FileDownloadr.Core.Streams.Protection;

/// <summary>
/// The WebM rules: a track whose content encoding is encryption (<c>ContentEncryption</c>, or
/// <c>ContentEncodingType</c> 1). Encryption is declared in the tracks, so clusters (the media) aren't searched. A segment
/// may be given in part (the start of a file, as a DASH init range), but never an element inside it.
/// </summary>
internal static class WebMProtection
{
    private const uint EbmlHeader = 0x1A45DFA3;
    private const uint Segment = 0x18538067;
    private const uint Cluster = 0x1F43B675;
    private const uint Tracks = 0x1654AE6B;
    private const uint TrackEntry = 0xAE;
    private const uint ContentEncodings = 0x6D80;
    private const uint ContentEncoding = 0x6240;
    private const uint ContentEncodingType = 0x5033;
    private const uint ContentEncryption = 0x5035;
    private const int MaxDepth = 8;

    private static readonly uint[] Containers = [Segment, Tracks, TrackEntry, ContentEncodings, ContentEncoding];

    public static bool LooksLikeWebM(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && ReadId(data, out uint id, out _) && id is EbmlHeader or Cluster;

    public static ProtectionCheck Check(ReadOnlySpan<byte> data) => Walk(data, 0) ?? ProtectionCheck.Clear;

    private static ProtectionCheck? Walk(ReadOnlySpan<byte> data, int depth)
    {
        if (depth > MaxDepth)
            return ProtectionCheck.Uncertain("The WebM segment is nested too deeply to check.");

        int offset = 0;
        while (offset < data.Length)
        {
            var rest = data[offset..];
            if (!ReadId(rest, out uint id, out int idLength) || !ReadSize(rest[idLength..], out long? size, out int sizeLength))
                return ProtectionCheck.Uncertain("The WebM segment is damaged.");

            int header = idLength + sizeLength;
            long length = rest.Length - header;
            if (size is null)
            {
                // Unknown size: allowed for the segment and clusters, which then run to the end.
                if (id is not (Segment or Cluster))
                    return ProtectionCheck.Uncertain("The WebM segment is damaged.");
            }
            else if (size > length && id == Segment && depth == 0)
            {
                // The first part of a file (a DASH init range): what is there is checked, and every element in it
                // must be whole. Encryption is declared in the tracks, so they must be here in full.
            }
            else if (size > length)
            {
                return ProtectionCheck.Uncertain("The WebM segment ends part-way through an element.");
            }
            else
            {
                length = size.Value;
            }

            var body = rest.Slice(header, (int)length);
            if (id == ContentEncryption)
                return ProtectionCheck.Protected("A WebM track is encrypted (ContentEncryption).");
            if (id == ContentEncodingType && ReadUnsigned(body) == 1)
                return ProtectionCheck.Protected("A WebM track is encrypted (ContentEncodingType 1).");
            if (Array.IndexOf(Containers, id) >= 0 && Walk(body, depth + 1) is { } found)
                return found;

            offset += header + (int)length;
        }

        return null;
    }

    /// <summary>An element ID, kept with its length marker as the specification writes it (1 to 4 bytes).</summary>
    private static bool ReadId(ReadOnlySpan<byte> data, out uint id, out int length)
    {
        id = 0;
        length = data.IsEmpty || data[0] == 0 ? 0 : System.Numerics.BitOperations.LeadingZeroCount((uint)data[0]) - 23;
        if (length is < 1 or > 4 || data.Length < length)
            return false;
        for (int i = 0; i < length; i++)
            id = (id << 8) | data[i];
        return true;
    }

    /// <summary>An element size (1 to 8 bytes); null when it is "unknown" (all value bits set).</summary>
    private static bool ReadSize(ReadOnlySpan<byte> data, out long? size, out int length)
    {
        size = null;
        length = data.IsEmpty || data[0] == 0 ? 0 : System.Numerics.BitOperations.LeadingZeroCount((uint)data[0]) - 23;
        if (length is < 1 or > 8 || data.Length < length)
            return false;

        ulong value = (ulong)(data[0] & (0xFF >> length));
        for (int i = 1; i < length; i++)
            value = (value << 8) | data[i];
        ulong unknown = (1UL << (7 * length)) - 1;
        size = value == unknown ? null : (long)value;
        return true;
    }

    private static ulong ReadUnsigned(ReadOnlySpan<byte> body)
    {
        if (body.Length > 8)
            return ulong.MaxValue;
        ulong value = 0;
        foreach (byte b in body)
            value = (value << 8) | b;
        return value;
    }
}
