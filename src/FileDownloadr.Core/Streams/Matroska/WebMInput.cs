using FileDownloadr.Core.Streams.Mp4;

namespace FileDownloadr.Core.Streams.Matroska;

/// <summary>
/// Reads one downloaded track's WebM segments, in order, into tracks to write. Tracks are matched across init segments
/// by kind and position, as with fragmented MP4. Where the timeline starts again (a discontinuity, or timestamps going
/// back), the segment carries on from where the one before ended. Block data stays in the segment files.
/// </summary>
internal sealed class WebMInput
{
    /// <summary>Timestamps going back further than this (nanoseconds) mean the timeline has started again.</summary>
    private const long Restart = 1_000_000_000;

    private readonly Dictionary<(ulong Type, int Ordinal), Builder> _builders = [];
    private readonly List<Builder> _order = [];
    private long _offset;
    private long? _end;

    private sealed class Builder(WebMTrackEntry first)
    {
        public WebMTrackEntry First { get; } = first;

        public List<MatroskaBlock> Blocks { get; } = [];

        public long LastTime { get; set; }

        /// <summary>The latest gap between blocks: the duration taken for a block that doesn't give one.</summary>
        public long LastDelta { get; set; }
    }

    /// <summary>Reads a media segment (or a whole file), with the init segment it needs, if any.</summary>
    /// <param name="source">Which file the segment is (an index into the writer's list of files).</param>
    public void Add(WebMHeader? init, ReadOnlySpan<byte> data, int source, bool discontinuity)
    {
        var (own, blocks) = WebMReader.Read(data, init?.TimestampScale ?? 1_000_000);
        var header = own ?? init ?? throw new StreamFormatException("a WebM segment has no track descriptions");
        var tracks = Map(header);
        var kept = new List<(WebMBlock Block, Builder Builder, WebMTrackEntry Entry)>();
        foreach (var block in blocks)
        {
            if (!tracks.TryGetValue(block.Track, out var track))
                throw new StreamFormatException("a WebM block belongs to a track that isn't described");
            if (track.Builder is { } builder)
                kept.Add((block, builder, track.Entry));
        }

        if (kept.Count == 0)
            return;
        long first = kept.Min(k => k.Block.Time);
        if (_end is { } end && (discontinuity || first + _offset < end - Restart))
            _offset = end - first;

        foreach (var (block, builder, entry) in kept)
        {
            long time = block.Time + _offset;
            long known = block.Duration ?? (entry.DefaultDuration is { } frame ? frame * block.Frames : 0);
            if (builder.Blocks.Count > 0 && time > builder.LastTime)
                builder.LastDelta = time - builder.LastTime;
            builder.LastTime = time;
            builder.Blocks.Add(new MatroskaBlock(source, block.Offset, block.Size, time, time, known, block.Key, block.Flags)
            {
                BlockDuration = block.Duration,
                GroupExtras = block.GroupExtras,
            });
            _end = Math.Max(_end ?? long.MinValue, time + (known > 0 ? known : builder.LastDelta));
        }
    }

    /// <summary>The tracks read, each with when its first block plays on the stream's own timeline (nanoseconds).</summary>
    public List<(MatroskaTrack Track, long Start)> Finish()
    {
        var finished = new List<(MatroskaTrack, long)>();
        foreach (var builder in _order.Where(b => b.Blocks.Count > 0))
        {
            var entry = builder.First;
            var track = new MatroskaTrack
            {
                IsVideo = entry.Type == 1,
                Family = MatroskaCodecs.FamilyOf(entry.CodecId),
                Entry = entry.Entry,
                MatroskaOnly = entry.Encodings is not null, // WebM allows no compression.
            };

            // Blocks without a duration last until the next one (the last as long as the gap before it), for the file's length.
            var blocks = builder.Blocks;
            for (int i = 0; i < blocks.Count; i++)
            {
                if (blocks[i].Duration > 0)
                    continue;
                long gap = i + 1 < blocks.Count ? blocks[i + 1].Time - blocks[i].Time : builder.LastDelta;
                blocks[i] = blocks[i] with { Duration = Math.Max(0, gap) };
            }

            track.Blocks.AddRange(blocks);
            finished.Add((track, blocks[0].Time));
        }

        return finished;
    }

    /// <summary>The init's tracks by number: audio and video with the builder they feed, others with none.</summary>
    private Dictionary<ulong, (WebMTrackEntry Entry, Builder? Builder)> Map(WebMHeader header)
    {
        var map = new Dictionary<ulong, (WebMTrackEntry, Builder?)>();
        var ordinals = new Dictionary<ulong, int>();
        foreach (var entry in header.Tracks)
        {
            if (entry.Type is not (1 or 2))
            {
                map[entry.Number] = (entry, null); // Subtitles and the rest are saved separately.
                continue;
            }

            int ordinal = ordinals.GetValueOrDefault(entry.Type);
            ordinals[entry.Type] = ordinal + 1;
            if (!_builders.TryGetValue((entry.Type, ordinal), out var builder))
            {
                builder = new Builder(entry);
                _builders[(entry.Type, ordinal)] = builder;
                _order.Add(builder);
            }
            else
            {
                EnsureSameCodec(builder.First, entry);
            }

            map[entry.Number] = (entry, builder);
        }

        return map;
    }

    /// <summary>
    /// A track can't change codec part-way through, nor its configuration unless the codec carries it with the frames
    /// (a Matroska track has one description).
    /// </summary>
    private static void EnsureSameCodec(WebMTrackEntry first, WebMTrackEntry next)
    {
        bool sameEncodings = (first.Encodings ?? []).AsSpan().SequenceEqual(next.Encodings ?? []);
        bool samePrivate = (first.CodecPrivate ?? []).AsSpan().SequenceEqual(next.CodecPrivate ?? []);
        string family = MatroskaCodecs.FamilyOf(first.CodecId);
        if (first.CodecId != next.CodecId || !sameEncodings || (!samePrivate && family is not ("vp8" or "vp9" or "av1")))
            throw new StreamFormatException("its codec settings change part-way through, which one WebM or MKV track can't hold");
    }
}
