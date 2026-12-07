using System.Buffers.Binary;
using System.Text;

namespace FileDownloadr.Core.Streams.Protection;

/// <summary>
/// The MP4 rules, for init and media segments (fragmented MP4 / CMAF): boxes that only protected content has.
/// The top-level boxes must fit together exactly; inside each (apart from <c>mdat</c>, the media itself) every place a
/// box could start is searched, so a protection box is found however deeply or oddly it is nested.
/// </summary>
internal static class Mp4Protection
{
    /// <summary>pssh (DRM system data), tenc (track encryption), sinf (protection scheme), encv/enca/enct/encs
    /// (encrypted sample entries) and senc (per-sample encryption data).</summary>
    private static readonly string[] ProtectionBoxes = ["pssh", "tenc", "sinf", "encv", "enca", "enct", "encs", "senc"];

    private static readonly uint[] ProtectionTypes = [.. ProtectionBoxes.Select(name => BinaryPrimitives.ReadUInt32BigEndian(Encoding.ASCII.GetBytes(name)))];

    private static readonly uint Uuid = BinaryPrimitives.ReadUInt32BigEndian("uuid"u8);

    /// <summary>The same boxes in their older PIFF form, as <c>uuid</c> boxes.</summary>
    private static readonly (Guid Id, string Name)[] PiffBoxes =
    [
        (new Guid("d08a4f18-10f3-4a82-b6c8-32d8aba183d3"), "pssh"),
        (new Guid("8974dbce-7be7-4c51-84f9-7148f9882554"), "tenc"),
        (new Guid("a2394f52-5a9b-4f14-a244-6c427c648df4"), "senc"),
    ];

    public static ProtectionCheck Check(ReadOnlySpan<byte> data)
    {
        long offset = 0;
        while (offset < data.Length)
        {
            var rest = data[(int)offset..];
            if (rest.Length < 8)
                return ProtectionCheck.Uncertain("The segment ends part-way through an MP4 box.");

            long size = BinaryPrimitives.ReadUInt32BigEndian(rest);
            var typeBytes = rest.Slice(4, 4);
            if (typeBytes.IndexOfAnyExceptInRange((byte)0x20, (byte)0x7E) >= 0)
            {
                return ProtectionCheck.Uncertain(offset == 0
                    ? "The segment isn't in a format that can be checked."
                    : "The segment's MP4 boxes are damaged.");
            }

            string type = Encoding.ASCII.GetString(typeBytes);
            int header = 8;
            if (size == 1)
            {
                if (rest.Length < 16)
                    return ProtectionCheck.Uncertain("The segment ends part-way through an MP4 box.");
                ulong large = BinaryPrimitives.ReadUInt64BigEndian(rest[8..]);
                size = large > long.MaxValue ? long.MaxValue : (long)large;
                header = 16;
            }
            else if (size == 0)
            {
                size = rest.Length; // Runs to the end.
            }

            if (size < header || size > rest.Length)
                return ProtectionCheck.Uncertain($"The MP4 box \"{type}\" doesn't fit in the segment.");

            if (Array.IndexOf(ProtectionBoxes, type) >= 0)
                return Found(type);

            if (type != "mdat" && Search(rest[..(int)size]) is { } found)
                return found;

            offset += size;
        }

        return ProtectionCheck.Clear;
    }

    /// <summary>Looks for a protection box starting anywhere in one top-level box, the box itself included (a PIFF uuid).</summary>
    private static ProtectionCheck? Search(ReadOnlySpan<byte> box)
    {
        for (int start = 0; start + 8 <= box.Length; start++)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(box[start..]);
            if (size < 8 || size > box.Length - start)
                continue;

            uint type = BinaryPrimitives.ReadUInt32BigEndian(box[(start + 4)..]);
            int index = Array.IndexOf(ProtectionTypes, type);
            if (index >= 0)
                return Found(ProtectionBoxes[index]);

            if (size >= 24 && type == Uuid)
            {
                var id = new Guid(box.Slice(start + 8, 16), bigEndian: true);
                foreach (var (piff, name) in PiffBoxes)
                {
                    if (id == piff)
                        return Found($"{name} (PIFF)");
                }
            }
        }

        return null;
    }

    private static ProtectionCheck Found(string box) =>
        ProtectionCheck.Protected($"The segment has an MP4 \"{box}\" box, which only encrypted content has.");
}
