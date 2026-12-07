using System.Buffers.Binary;
using System.Text;
using FileDownloadr.Core.Tests.Infrastructure;
using static FileDownloadr.Core.Tests.Streams.Mp4;

namespace FileDownloadr.Core.Tests.Streams.Remux;

/// <summary>Builds realistic fragmented MP4 init and media segments, as CMAF streams use.</summary>
internal static class Fmp4Builder
{
    public sealed record Track(uint Id, string Handler, uint Timescale, byte[] Entry)
    {
        /// <summary>The init segment's edit list: (duration in the movie timescale, media time).</summary>
        public IReadOnlyList<(uint Duration, int MediaTime)> Edits { get; init; } = [];

        public uint TrexDuration { get; init; }

        public uint TrexSize { get; init; }
    }

    public sealed record Sample(byte[] Data, uint Duration, int CompositionOffset = 0, bool Sync = true);

    public sealed record Fragment(uint TrackId, ulong DecodeTime, IReadOnlyList<Sample> Samples);

    public enum Style
    {
        /// <summary>CMAF: offsets from the moof, every sample's values written out.</summary>
        Explicit,

        /// <summary>No default-base-is-moof: a second track fragment's data follows the first's. Sizes and durations
        /// come from the track fragment header (every sample must match the first).</summary>
        ImplicitBaseWithDefaults,

        /// <summary>Sizes and durations from the init segment's trex (every sample must match the track's).</summary>
        TrexDefaults,
    }

    public static byte[] VideoEntry(byte profile = 0x64) =>
        Box("avc1", [new byte[24], U16(1280), U16(720), new byte[50], Box("avcC", [1, profile, 0, 0x28, 0xFF, 0xE1, 0, 0])]);

    public static byte[] AudioEntry(string type = "mp4a") =>
        Box(type, [new byte[16], U16(2), U16(16), new byte[4], U32(48000u << 16), FullBox("esds", [3, 25, 0, 1, 0, 4, 17, 0x40, 0x15])]);

    public static byte[] Init(uint movieTimescale, params Track[] tracks) =>
    [
        .. Ftyp(),
        .. Box("moov", [
            FullBox("mvhd", U32(0), U32(0), U32(movieTimescale), U32(0), U32(0x10000), U16(0x100), new byte[10],
                Writer.IdentityMatrix, new byte[24], U32((uint)tracks.Length + 1)),
            .. tracks.Select(Trak),
            Box("mvex", [.. tracks.Select(t => FullBox("trex", U32(t.Id), U32(1), U32(t.TrexDuration), U32(t.TrexSize), U32(0)))]),
        ]),
    ];

    private static byte[] Trak(Track track) =>
        Box("trak", [
            Box("tkhd", [0, 0, 0, 3], U32(0), U32(0), U32(track.Id), U32(0), U32(0), new byte[8], U16(0), U16(0),
                U16(track.Handler == "soun" ? (ushort)0x100 : (ushort)0), U16(0), Writer.IdentityMatrix,
                U32(track.Handler == "vide" ? 1280u << 16 : 0), U32(track.Handler == "vide" ? 720u << 16 : 0)),
            .. track.Edits.Count == 0 ? Array.Empty<byte[]>() :
            [
                Box("edts", FullBox("elst", [U32((uint)track.Edits.Count), .. track.Edits.SelectMany(e => new[] { U32(e.Duration), I32(e.MediaTime), U16(1), U16(0) })])),
            ],
            Box("mdia",
                FullBox("mdhd", U32(0), U32(0), U32(track.Timescale), U32(0), U16(0x15C7), U16(0)), // "eng"
                FullBox("hdlr", U32(0), Ascii(track.Handler), new byte[12], Ascii("Test track\0")),
                Box("minf",
                    track.Handler == "vide" ? FullBox("vmhd", new byte[8]) : FullBox("smhd", new byte[4]),
                    Box("dinf", FullBox("dref", U32(1), FullBox("url ", []))),
                    Box("stbl",
                        FullBox("stsd", U32(1), track.Entry),
                        FullBox("stts", U32(0)),
                        FullBox("stsc", U32(0)),
                        FullBox("stsz", U32(0), U32(0)),
                        FullBox("stco", U32(0))))),
        ]);

    /// <summary>A media segment with the fragments' samples, each fragment's data together in the mdat in order.</summary>
    public static byte[] Segment(Style style, params Fragment[] fragments)
    {
        int moofSize = Moof(style, fragments, new int[fragments.Length]).Length;
        var offsets = new int[fragments.Length];
        int position = moofSize + 8;
        for (int i = 0; i < fragments.Length; i++)
        {
            // Explicit and trex styles count from the moof; the implicit style's second fragment starts where the
            // first fragment's data ended, so its offset is 0.
            offsets[i] = style == Style.ImplicitBaseWithDefaults && i > 0 ? 0 : position;
            position += fragments[i].Samples.Sum(s => s.Data.Length);
        }

        return [.. Styp(), .. Moof(style, fragments, offsets), .. Box("mdat", [.. fragments.SelectMany(f => f.Samples.Select(s => s.Data))])];
    }

