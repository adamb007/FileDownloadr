using System.Buffers.Binary;
using System.Text;

namespace FileDownloadr.Core.Streams.Mp4;

/// <summary>One entry of a segment index: a subsegment (media) or, in a hierarchical index, another index.</summary>
/// <param name="Offset">Where it starts in the file.</param>
/// <param name="Time">When it starts, in the index's timescale.</param>
internal sealed record Mp4IndexReference(bool IsIndex, long Offset, long Size, ulong Time, ulong Duration);

/// <summary>Reads an MP4 segment index (<c>sidx</c> box), which lists where each subsegment of a file is and how long it lasts.</summary>
internal static class SegmentIndex
{
    /// <summary>Reads the first <c>sidx</c> box in <paramref name="data"/>, which was read from <paramref name="fileOffset"/> in the file.</summary>
    public static (ulong Timescale, List<Mp4IndexReference> References) Read(ReadOnlySpan<byte> data, long fileOffset)
    {
        int offset = 0;
        while (offset + 8 <= data.Length)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
            string type = Encoding.ASCII.GetString(data.Slice(offset + 4, 4));
            int header = 8;
            if (size == 1)
            {
                if (offset + 16 > data.Length)
                    break;
                ulong large = BinaryPrimitives.ReadUInt64BigEndian(data[(offset + 8)..]);
                size = large > int.MaxValue ? long.MaxValue : (long)large;
                header = 16;
            }
            else if (size == 0)
            {
                size = data.Length - offset;
            }

            if (size < header || size > data.Length - offset)
                break;
            if (type == "sidx")
                return ReadBox(data.Slice(offset + header, (int)size - header), fileOffset + offset + size);
            offset += (int)size;
        }

        throw new StreamFormatException("the stream's index (sidx) couldn't be found");
    }

    /// <param name="anchor">Where the file's subsegments are counted from: just after the box.</param>
    private static (ulong Timescale, List<Mp4IndexReference> References) ReadBox(ReadOnlySpan<byte> body, long anchor)
    {
        if (body.Length < 4)
            throw Damaged();
        byte version = body[0];
        int at = 4;
        if (body.Length < at + (version == 0 ? 16 : 24) + 4)
            throw Damaged();
        at += 4; // reference_ID
        ulong timescale = BinaryPrimitives.ReadUInt32BigEndian(body[at..]);
        at += 4;
        ulong time, firstOffset;
        if (version == 0)
        {
            time = BinaryPrimitives.ReadUInt32BigEndian(body[at..]);
            firstOffset = BinaryPrimitives.ReadUInt32BigEndian(body[(at + 4)..]);
            at += 8;
        }
        else
        {
            time = BinaryPrimitives.ReadUInt64BigEndian(body[at..]);
            firstOffset = BinaryPrimitives.ReadUInt64BigEndian(body[(at + 8)..]);
            at += 16;
        }

        at += 2; // reserved
        int count = BinaryPrimitives.ReadUInt16BigEndian(body[at..]);
        at += 2;
        if (timescale == 0 || body.Length < at + count * 12L || firstOffset > long.MaxValue / 2)
            throw Damaged();

        var references = new List<Mp4IndexReference>(count);
        long position = anchor + (long)firstOffset;
        for (int i = 0; i < count; i++, at += 12)
        {
            uint typeAndSize = BinaryPrimitives.ReadUInt32BigEndian(body[at..]);
            uint duration = BinaryPrimitives.ReadUInt32BigEndian(body[(at + 4)..]);
            long size = typeAndSize & 0x7FFFFFFF;
            if (size == 0)
                throw Damaged();
            references.Add(new Mp4IndexReference((typeAndSize & 0x80000000) != 0, position, size, time, duration));
            position += size;
            time += duration;
        }

        return (timescale, references);
    }

    private static StreamFormatException Damaged() => new("the stream's index (sidx) is damaged");
}
