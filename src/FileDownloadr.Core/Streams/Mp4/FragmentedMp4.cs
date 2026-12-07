using System.Text;

namespace FileDownloadr.Core.Streams.Mp4;

/// <summary>An edit list entry: <paramref name="Duration"/> in the movie's timescale, <paramref name="MediaTime"/> in the
/// track's (-1 for an empty edit, a pause before the track starts).</summary>
internal readonly record struct Mp4Edit(long Duration, long MediaTime);

/// <summary>A track as an init segment describes it.</summary>
internal sealed record Mp4SourceTrack
{
    public required uint TrackId { get; init; }

    /// <summary>"vide", "soun", "subt", "text"...</summary>
    public required string Handler { get; init; }

    public required uint Timescale { get; init; }

    public ushort Language { get; init; } = Mp4Writer.UndeterminedLanguage;

    public string HandlerName { get; init; } = "";

    public byte[] Matrix { get; init; } = Mp4Writer.IdentityMatrix;

    /// <summary>16.16 fixed point, as in tkhd.</summary>
    public uint Width { get; init; }

    public uint Height { get; init; }

    /// <summary>The sample entries (codec and its configuration), each a whole box.</summary>
    public required IReadOnlyList<byte[]> SampleEntries { get; init; }

    /// <summary>The edit list, durations in <see cref="MovieTimescale"/>.</summary>
    public IReadOnlyList<Mp4Edit> Edits { get; init; } = [];

    public uint MovieTimescale { get; init; }

    public uint DefaultDescriptionIndex { get; init; } = 1;

    public uint DefaultDuration { get; init; }

    public uint DefaultSize { get; init; }

    public uint DefaultFlags { get; init; }
}

/// <summary>One sample (a video frame or a block of audio), and where its data is.</summary>
/// <param name="Source">Which file it is in (an index into the writer's list of files).</param>
/// <param name="DescriptionIndex">Which sample entry describes it, from 1.</param>
internal readonly record struct Mp4Sample(int Source, long Offset, int Size, uint Duration, int CompositionOffset, bool IsSync, int DescriptionIndex);

/// <summary>The samples of one track in one fragment.</summary>
internal sealed record Mp4Run(uint TrackId, ulong? BaseDecodeTime, List<Mp4Sample> Samples);

/// <summary>Reads fragmented MP4: init segments (the tracks) and media segments (their samples).</summary>
internal static class FragmentedMp4
{
    private const uint NonSyncSample = 0x00010000;

    public static (uint MovieTimescale, List<Mp4SourceTrack> Tracks) ReadInit(ReadOnlySpan<byte> data)
    {
        var moov = Mp4Read.Require(Mp4Read.Children(data, 0, data.Length), "moov", "the init segment");
        var movie = Mp4Read.Children(data, moov);
        var mvhd = Mp4Read.Require(movie, "mvhd", "the init segment");
        uint movieTimescale = Mp4Read.U32(data, mvhd.Body + (data[mvhd.Body] == 1 ? 20 : 12));

        var defaults = new Dictionary<uint, (uint Index, uint Duration, uint Size, uint Flags)>();
        if (Mp4Read.Find(movie, "mvex") is { } mvex)
        {
            foreach (var trex in Mp4Read.Children(data, mvex).Where(box => box.Type == "trex"))
            {
                int b = trex.Body;
                defaults[Mp4Read.U32(data, b + 4)] =
                    (Mp4Read.U32(data, b + 8), Mp4Read.U32(data, b + 12), Mp4Read.U32(data, b + 16), Mp4Read.U32(data, b + 20));
            }
        }

        var tracks = new List<Mp4SourceTrack>();
        foreach (var trak in movie.Where(box => box.Type == "trak"))
        {
            var track = ReadTrack(data, trak, movieTimescale);
            if (defaults.TryGetValue(track.TrackId, out var d))
                track = track with { DefaultDescriptionIndex = d.Index, DefaultDuration = d.Duration, DefaultSize = d.Size, DefaultFlags = d.Flags };
            tracks.Add(track);
        }

        return (movieTimescale, tracks);
    }