    public static byte[] Segment(params Fragment[] fragments) => Segment(Style.Explicit, fragments);

    private static byte[] Moof(Style style, Fragment[] fragments, int[] offsets) =>
        Box("moof", [FullBox("mfhd", U32(1)), .. fragments.Select((f, i) => Traf(style, f, offsets[i]))]);

    private static byte[] Traf(Style style, Fragment fragment, int dataOffset)
    {
        var samples = fragment.Samples;
        byte[] tfhd = style switch
        {
            Style.Explicit or Style.TrexDefaults => Box("tfhd", [0, 0x02, 0, 0], U32(fragment.TrackId)),
            _ => Box("tfhd", [0, 0, 0, 0x18], U32(fragment.TrackId), U32(samples[0].Duration), U32((uint)samples[0].Data.Length)),
        };
        byte[] trun = style switch
        {
            Style.Explicit => Box("trun", [1, 0, 0x0F, 0x01], U32((uint)samples.Count), I32(dataOffset),
                [.. samples.SelectMany(s => U32(s.Duration).Concat(U32((uint)s.Data.Length)).Concat(U32(s.Sync ? 0x02000000u : 0x01010000u)).Concat(I32(s.CompositionOffset)))]),
            Style.ImplicitBaseWithDefaults => Box("trun", [0, 0, 0x04, 0x01], U32((uint)samples.Count), I32(dataOffset),
                [.. samples.SelectMany(s => U32(s.Sync ? 0x02000000u : 0x01010000u))]),
            _ => Box("trun", [0, 0, 0, 0x01], U32((uint)samples.Count), I32(dataOffset)),
        };
        return Box("traf", tfhd, Box("tfdt", [1, 0, 0, 0], U64(fragment.DecodeTime)), trun);
    }

    /// <summary>Samples with distinct contents.</summary>
    public static List<Sample> Samples(int count, int size, uint duration, int seed, bool everyFrameSync = true) =>
        [.. Enumerable.Range(0, count).Select(i => new Sample(TestData.RandomBytes(size + (everyFrameSync ? 0 : i % 7), seed * 1000 + i), duration, Sync: everyFrameSync || i == 0))];

    public static byte[] U16(ushort value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        return bytes;
    }

    public static byte[] U32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    public static byte[] I32(int value) => U32(unchecked((uint)value));

    public static byte[] U64(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }

    private static class Writer
    {
        public static readonly byte[] IdentityMatrix =
            [0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x40, 0, 0, 0];
    }
}

/// <summary>
/// Reads back an ordinary MP4, independently of the app's own reader: its tracks, and every sample worked out from the
/// sample tables (sizes, chunk offsets, samples per chunk, durations, composition offsets, sync samples).
/// </summary>
internal static class Mp4Inspector
{
    public sealed record Sample(long Offset, int Size, uint Duration, int CompositionOffset, bool Sync, int Description);

    public sealed record Track(
        uint Id, string Handler, uint Timescale, long MediaDuration, long Duration, uint Flags, short AlternateGroup,
        ushort Language, uint Width, List<byte[]> Entries, List<(long Duration, long MediaTime)> Edits, List<Sample> Samples)
    {
        public List<string> EntryTypes => [.. Entries.Select(e => Encoding.ASCII.GetString(e, 4, 4))];
    }

    public sealed record File(List<string> TopLevel, uint MovieTimescale, long MovieDuration, uint NextTrackId, List<Track> Tracks);

    public static File Read(byte[] data)
    {
        var top = Boxes(data, 0, data.Length);
        var moov = top.Single(b => b.Type == "moov");
        var movie = Boxes(data, moov.Body, moov.End);
        var mvhd = movie.Single(b => b.Type == "mvhd");
        Assert.Equal(0, data[mvhd.Body]);
        uint movieTimescale = Be32(data, mvhd.Body + 12);
        long movieDuration = Be32(data, mvhd.Body + 16);
        uint nextTrack = Be32(data, mvhd.End - 4);
        var tracks = movie.Where(b => b.Type == "trak").Select(t => ReadTrack(data, t)).ToList();
        return new File([.. top.Select(b => b.Type)], movieTimescale, movieDuration, nextTrack, tracks);
    }

    private static Track ReadTrack(byte[] data, Box trak)
    {
        var parts = Boxes(data, trak.Body, trak.End);
        var tkhd = parts.Single(b => b.Type == "tkhd");
        Assert.Equal(0, data[tkhd.Body]);
        uint flags = Be32(data, tkhd.Body) & 0xFFFFFF;
        uint id = Be32(data, tkhd.Body + 12);
        long duration = Be32(data, tkhd.Body + 20);
        short group = (short)BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(tkhd.Body + 34));
        uint width = Be32(data, tkhd.Body + 76);

        var edits = new List<(long, long)>();
        if (parts.FirstOrDefault(b => b.Type == "edts") is { Type: not null } edts)
        {
            var elst = Boxes(data, edts.Body, edts.End).Single();
            Assert.Equal(0, data[elst.Body]);
            uint count = Be32(data, elst.Body + 4);
            for (int i = 0; i < count; i++)
                edits.Add((Be32(data, elst.Body + 8 + i * 12), (int)Be32(data, elst.Body + 12 + i * 12)));
        }

