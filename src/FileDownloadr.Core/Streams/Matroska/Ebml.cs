using System.Buffers.Binary;
using System.Text;
using FileDownloadr.Core.Streams.Mp4;

namespace FileDownloadr.Core.Streams.Matroska;

/// <summary>The Matroska / WebM element IDs used here (RFC 9559), with their length markers.</summary>
internal static class EbmlId
{
    public const uint EbmlHeader = 0x1A45DFA3;
    public const uint EbmlVersion = 0x4286;
    public const uint EbmlReadVersion = 0x42F7;
    public const uint EbmlMaxIdLength = 0x42F2;
    public const uint EbmlMaxSizeLength = 0x42F3;
    public const uint DocType = 0x4282;
    public const uint DocTypeVersion = 0x4287;
    public const uint DocTypeReadVersion = 0x4285;

    public const uint Segment = 0x18538067;
    public const uint SeekHead = 0x114D9B74;
    public const uint Seek = 0x4DBB;
    public const uint SeekId = 0x53AB;
    public const uint SeekPosition = 0x53AC;
    public const uint Info = 0x1549A966;
    public const uint TimestampScale = 0x2AD7B1;
    public const uint Duration = 0x4489;
    public const uint MuxingApp = 0x4D80;
    public const uint WritingApp = 0x5741;

    public const uint Tracks = 0x1654AE6B;
    public const uint TrackEntry = 0xAE;
    public const uint TrackNumber = 0xD7;
    public const uint TrackUid = 0x73C5;
    public const uint TrackType = 0x83;
    public const uint FlagEnabled = 0xB9;
    public const uint FlagDefault = 0x88;
    public const uint DefaultDuration = 0x23E383;
    public const uint Language = 0x22B59C;
    public const uint CodecId = 0x86;
    public const uint CodecPrivate = 0x63A2;
    public const uint CodecDelay = 0x56AA;
    public const uint SeekPreRoll = 0x56BB;
    public const uint TrackOperation = 0xE2;
    public const uint TrackOverlay = 0x6FAB;
    public const uint TrackTranslate = 0x6624;
    public const uint Video = 0xE0;
    public const uint PixelWidth = 0xB0;
    public const uint PixelHeight = 0xBA;
    public const uint DisplayWidth = 0x54B0;
    public const uint DisplayHeight = 0x54BA;
    public const uint Colour = 0x55B0;
    public const uint MatrixCoefficients = 0x55B1;
    public const uint BitsPerChannel = 0x55B2;
    public const uint Range = 0x55B9;
    public const uint TransferCharacteristics = 0x55BA;
    public const uint Primaries = 0x55BB;
    public const uint Audio = 0xE1;
    public const uint SamplingFrequency = 0xB5;
    public const uint Channels = 0x9F;
    public const uint BitDepth = 0x6264;

    public const uint Cues = 0x1C53BB6B;
    public const uint CuePoint = 0xBB;
    public const uint CueTime = 0xB3;
    public const uint CueTrackPositions = 0xB7;
    public const uint CueTrack = 0xF7;
    public const uint CueClusterPosition = 0xF1;
    public const uint CueRelativePosition = 0xF0;

    public const uint Cluster = 0x1F43B675;
    public const uint Timestamp = 0xE7;
    public const uint SimpleBlock = 0xA3;
    public const uint BlockGroup = 0xA0;
    public const uint Block = 0xA1;
    public const uint BlockDuration = 0x9B;
    public const uint ReferenceBlock = 0xFB;

    public const uint Void = 0xEC;
    public const uint Crc32 = 0xBF;
    public const uint Chapters = 0x1043A770;
    public const uint Attachments = 0x1941A469;
    public const uint Tags = 0x1254C367;

    /// <summary>Elements that can only appear directly in the Segment: one of these ends a cluster of unknown size.</summary>
    public static bool IsTopLevel(uint id) =>
        id is Cluster or Cues or SeekHead or Info or Tracks or Chapters or Attachments or Tags or Segment or EbmlHeader;

