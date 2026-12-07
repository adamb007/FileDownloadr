using System.Buffers.Binary;
using FileDownloadr.Core.Streams.Mp4;

namespace FileDownloadr.Core.Streams.Dash;

/// <summary>
/// Reads what a WebM file's DASH index needs, with a minimal EBML reader: where the Segment's data starts (Cues
/// positions count from there), its timecode scale and duration from the init bytes, and the clusters' positions and
/// times from the Cues element.
/// </summary>
internal static class WebMIndex
{
    private const uint EbmlHeader = 0x1A45DFA3;
    private const uint Segment = 0x18538067;
    private const uint Info = 0x1549A966;
    private const uint TimecodeScale = 0x2AD7B1;
    private const uint Duration = 0x4489;
    private const uint Cluster = 0x1F43B675;
    private const uint Cues = 0x1C53BB6B;
    private const uint CuePoint = 0xBB;
    private const uint CueTime = 0xB3;
    private const uint CueTrackPositions = 0xB7;
    private const uint CueClusterPosition = 0xF1;

    /// <summary>The init bytes of a WebM (or Matroska) file.</summary>
    public static bool IsWebM(ReadOnlySpan<byte> data) => data.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(data) == EbmlHeader;

    /// <param name="SegmentStart">Where the Segment's data starts in the file.</param>
    /// <param name="SegmentSize">How long the Segment's data is, unless it is "unknown".</param>
    /// <param name="TimecodeScale">Nanoseconds per timecode.</param>
    /// <param name="Duration">In timecodes, when the file says.</param>
    public readonly record struct InitInfo(long SegmentStart, long? SegmentSize, ulong TimecodeScale, double? Duration);

    /// <summary>Reads the file's start (its init bytes, which begin at the start of the file).</summary>
    public static InitInfo ReadInit(ReadOnlySpan<byte> data)
    {
        int offset = 0;
        var header = Next(data, ref offset) ?? throw Damaged();
        if (header.Id != EbmlHeader || header.Size is not { } headerSize || header.DataStart + headerSize > data.Length)
            throw Damaged();
        offset = header.DataStart + (int)headerSize;

        var segment = Next(data, ref offset) ?? throw Damaged();
        if (segment.Id != Segment)
            throw Damaged();
        offset = segment.DataStart;

        ulong scale = 1_000_000;
        double? duration = null;
        while (Next(data, ref offset) is { } element && element.Id != Cluster)
        {
            if (element.Size is not { } size || element.DataStart + size > data.Length)
                break; // The init bytes end here.
            var body = data.Slice(element.DataStart, (int)size);
            if (element.Id == Info)
            {
                int inner = 0;
                while (Next(body, ref inner) is { Size: { } length } child && child.DataStart + length <= body.Length)
                {
                    var value = body.Slice(child.DataStart, (int)length);
                    if (child.Id == TimecodeScale)
                        scale = Unsigned(value);
                    else if (child.Id == Duration)
                        duration = Float(value);
                    inner = child.DataStart + (int)length;
                }
            }

            offset = element.DataStart + (int)size;
        }

        if (scale == 0)
            throw Damaged();
        return new InitInfo(segment.DataStart, segment.Size, scale, duration);
    }

    /// <summary>The clusters the Cues point to: (time in timecodes, position from the Segment's data start), in file order.</summary>
    public static List<(ulong Time, long Position)> ReadCues(ReadOnlySpan<byte> data)
    {
        int offset = 0;
        while (Next(data, ref offset) is { Size: { } size } element)
        {
            if (element.DataStart + size > data.Length)
                break;
            var body = data.Slice(element.DataStart, (int)size);
            offset = element.DataStart + (int)size;
            if (element.Id != Cues)
                continue;

            var points = new Dictionary<long, ulong>();
            int at = 0;
            while (Next(body, ref at) is { Size: { } pointSize } point && point.DataStart + pointSize <= body.Length)
            {
                at = point.DataStart + (int)pointSize;
                if (point.Id != CuePoint)
                    continue;
                ulong? time = null;
                long? position = null;
                var pointBody = body.Slice(point.DataStart, (int)pointSize);
                int inner = 0;
                while (Next(pointBody, ref inner) is { Size: { } length } child && child.DataStart + length <= pointBody.Length)
                {
                    var value = pointBody.Slice(child.DataStart, (int)length);
                    if (child.Id == CueTime)
                    {
                        time = Unsigned(value);
                    }
                    else if (child.Id == CueTrackPositions && position is null)
                    {
                        int p = 0;
                        while (Next(value, ref p) is { Size: { } l } c && c.DataStart + l <= value.Length)
                        {
                            if (c.Id == CueClusterPosition)
                                position = (long)Math.Min(Unsigned(value.Slice(c.DataStart, (int)l)), long.MaxValue);
                            p = c.DataStart + (int)l;
                        }
                    }

                    inner = child.DataStart + (int)length;
                }

                if (time is { } t && position is { } pos && (!points.TryGetValue(pos, out ulong earlier) || t < earlier))
                    points[pos] = t;
            }

            var cues = points.OrderBy(p => p.Key).Select(p => (p.Value, p.Key)).ToList();
            if (cues.Count == 0)
                throw new StreamFormatException("the stream's index (WebM Cues) lists no clusters");
            return cues;
        }

        throw new StreamFormatException("the stream's index (WebM Cues) couldn't be found");
    }

    private readonly record struct Element(uint Id, long? Size, int DataStart);

    /// <summary>The element at <paramref name="offset"/> (moving past its header), or null at the end or when damaged.</summary>
    private static Element? Next(ReadOnlySpan<byte> data, ref int offset)
    {
        if (offset >= data.Length)
            return null;
        var rest = data[offset..];
        int idLength = rest[0] == 0 ? 0 : System.Numerics.BitOperations.LeadingZeroCount((uint)rest[0]) - 23;
        if (idLength is < 1 or > 4 || rest.Length <= idLength)
            return null;
        uint id = 0;
        for (int i = 0; i < idLength; i++)
            id = (id << 8) | rest[i];

        var sizeBytes = rest[idLength..];
        int sizeLength = sizeBytes[0] == 0 ? 0 : System.Numerics.BitOperations.LeadingZeroCount((uint)sizeBytes[0]) - 23;
        if (sizeLength is < 1 or > 8 || sizeBytes.Length < sizeLength)
            return null;
        ulong value = (ulong)(sizeBytes[0] & (0xFF >> sizeLength));
        for (int i = 1; i < sizeLength; i++)
            value = (value << 8) | sizeBytes[i];
        bool unknown = value == (1UL << (7 * sizeLength)) - 1;
        int start = offset + idLength + sizeLength;
        offset = start;
        return new Element(id, unknown ? null : (long)Math.Min(value, long.MaxValue), start);
    }

    private static ulong Unsigned(ReadOnlySpan<byte> value)
    {
        if (value.Length > 8)
            throw Damaged();
        ulong result = 0;
        foreach (byte b in value)
            result = (result << 8) | b;
        return result;
    }

    private static double? Float(ReadOnlySpan<byte> value) => value.Length switch
    {
        4 => BinaryPrimitives.ReadSingleBigEndian(value),
        8 => BinaryPrimitives.ReadDoubleBigEndian(value),
        _ => null,
    };

    private static StreamFormatException Damaged() => new("the stream's WebM header is damaged");
}
