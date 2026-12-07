using System.Buffers.Binary;
using System.Text;

namespace FileDownloadr.Core.Tests.Streams.Remux;

/// <summary>
/// Reads back a Matroska or WebM file, independently of the app's own reader, and checks that it hangs together: the
/// Segment's size is the rest of the file, the SeekHead points at the elements it names, every cue points at a cluster
/// and at a keyframe of its track with its time, and every block's timestamp fits its cluster.
/// </summary>
internal static class MatroskaInspector
{
    public sealed record Track(
        ulong Number, ulong Uid, ulong Type, string CodecId, byte[]? CodecPrivate, ulong? CodecDelay, ulong? SeekPreRoll,
        ulong? DefaultDuration, string? Language, ulong FlagDefault, ulong? Width, ulong? Height, ulong? DisplayWidth,
        double? SamplingFrequency, ulong? Channels, Dictionary<uint, byte[]> Colour);

    /// <param name="Time">The block's timestamp, in ticks.</param>
    /// <param name="Data">Its data after the block header (lacing included).</param>
    /// <param name="Group">Written as a BlockGroup, with its other elements by ID.</param>
    public sealed record Block(ulong Track, long Time, bool Key, byte Flags, byte[] Data, long Cluster, Dictionary<uint, byte[]>? Group);

    public sealed record Cue(ulong Time, ulong Track, ulong ClusterPosition, ulong? RelativePosition);

    public sealed record File(
        string DocType, ulong DocTypeVersion, ulong TimestampScale, double Duration, string MuxingApp, string WritingApp,
        List<uint> SegmentChildren, List<Track> Tracks, List<Block> Blocks, List<Cue> Cues, List<long> Clusters)
    {
        public List<Block> BlocksOf(ulong track) => [.. Blocks.Where(b => b.Track == track)];
    }

    private readonly record struct Element(uint Id, int Start, int Body, int End);

    public static File Read(byte[] data)
    {
        var top = Elements(data, 0, data.Length);
        Assert.Equal(2, top.Count);
        Assert.Equal(0x1A45DFA3u, top[0].Id);
        var header = Children(data, top[0]);
        string docType = Text(data, header.Single(e => e.Id == 0x4282));
        ulong docTypeVersion = UInt(data, header.Single(e => e.Id == 0x4287));

        var segment = top[1];
        Assert.Equal(0x18538067u, segment.Id);
        Assert.Equal(data.Length, segment.End); // A known size: the rest of the file.
        int segmentStart = segment.Body;
        var level1 = Children(data, segment);

        var seekHead = level1.Single(e => e.Id == 0x114D9B74);
        foreach (var seek in Children(data, seekHead))
        {
            var parts = Children(data, seek);
            byte[] id = Body(data, parts.Single(e => e.Id == 0x53AB));
            long position = (long)UInt(data, parts.Single(e => e.Id == 0x53AC));
            var target = level1.Single(e => e.Start - segmentStart == position);
            Assert.Equal(BinaryPrimitives.ReadUInt32BigEndian([.. new byte[4 - id.Length], .. id]), target.Id);
        }

        var info = Children(data, level1.Single(e => e.Id == 0x1549A966));
        ulong scale = UInt(data, info.Single(e => e.Id == 0x2AD7B1));
        double duration = Float(data, info.Single(e => e.Id == 0x4489));

        var tracks = Children(data, level1.Single(e => e.Id == 0x1654AE6B)).Select(e => ReadTrack(data, e)).ToList();
        Assert.Equal(tracks.Count, tracks.Select(t => t.Number).Distinct().Count());

        var blocks = new List<Block>();
        var clusters = level1.Where(e => e.Id == 0x1F43B675).ToList();
        foreach (var cluster in clusters)
        {
            var parts = Children(data, cluster);
            Assert.Equal(0xE7u, parts[0].Id); // The timestamp first.
            long timestamp = (long)UInt(data, parts[0]);
            foreach (var part in parts.Skip(1))
            {
                if (part.Id == 0xA3)
                {
                    blocks.Add(ReadBlock(data, part, timestamp, cluster.Start - segmentStart, null));
                }
                else
                {
                    Assert.Equal(0xA0u, part.Id);
                    var group = Children(data, part);
                    var block = group.Single(e => e.Id == 0xA1);
                    var others = group.Where(e => e.Id != 0xA1).ToDictionary(e => e.Id, e => Body(data, e));
                    blocks.Add(ReadBlock(data, block, timestamp, cluster.Start - segmentStart, others));
                }
            }
        }

        var cues = new List<Cue>();
        if (level1.FirstOrDefault(e => e.Id == 0x1C53BB6B) is { Id: not 0 } cuesElement)
        {
            foreach (var point in Children(data, cuesElement))
            {
                var parts = Children(data, point);
                ulong time = UInt(data, parts.Single(e => e.Id == 0xB3));
                var positions = Children(data, parts.Single(e => e.Id == 0xB7));
                ulong track = UInt(data, positions.Single(e => e.Id == 0xF7));
                ulong clusterAt = UInt(data, positions.Single(e => e.Id == 0xF1));
                ulong? relative = positions.Any(e => e.Id == 0xF0) ? UInt(data, positions.Single(e => e.Id == 0xF0)) : null;
                cues.Add(new Cue(time, track, clusterAt, relative));

                // It points at a cluster, and at a keyframe of its track with its time.
                var cluster = clusters.Single(c => c.Start - segmentStart == (long)clusterAt);
                var target = relative is { } r
                    ? BlockAt(data, cluster, (int)r, (long)clusterAt)
                    : blocks.First(b => b.Cluster == (long)clusterAt && b.Track == track);
                Assert.Equal(track, target.Track);
                Assert.True(target.Key);
                Assert.Equal((long)time, target.Time);
            }
        }

        string Named(uint id) => info.Any(e => e.Id == id) ? Text(data, info.Single(e => e.Id == id)) : "";
        return new File(docType, docTypeVersion, scale, duration, Named(0x4D80), Named(0x5741), [.. level1.Select(e => e.Id)],
            tracks, blocks, cues, [.. clusters.Select(c => (long)(c.Start - segmentStart))]);
    }