    /// <summary>The ID's bytes as they are written (its length marker is part of it).</summary>
    public static int Length(uint id) => id > 0xFFFFFF ? 4 : id > 0xFFFF ? 3 : id > 0xFF ? 2 : 1;
}

/// <summary>An element in a buffer: where its data starts, and its size (null when "unknown", running to its parent's end).</summary>
internal readonly record struct EbmlElement(uint Id, int Start, int DataStart, long? Size)
{
    /// <summary>The end of its data; only for elements of known size.</summary>
    public int End => DataStart + (int)Size!.Value;
}

/// <summary>Reads EBML: variable-length IDs and sizes, and the values of elements.</summary>
internal static class EbmlRead
{
    /// <summary>
    /// The element header at <paramref name="at"/>. Throws <see cref="StreamFormatException"/> if it is damaged, or if
    /// an element of known size runs past <paramref name="end"/>.
    /// </summary>
    public static EbmlElement Header(ReadOnlySpan<byte> data, int at, int end)
    {
        if (!TryVint(data[at..end], keepMarker: true, out int idLength, out ulong id) || idLength > 4)
            throw new StreamFormatException("a WebM element is damaged");
        if (!TryVint(data[(at + idLength)..end], keepMarker: false, out int sizeLength, out ulong size))
            throw new StreamFormatException("a WebM element is damaged");

        int dataStart = at + idLength + sizeLength;
        bool unknown = size == (1UL << (7 * sizeLength)) - 1;
        if (!unknown && size > (ulong)(end - dataStart))
            throw new StreamFormatException("a WebM element is cut short");
        return new EbmlElement((uint)id, at, dataStart, unknown ? null : (long)size);
    }

    /// <summary>The elements between <paramref name="start"/> and <paramref name="end"/>, which must all have known sizes.</summary>
    public static List<EbmlElement> Children(ReadOnlySpan<byte> data, int start, int end)
    {
        var elements = new List<EbmlElement>();
        while (start < end)
        {
            var element = Header(data, start, end);
            if (element.Size is null)
                throw new StreamFormatException("a WebM element's size is missing");
            elements.Add(element);
            start = element.End;
        }

        return elements;
    }

    public static List<EbmlElement> Children(ReadOnlySpan<byte> data, EbmlElement parent) => Children(data, parent.DataStart, parent.End);

    /// <summary>A variable-length integer (1 to 8 bytes); with <paramref name="keepMarker"/> its length marker stays in (IDs).</summary>
    public static bool TryVint(ReadOnlySpan<byte> data, bool keepMarker, out int length, out ulong value)
    {
        value = 0;
        length = data.IsEmpty || data[0] == 0 ? 0 : System.Numerics.BitOperations.LeadingZeroCount((uint)data[0]) - 23;
        if (length is < 1 or > 8 || data.Length < length)
            return false;
        value = keepMarker ? data[0] : (ulong)(data[0] & (0xFF >> length));
        for (int i = 1; i < length; i++)
            value = (value << 8) | data[i];
        return true;
    }

    public static ulong UInt(ReadOnlySpan<byte> data, EbmlElement element)
    {
        var body = Body(data, element);
        if (body.Length > 8)
            throw new StreamFormatException("a WebM number is too long");
        ulong value = 0;
        foreach (byte b in body)
            value = (value << 8) | b;
        return value;
    }

    public static long Int(ReadOnlySpan<byte> data, EbmlElement element)
    {
        var body = Body(data, element);
        if (body.Length > 8)
            throw new StreamFormatException("a WebM number is too long");
        long value = body.IsEmpty ? 0 : (sbyte)body[0];
        for (int i = 1; i < body.Length; i++)
            value = (value << 8) | body[i];
        return value;
    }

    public static double Float(ReadOnlySpan<byte> data, EbmlElement element)
    {
        var body = Body(data, element);
        return body.Length switch
        {
            0 => 0,
            4 => BinaryPrimitives.ReadSingleBigEndian(body),
            8 => BinaryPrimitives.ReadDoubleBigEndian(body),
            _ => throw new StreamFormatException("a WebM number is damaged"),
        };
    }