    private static Mp4SourceTrack ReadTrack(ReadOnlySpan<byte> data, Mp4Box trak, uint movieTimescale)
    {
        var parts = Mp4Read.Children(data, trak);
        var tkhd = Mp4Read.Require(parts, "tkhd", "a track");
        bool v1 = data[tkhd.Body] == 1;
        int b = tkhd.Body;
        uint trackId = Mp4Read.U32(data, b + (v1 ? 20 : 12));
        int matrixAt = b + (v1 ? 52 : 40);
        byte[] matrix = data.Slice(matrixAt, 36).ToArray();
        uint width = Mp4Read.U32(data, matrixAt + 36);
        uint height = Mp4Read.U32(data, matrixAt + 40);

        var mdia = Mp4Read.Children(data, Mp4Read.Require(parts, "mdia", "a track"));
        var mdhd = Mp4Read.Require(mdia, "mdhd", "a track");
        bool mdhdV1 = data[mdhd.Body] == 1;
        uint timescale = Mp4Read.U32(data, mdhd.Body + (mdhdV1 ? 20 : 12));
        ushort language = Mp4Read.U16(data, mdhd.Body + (mdhdV1 ? 32 : 20));

        var hdlr = Mp4Read.Require(mdia, "hdlr", "a track");
        string handler = Encoding.ASCII.GetString(data.Slice(hdlr.Body + 8, 4));
        var nameBytes = data[(hdlr.Body + 24)..hdlr.End];
        int nul = nameBytes.IndexOf((byte)0);
        string name = Encoding.UTF8.GetString(nul < 0 ? nameBytes : nameBytes[..nul]);

        var minf = Mp4Read.Children(data, Mp4Read.Require(mdia, "minf", "a track"));
        var stbl = Mp4Read.Children(data, Mp4Read.Require(minf, "stbl", "a track"));
        var stsd = Mp4Read.Require(stbl, "stsd", "a track");
        var entries = new List<byte[]>();
        foreach (var entry in Mp4Read.Children(data, stsd.Body + 8, stsd.End))
            entries.Add(data.Slice(entry.Start, entry.Size).ToArray());
        if (entries.Count == 0)
            throw new StreamFormatException("a track has no codec description");

        var edits = new List<Mp4Edit>();
        if (Mp4Read.Find(parts, "edts") is { } edts && Mp4Read.Find(Mp4Read.Children(data, edts), "elst") is { } elst)
        {
            bool elstV1 = data[elst.Body] == 1;
            uint count = Mp4Read.U32(data, elst.Body + 4);
            int at = elst.Body + 8;
            for (uint i = 0; i < count; i++)
            {
                edits.Add(elstV1
                    ? new Mp4Edit((long)Mp4Read.U64(data, at), Mp4Read.I64(data, at + 8))
                    : new Mp4Edit(Mp4Read.U32(data, at), Mp4Read.I32(data, at + 4)));
                at += elstV1 ? 20 : 12;
            }
        }

        if (timescale == 0)
            throw new StreamFormatException("a track has no timescale");

        return new Mp4SourceTrack
        {
            TrackId = trackId,
            Handler = handler,
            Timescale = timescale,
            Language = language,
            HandlerName = name,
            Matrix = matrix,
            Width = width,
            Height = height,
            SampleEntries = entries,
            Edits = edits,
            MovieTimescale = movieTimescale,
        };
    }