        var mdia = Boxes(data, parts.Single(b => b.Type == "mdia").Body, parts.Single(b => b.Type == "mdia").End);
        var mdhd = mdia.Single(b => b.Type == "mdhd");
        uint timescale = Be32(data, mdhd.Body + 12);
        long mediaDuration = Be32(data, mdhd.Body + 16);
        ushort language = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(mdhd.Body + 20));
        var hdlr = mdia.Single(b => b.Type == "hdlr");
        string handler = Encoding.ASCII.GetString(data, hdlr.Body + 8, 4);
        var minf = Inside(data, mdia, "minf");
        var stbl = Inside(data, minf, "stbl");
        var stsd = stbl.Single(b => b.Type == "stsd");
        var entries = Boxes(data, stsd.Body + 8, stsd.End).Select(e => data.AsSpan(e.Start, e.End - e.Start).ToArray()).ToList();

        var sizes = Table(data, stbl, "stsz", b =>
        {
            uint same = Be32(data, b.Body + 4);
            uint count = Be32(data, b.Body + 8);
            return Enumerable.Range(0, (int)count).Select(i => (long)(same != 0 ? same : Be32(data, b.Body + 12 + i * 4))).ToList();
        });
        var durations = Expand(data, stbl.Single(b => b.Type == "stts"));
        var offsets = stbl.Any(b => b.Type == "ctts") ? Expand(data, stbl.Single(b => b.Type == "ctts")) : sizes.Select(_ => 0L).ToList();
        HashSet<long>? sync = stbl.Any(b => b.Type == "stss")
            ? [.. Enumerable.Range(0, (int)Be32(data, stbl.Single(b => b.Type == "stss").Body + 4)).Select(i => (long)Be32(data, stbl.Single(b => b.Type == "stss").Body + 8 + i * 4))]
            : null;
        var chunkOffsets = stbl.Any(b => b.Type == "co64")
            ? Table(data, stbl, "co64", b => Enumerable.Range(0, (int)Be32(data, b.Body + 4)).Select(i => (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(b.Body + 8 + i * 8))).ToList())
            : Table(data, stbl, "stco", b => Enumerable.Range(0, (int)Be32(data, b.Body + 4)).Select(i => (long)Be32(data, b.Body + 8 + i * 4)).ToList());
        var stsc = stbl.Single(b => b.Type == "stsc");
        var perChunk = Enumerable.Range(0, (int)Be32(data, stsc.Body + 4))
            .Select(i => (First: (int)Be32(data, stsc.Body + 8 + i * 12), Count: (int)Be32(data, stsc.Body + 12 + i * 12), Description: (int)Be32(data, stsc.Body + 16 + i * 12)))
            .ToList();

        Assert.Equal(sizes.Count, durations.Count);
        Assert.Equal(sizes.Count, offsets.Count);
        var samples = new List<Sample>();
        int sample = 0;
        for (int chunk = 0; chunk < chunkOffsets.Count; chunk++)
        {
            var rule = perChunk.Last(r => r.First <= chunk + 1);
            long position = chunkOffsets[chunk];
            for (int i = 0; i < rule.Count; i++, sample++)
            {
                samples.Add(new Sample(position, (int)sizes[sample], (uint)durations[sample], (int)offsets[sample],
                    sync is null || sync.Contains(sample + 1), rule.Description));
                position += sizes[sample];
            }
        }

        Assert.Equal(sizes.Count, samples.Count);
        return new Track(id, handler, timescale, mediaDuration, duration, flags, group, language, width, entries, edits, samples);
    }

    private static List<long> Expand(byte[] data, Box box)
    {
        var values = new List<long>();
        uint count = Be32(data, box.Body + 4);
        for (int i = 0; i < count; i++)
        {
            uint repeat = Be32(data, box.Body + 8 + i * 8);
            long value = data[box.Body] == 1 ? (int)Be32(data, box.Body + 12 + i * 8) : Be32(data, box.Body + 12 + i * 8);
            values.AddRange(Enumerable.Repeat(value, (int)repeat));
        }

        return values;
    }

    private static List<long> Table(byte[] data, List<Box> stbl, string type, Func<Box, List<long>> read) => read(stbl.Single(b => b.Type == type));

    private static List<Box> Inside(byte[] data, List<Box> boxes, string type)
    {
        var box = boxes.Single(b => b.Type == type);
        return Boxes(data, box.Body, box.End);
    }

    private readonly record struct Box(string Type, int Start, int Body, int End);

    private static List<Box> Boxes(byte[] data, int start, int end)
    {
        var boxes = new List<Box>();
        while (start < end)
        {
            long size = Be32(data, start);
            int header = 8;
            if (size == 1)
            {
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(start + 8));
                header = 16;
            }

            Assert.InRange(size, header, end - start);
            boxes.Add(new Box(Encoding.ASCII.GetString(data, start + 4, 4), start, start + header, start + (int)size));
            start += (int)size;
        }

        return boxes;
    }

    private static uint Be32(byte[] data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
}