    public static string String(ReadOnlySpan<byte> data, EbmlElement element)
    {
        var body = Body(data, element);
        int nul = body.IndexOf((byte)0);
        return Encoding.UTF8.GetString(nul < 0 ? body : body[..nul]);
    }

    public static ReadOnlySpan<byte> Body(ReadOnlySpan<byte> data, EbmlElement element) => data[element.DataStart..element.End];
}

/// <summary>
/// Builds EBML elements in memory, each with the shortest size that holds it (or always 8 bytes, as
/// <paramref name="large"/> asks).
/// </summary>
internal sealed class EbmlWriter(bool large = false)
{
    private readonly MemoryStream _stream = new();
    private readonly Stack<MemoryStream> _open = new();

    public bool Large { get; } = large;

    private MemoryStream Current => _open.Count > 0 ? _open.Peek() : _stream;

    /// <summary>A master element: the elements <paramref name="body"/> writes go inside it.</summary>
    public void Master(uint id, Action body)
    {
        _open.Push(new MemoryStream());
        body();
        var inner = _open.Pop();
        Binary(id, inner.GetBuffer().AsSpan(0, (int)inner.Length));
    }

    public void Binary(uint id, ReadOnlySpan<byte> body)
    {
        Span<byte> header = stackalloc byte[12];
        int length = Ebml.WriteId(header, id);
        length += Ebml.WriteSize(header[length..], body.Length, Ebml.SizeLength(body.Length, Large));
        Current.Write(header[..length]);
        Current.Write(body);
    }

    public void UInt(uint id, ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        Binary(id, bytes[(8 - Ebml.UIntLength(value))..]);
    }

    /// <summary>An unsigned integer always written in 8 bytes, so the element's size doesn't depend on its value (positions).</summary>
    public void FixedUInt(uint id, ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        Binary(id, bytes);
    }

    public void Int(uint id, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        Binary(id, bytes[(8 - Ebml.IntLength(value))..]);
    }

    public void Float(uint id, double value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(bytes, value);
        Binary(id, bytes);
    }

    public void String(uint id, string value) => Binary(id, Encoding.UTF8.GetBytes(value));

    /// <summary>Bytes that are already whole elements.</summary>
    public void Raw(ReadOnlySpan<byte> elements) => Current.Write(elements);

    public byte[] ToArray() => _stream.ToArray();
}

/// <summary>EBML encoding sums and helpers shared by the writers.</summary>
internal static class Ebml
{
    /// <summary>The bytes an element size takes: the fewest that hold it (a value of all ones means "unknown").</summary>
    public static int SizeLength(long size, bool large = false)
    {
        if (large)
            return 8;
        int length = 1;
        while (length < 8 && (ulong)size >= (1UL << (7 * length)) - 1)
            length++;
        return length;
    }

    public static int WriteSize(Span<byte> destination, long size, int length)
    {
        ulong value = (ulong)size | (1UL << (7 * length)); // The length marker.
        for (int i = length - 1; i >= 0; i--)
        {
            destination[i] = (byte)value;
            value >>= 8;
        }

        return length;
    }

    public static int WriteId(Span<byte> destination, uint id)
    {
        int length = EbmlId.Length(id);
        for (int i = 0; i < length; i++)
            destination[i] = (byte)(id >> (8 * (length - 1 - i)));
        return length;
    }

    /// <summary>The whole size of an element with a body of <paramref name="bodySize"/> bytes.</summary>
    public static long ElementSize(uint id, long bodySize, bool large) => EbmlId.Length(id) + SizeLength(bodySize, large) + bodySize;

    public static int UIntLength(ulong value)
    {
        int length = 1;
        while (length < 8 && value >> (8 * length) != 0)
            length++;
        return length;
    }

    public static int IntLength(long value)
    {
        int length = 1;
        while (length < 8 && (value < -(1L << (8 * length - 1)) || value >= 1L << (8 * length - 1)))
            length++;
        return length;
    }
}