    /// <summary>The samples in a media segment, with their positions in it.</summary>
    public static List<Mp4Run> ReadFragments(ReadOnlySpan<byte> data, int source, IReadOnlyDictionary<uint, Mp4SourceTrack> tracks)
    {
        var runs = new List<Mp4Run>();
        foreach (var moof in Mp4Read.Children(data, 0, data.Length).Where(box => box.Type == "moof"))
        {
            long previousTrafEnd = moof.Start;
            bool firstTraf = true;
            foreach (var traf in Mp4Read.Children(data, moof).Where(box => box.Type == "traf"))
            {
                var parts = Mp4Read.Children(data, traf);
                var tfhd = Mp4Read.Require(parts, "tfhd", "a fragment");
                uint flags = Mp4Read.U24(data, tfhd.Body + 1);
                uint trackId = Mp4Read.U32(data, tfhd.Body + 4);
                tracks.TryGetValue(trackId, out var track);
                int at = tfhd.Body + 8;
                long? baseOffset = null;
                if ((flags & 0x1) != 0)
                {
                    // An absolute offset; taken as being within this segment's file.
                    baseOffset = (long)Mp4Read.U64(data, at);
                    at += 8;
                }

                uint descriptionIndex = track?.DefaultDescriptionIndex ?? 1;
                uint defaultDuration = track?.DefaultDuration ?? 0, defaultSize = track?.DefaultSize ?? 0, defaultFlags = track?.DefaultFlags ?? 0;
                if ((flags & 0x2) != 0) { descriptionIndex = Mp4Read.U32(data, at); at += 4; }
                if ((flags & 0x8) != 0) { defaultDuration = Mp4Read.U32(data, at); at += 4; }
                if ((flags & 0x10) != 0) { defaultSize = Mp4Read.U32(data, at); at += 4; }
                if ((flags & 0x20) != 0) defaultFlags = Mp4Read.U32(data, at);

                long position = baseOffset ?? ((flags & 0x20000) != 0 || firstTraf ? moof.Start : previousTrafEnd);
                long trafBase = position;
                ulong? baseDecodeTime = Mp4Read.Find(parts, "tfdt") is { } tfdt
                    ? data[tfdt.Body] == 1 ? Mp4Read.U64(data, tfdt.Body + 4) : Mp4Read.U32(data, tfdt.Body + 4)
                    : null;

                var samples = new List<Mp4Sample>();
                foreach (var trun in parts.Where(box => box.Type == "trun"))
                {
                    bool signedOffsets = data[trun.Body] != 0;
                    uint runFlags = Mp4Read.U24(data, trun.Body + 1);
                    uint count = Mp4Read.U32(data, trun.Body + 4);
                    int p = trun.Body + 8;
                    if ((runFlags & 0x1) != 0) { position = trafBase + Mp4Read.I32(data, p); p += 4; }
                    uint? firstFlags = null;
                    if ((runFlags & 0x4) != 0) { firstFlags = Mp4Read.U32(data, p); p += 4; }

                    for (uint i = 0; i < count; i++)
                    {
                        uint duration = defaultDuration, size = defaultSize, sampleFlags = i == 0 && firstFlags is { } first ? first : defaultFlags;
                        int compositionOffset = 0;
                        if ((runFlags & 0x100) != 0) { duration = Mp4Read.U32(data, p); p += 4; }
                        if ((runFlags & 0x200) != 0) { size = Mp4Read.U32(data, p); p += 4; }
                        if ((runFlags & 0x400) != 0) { sampleFlags = Mp4Read.U32(data, p); p += 4; }
                        if ((runFlags & 0x800) != 0)
                        {
                            compositionOffset = signedOffsets ? Mp4Read.I32(data, p) : (int)Math.Min(Mp4Read.U32(data, p), int.MaxValue);
                            p += 4;
                        }

                        if (position < 0 || size > int.MaxValue || position + size > data.Length)
                            throw new StreamFormatException("a segment's media is cut short");
                        samples.Add(new Mp4Sample(source, position, (int)size, duration, compositionOffset,
                            (sampleFlags & NonSyncSample) == 0, (int)descriptionIndex));
                        position += size;
                    }
                }

                previousTrafEnd = position;
                firstTraf = false;
                if (track is not null && samples.Count > 0)
                    runs.Add(new Mp4Run(trackId, baseDecodeTime, samples));
            }
        }

        return runs;
    }
}