    /// <summary>The block that starts <paramref name="relative"/> bytes into the cluster's data (there must be one).</summary>
    private static Block BlockAt(byte[] data, Element cluster, int relative, long clusterPosition)
    {
        var parts = Children(data, cluster);
        long timestamp = (long)UInt(data, parts[0]);
        var element = parts.Single(e => e.Start - cluster.Body == relative);
        if (element.Id == 0xA3)
            return ReadBlock(data, element, timestamp, clusterPosition, null);
        Assert.Equal(0xA0u, element.Id);
        var group = Children(data, element);
        return ReadBlock(data, group.Single(e => e.Id == 0xA1), timestamp, clusterPosition, group.Where(e => e.Id != 0xA1).ToDictionary(e => e.Id, e => Body(data, e)));
    }

    private static Block ReadBlock(byte[] data, Element element, long clusterTime, long clusterPosition, Dictionary<uint, byte[]>? group)
    {
        int at = element.Body;
        int trackLength = Length(data[at]);
        ulong track = (ulong)(data[at] & (0xFF >> trackLength));
        for (int i = 1; i < trackLength; i++)
            track = (track << 8) | data[at + i];
        short relative = BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(at + trackLength));
        byte flags = data[at + trackLength + 2];
        bool key = group is null ? (flags & 0x80) != 0 : !group.ContainsKey(0xFB);
        return new Block(track, clusterTime + relative, key, flags, data[(at + trackLength + 3)..element.End], clusterPosition, group);
    }

    private static Track ReadTrack(byte[] data, Element entry)
    {
        var parts = Children(data, entry).ToDictionary(e => e.Id);
        ulong? Optional(uint id) => parts.TryGetValue(id, out var e) ? UInt(data, e) : null;
        var video = parts.TryGetValue(0xE0, out var v) ? Children(data, v).ToDictionary(e => e.Id) : [];
        var audio = parts.TryGetValue(0xE1, out var a) ? Children(data, a).ToDictionary(e => e.Id) : [];
        var colour = video.TryGetValue(0x55B0, out var c) ? Children(data, c).ToDictionary(e => e.Id, e => Body(data, e)) : [];
        return new Track(
            UInt(data, parts[0xD7]),
            UInt(data, parts[0x73C5]),
            UInt(data, parts[0x83]),
            Text(data, parts[0x86]),
            parts.TryGetValue(0x63A2, out var p) ? Body(data, p) : null,
            Optional(0x56AA),
            Optional(0x56BB),
            Optional(0x23E383),
            parts.TryGetValue(0x22B59C, out var l) ? Text(data, l) : null,
            Optional(0x88) ?? 1,
            video.TryGetValue(0xB0, out var w) ? UInt(data, w) : null,
            video.TryGetValue(0xBA, out var h) ? UInt(data, h) : null,
            video.TryGetValue(0x54B0, out var d) ? UInt(data, d) : null,
            audio.TryGetValue(0xB5, out var f) ? Float(data, f) : null,
            audio.TryGetValue(0x9F, out var ch) ? UInt(data, ch) : null,
            colour);
    }

    /// <summary>The element sizes the file uses, by how many bytes they take (to check 8-byte sizes are written).</summary>
    public static int SizeLengthAt(byte[] data, int elementStart) => Length(data[elementStart + Length(data[elementStart])]);

    private static List<Element> Children(byte[] data, Element parent) => Elements(data, parent.Body, parent.End);

    private static List<Element> Elements(byte[] data, int start, int end)
    {
        var elements = new List<Element>();
        while (start < end)
        {
            int idLength = Length(data[start]);
            Assert.InRange(idLength, 1, 4);
            uint id = 0;
            for (int i = 0; i < idLength; i++)
                id = (id << 8) | data[start + i];
            int sizeAt = start + idLength;
            int sizeLength = Length(data[sizeAt]);
            ulong size = (ulong)(data[sizeAt] & (0xFF >> sizeLength));
            for (int i = 1; i < sizeLength; i++)
                size = (size << 8) | data[sizeAt + i];
            Assert.NotEqual((1UL << (7 * sizeLength)) - 1, size); // Every size is known.
            int body = sizeAt + sizeLength;
            Assert.InRange((long)size, 0, end - body);
            elements.Add(new Element(id, start, body, body + (int)size));
            start = body + (int)size;
        }

        return elements;
    }

    private static int Length(byte first) => first == 0 ? 9 : System.Numerics.BitOperations.LeadingZeroCount((uint)first) - 23;

    private static byte[] Body(byte[] data, Element e) => data[e.Body..e.End];

    private static ulong UInt(byte[] data, Element e) => Body(data, e).Aggregate(0UL, (value, b) => (value << 8) | b);

    private static double Float(byte[] data, Element e) =>
        e.End - e.Body == 4 ? BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(e.Body)) : BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(e.Body));

    private static string Text(byte[] data, Element e) => Encoding.UTF8.GetString(Body(data, e));
}
