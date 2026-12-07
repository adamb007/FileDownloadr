using System.Buffers.Binary;
using System.Text;
using FileDownloadr.Core.Downloads;

namespace FileDownloadr.Core.Streams.Mp4;

/// <summary>A stream's media couldn't be read or saved: damaged, or laid out in a way that isn't supported.</summary>
public sealed class StreamFormatException(string problem) : DownloadException($"The stream couldn't be saved: {problem}.");

/// <summary>Where a box is in a buffer.</summary>
internal readonly record struct Mp4Box(string Type, int Start, int HeaderSize, int Size)
{
    public int Body => Start + HeaderSize;

    public int End => Start + Size;
}

/// <summary>Reads MP4 boxes and the big-endian numbers inside them.</summary>
internal static class Mp4Read
{
    /// <summary>The boxes between <paramref name="start"/> and <paramref name="end"/>, which must fit exactly.</summary>
    public static List<Mp4Box> Children(ReadOnlySpan<byte> data, int start, int end)
    {
        var boxes = new List<Mp4Box>();
        int offset = start;
        while (offset < end)
        {
            if (end - offset < 8)
                throw new StreamFormatException("an MP4 box is cut short");
            long size = BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
            string type = Encoding.ASCII.GetString(data.Slice(offset + 4, 4));
            int header = 8;
            if (size == 1)
            {
                if (end - offset < 16)
                    throw new StreamFormatException("an MP4 box is cut short");
                ulong large = BinaryPrimitives.ReadUInt64BigEndian(data[(offset + 8)..]);
                size = large > int.MaxValue ? long.MaxValue : (long)large;
                header = 16;
            }
            else if (size == 0)
            {
                size = end - offset;
            }

            if (size < header || size > end - offset)
                throw new StreamFormatException($"the MP4 box \"{type}\" doesn't fit");
            boxes.Add(new Mp4Box(type, offset, header, (int)size));
            offset += (int)size;
        }

        return boxes;
    }

    public static List<Mp4Box> Children(ReadOnlySpan<byte> data, Mp4Box parent) => Children(data, parent.Body, parent.End);

    public static Mp4Box? Find(List<Mp4Box> boxes, string type) =>
        boxes.FindIndex(box => box.Type == type) is var i and >= 0 ? boxes[i] : null;

    public static Mp4Box Require(List<Mp4Box> boxes, string type, string what) =>
        Find(boxes, type) ?? throw new StreamFormatException($"{what} has no \"{type}\" box");

    public static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32BigEndian(Slice(data, at, 4));

    public static int I32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadInt32BigEndian(Slice(data, at, 4));

    public static ulong U64(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt64BigEndian(Slice(data, at, 8));

    public static long I64(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadInt64BigEndian(Slice(data, at, 8));

    public static ushort U16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16BigEndian(Slice(data, at, 2));

    public static uint U24(ReadOnlySpan<byte> data, int at) => (uint)(Slice(data, at, 3)[0] << 16 | data[at + 1] << 8 | data[at + 2]);

    private static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> data, int at, int length) =>
        at >= 0 && at + length <= data.Length ? data.Slice(at, length) : throw new StreamFormatException("an MP4 box is cut short");
}

/// <summary>Builds MP4 boxes in memory.</summary>
internal sealed class Mp4BoxWriter
{
    private readonly MemoryStream _stream = new();
    private readonly byte[] _scratch = new byte[8];

    public long Length => _stream.Length;

    public void Box(string type, Action body)
    {
        long start = _stream.Position;
        U32(0);
        Ascii(type);
        body();
        long size = _stream.Position - start;
        if (size > uint.MaxValue)
            throw new InvalidOperationException("An MP4 header box is too large.");
        long end = _stream.Position;
        _stream.Position = start;
        U32((uint)size);
        _stream.Position = end;
    }

    public void FullBox(string type, byte version, uint flags, Action body) =>
        Box(type, () =>
        {
            U8(version);
            U24(flags);
            body();
        });

    public void U8(byte value) => _stream.WriteByte(value);

    public void U16(ushort value)
    {
        BinaryPrimitives.WriteUInt16BigEndian(_scratch, value);
        _stream.Write(_scratch, 0, 2);
    }

    public void U24(uint value)
    {
        U8((byte)(value >> 16));
        U16((ushort)value);
    }

    public void U32(uint value)
    {
        BinaryPrimitives.WriteUInt32BigEndian(_scratch, value);
        _stream.Write(_scratch, 0, 4);
    }

    public void I32(int value) => U32(unchecked((uint)value));

    public void U64(ulong value)
    {
        BinaryPrimitives.WriteUInt64BigEndian(_scratch, value);
        _stream.Write(_scratch, 0, 8);
    }

    public void I64(long value) => U64(unchecked((ulong)value));

    public void Bytes(ReadOnlySpan<byte> bytes) => _stream.Write(bytes);

    public void Zeros(int count)
    {
        for (int i = 0; i < count; i++)
            _stream.WriteByte(0);
    }

    public void Ascii(string text) => Bytes(Encoding.ASCII.GetBytes(text));

    public byte[] ToArray() => _stream.ToArray();
}
