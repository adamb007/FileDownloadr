using System.Buffers.Binary;
using FileDownloadr.Core.Streams.Mp4;
using Microsoft.Win32.SafeHandles;

namespace FileDownloadr.Core.Streams.Matroska;

/// <summary>A track to write: its description and its blocks in decode order.</summary>
internal sealed class MatroskaTrack
{
    public required bool IsVideo { get; init; }

    /// <summary>The codec, for choosing between WebM and MKV (see <see cref="MatroskaCodec.Family"/>).</summary>
    public required string Family { get; init; }

    /// <summary>The TrackEntry's elements apart from TrackNumber and TrackUID, which the writer adds.</summary>
    public required byte[] Entry { get; init; }

    /// <summary>Its description is only valid in Matroska, not WebM (such as compressed blocks).</summary>
    public bool MatroskaOnly { get; init; }

    /// <summary>Nanoseconds added to every block's <see cref="MatroskaBlock.Time"/> and <see cref="MatroskaBlock.Order"/>.</summary>
    public long Delay { get; set; }

    public List<MatroskaBlock> Blocks { get; } = [];
}

/// <summary>
/// One block: a frame (or several, laced) whose bytes are copied from <paramref name="Source"/> unchanged.
/// </summary>
/// <param name="Offset">Where the block's data starts in its file: after the source block's header, so lacing included.</param>
/// <param name="Time">When it is presented, in nanoseconds (including any codec delay).</param>
/// <param name="Order">When it is decoded, in nanoseconds: blocks are written in this order.</param>
/// <param name="Duration">How long it lasts in nanoseconds, 0 if unknown (used for the file's duration).</param>
/// <param name="Flags">The source block's lacing, invisible and discardable flags (the keyframe flag is <paramref name="Key"/>).</param>
internal readonly record struct MatroskaBlock(int Source, long Offset, int Size, long Time, long Order, long Duration, bool Key, byte Flags)
{
    /// <summary>A duration to write with the block (nanoseconds), as the source gave one.</summary>
    public long? BlockDuration { get; init; }

    /// <summary>Other elements of the source's BlockGroup (such as DiscardPadding or BlockAdditions), copied as they are.</summary>
    public byte[]? GroupExtras { get; init; }
}

/// <summary>
/// Writes a Matroska or WebM file: the EBML header, then one Segment of known size holding a SeekHead, Info, Tracks and
/// Cues (so it seeks straight away), then the Clusters. Every block's data is copied byte for byte from the file it
/// came from: nothing is re-encoded (CLAUDE.md, rule 2). Timestamps are in milliseconds.
/// </summary>
internal static class MatroskaWriter
{
    public const string AppName = "FileDownloadr";

    private const long TimestampScale = 1_000_000; // Nanoseconds per tick: milliseconds.
    private const long ClusterTimeLimit = 5_000; // Ticks.
    private const long ClusterSizeLimit = 5 * 1024 * 1024;
    private const int CopyBufferSize = 1024 * 1024;
    private const int MaxOpenFiles = 16;

    /// <summary>A block's place in the file: which track, which of its blocks, its timestamp in ticks.</summary>
    private readonly record struct Placed(int Track, int Index, long Tick);

    private sealed class Cluster(int first, long timestamp)
    {
        public int First { get; } = first;

        public int Count { get; set; }

        public long Timestamp { get; set; } = timestamp;

        public long MaxTick { get; set; } = timestamp;

        /// <summary>The size of its blocks' elements, without the Timestamp element.</summary>
        public long BlocksSize { get; set; }

        public long Position { get; set; }
    }

    private sealed record Cue(long Time, int Track, Cluster Cluster, long RelativePosition);

    /// <param name="webm">Write a WebM file (DocType "webm"); otherwise Matroska ("matroska").</param>
    /// <param name="alwaysLarge">Write every element size in 8 bytes (for tests).</param>
    public static async Task WriteAsync(
        string path,
        bool webm,
        IReadOnlyList<MatroskaTrack> tracks,
        IReadOnlyList<string> sources,
        IProgress<double>? progress,
        CancellationToken ct,
        bool alwaysLarge = false)
    {
        // Nothing may come before the start of the file: anything earlier (an encoder's priming) moves everything later.
        long earliest = tracks.SelectMany(t => t.Blocks.Select(b => b.Time + t.Delay)).DefaultIfEmpty(0).Min();
        long shift = Math.Max(0, -earliest);

        var placed = Interleave(tracks, shift);
        int cueTrack = Math.Max(0, tracks.ToList().FindIndex(t => t.IsVideo));
        bool cueOnKeyframes = tracks.Count > 0 && tracks[cueTrack].IsVideo;
        var clusters = Clusters(tracks, placed, cueTrack, cueOnKeyframes, alwaysLarge);

        byte[] header = EbmlHeader(webm, alwaysLarge);
        byte[] info = Info(tracks, shift, alwaysLarge);
        byte[] trackList = Tracks(tracks, alwaysLarge);

        // Cues and the SeekHead hold positions in 8 bytes each, so their sizes are known before the positions are.
        var cues = Cues(tracks, placed, clusters, cueTrack, cueOnKeyframes, alwaysLarge);
        long seekHeadSize = SeekHead(0, 0, cues.Count > 0 ? 0 : null, alwaysLarge).Length;
        long cuesSize = CuesElement(cues, alwaysLarge).Length;
        long infoAt = seekHeadSize, tracksAt = infoAt + info.Length, cuesAt = tracksAt + trackList.Length;
        long position = cuesAt + (cues.Count > 0 ? cuesSize : 0);
        foreach (var cluster in clusters)
        {
            cluster.Position = position;
            position += Ebml.ElementSize(EbmlId.Cluster, ClusterBodySize(cluster, alwaysLarge), alwaysLarge);
        }

        long segmentSize = position;
        byte[] seekHead = SeekHead(infoAt, tracksAt, cues.Count > 0 ? cuesAt : null, alwaysLarge);
        byte[] cuesElement = cues.Count > 0 ? CuesElement(cues, alwaysLarge) : [];

        var output = new Output(path, sources);
        await using (output.ConfigureAwait(false))
        {
            output.Write(header);
            output.Write(SegmentHeader(segmentSize));
            foreach (byte[] part in new[] { seekHead, info, trackList, cuesElement })
                await output.WriteAsync(part, ct).ConfigureAwait(false);

            long total = tracks.Sum(t => t.Blocks.Sum(b => (long)b.Size)), copied = 0;
            var previousTick = new long?[tracks.Count];
            foreach (var cluster in clusters)
            {
                var w = new EbmlWriter(alwaysLarge);
                w.UInt(EbmlId.Timestamp, (ulong)cluster.Timestamp);
                byte[] timestamp = w.ToArray();
                byte[] clusterHeader = new byte[12];
                int headerLength = Ebml.WriteId(clusterHeader, EbmlId.Cluster);
                long body = ClusterBodySize(cluster, alwaysLarge);
                headerLength += Ebml.WriteSize(clusterHeader.AsSpan(headerLength), body, Ebml.SizeLength(body, alwaysLarge));
                await output.WriteAsync(clusterHeader.AsMemory(0, headerLength), ct).ConfigureAwait(false);
                await output.WriteAsync(timestamp, ct).ConfigureAwait(false);

                for (int i = cluster.First; i < cluster.First + cluster.Count; i++)
                {
                    var (trackIndex, blockIndex, tick) = placed[i];
                    var block = tracks[trackIndex].Blocks[blockIndex];
                    await WriteBlockAsync(output, block, trackIndex + 1, tick, cluster.Timestamp, previousTick[trackIndex], alwaysLarge, ct).ConfigureAwait(false);
                    previousTick[trackIndex] = tick;
                    copied += block.Size;
                }

                progress?.Report(total == 0 ? 1 : (double)copied / total);
            }

            await output.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>A track's blocks in decode order, the tracks' blocks interleaved by decode time.</summary>
    private static List<Placed> Interleave(IReadOnlyList<MatroskaTrack> tracks, long shift)
    {
        var placed = new List<Placed>(tracks.Sum(t => t.Blocks.Count));
        var queue = new PriorityQueue<(int Track, int Index), (long Order, int Track)>();
        for (int t = 0; t < tracks.Count; t++)
        {
            if (tracks[t].Blocks.Count > 0)
                queue.Enqueue((t, 0), (tracks[t].Blocks[0].Order + tracks[t].Delay, t));
        }

        while (queue.TryDequeue(out var next, out _))
        {
            var blocks = tracks[next.Track].Blocks;
            placed.Add(new Placed(next.Track, next.Index, Ticks(blocks[next.Index].Time + tracks[next.Track].Delay + shift)));
            if (next.Index + 1 < blocks.Count)
                queue.Enqueue((next.Track, next.Index + 1), (blocks[next.Index + 1].Order + tracks[next.Track].Delay, next.Track));
        }

        return placed;
    }

    private static long Ticks(long nanoseconds) => (nanoseconds + TimestampScale / 2) / TimestampScale;

    /// <summary>
    /// Groups the blocks into clusters: a new one at each keyframe of the first video track (so every cluster can be
    /// seeked to), and whenever one would last over five seconds, pass 5 MB, or hold a block too far from its
    /// timestamp to write (blocks hold 16-bit times relative to their cluster's).
    /// </summary>
    private static List<Cluster> Clusters(IReadOnlyList<MatroskaTrack> tracks, List<Placed> placed, int cueTrack, bool cueOnKeyframes, bool large)
    {
        var clusters = new List<Cluster>();
        Cluster? current = null;
        for (int i = 0; i < placed.Count; i++)
        {
            var (track, index, tick) = placed[i];
            var block = tracks[track].Blocks[index];
            long size = BlockElementSize(block, large);
            bool split = current is null
                || (cueOnKeyframes && track == cueTrack && block.Key)
                || current.BlocksSize + size > ClusterSizeLimit
                || Math.Max(current.MaxTick, tick) - Math.Min(current.Timestamp, tick) > short.MaxValue
                || tick - current.Timestamp >= ClusterTimeLimit;
            if (split)
            {
                current = new Cluster(i, tick);
                clusters.Add(current);
            }

            current!.Count++;
            current.BlocksSize += size;
            current.Timestamp = Math.Min(current.Timestamp, tick);
            current.MaxTick = Math.Max(current.MaxTick, tick);
        }

        return clusters;
    }

    private static long ClusterBodySize(Cluster cluster, bool large) =>
        Ebml.ElementSize(EbmlId.Timestamp, Ebml.UIntLength((ulong)cluster.Timestamp), large) + cluster.BlocksSize;

    /// <summary>The block's header inside a SimpleBlock or Block: track number, relative timestamp, flags.</summary>
    private const int BlockHeaderSize = 4;

    private static bool NeedsGroup(MatroskaBlock block) => block.BlockDuration is not null || block.GroupExtras is not null;

    private static long BlockElementSize(MatroskaBlock block, bool large)
    {
        long blockSize = BlockHeaderSize + block.Size;
        if (!NeedsGroup(block))
            return Ebml.ElementSize(EbmlId.SimpleBlock, blockSize, large);
        return Ebml.ElementSize(EbmlId.BlockGroup, GroupBodySize(block, blockSize, large), large);
    }

    private static long GroupBodySize(MatroskaBlock block, long blockSize, bool large)
    {
        long size = Ebml.ElementSize(EbmlId.Block, blockSize, large);
        if (block.BlockDuration is { } duration)
            size += Ebml.ElementSize(EbmlId.BlockDuration, Ebml.UIntLength((ulong)Ticks(duration)), large);
        if (!block.Key)
            size += Ebml.ElementSize(EbmlId.ReferenceBlock, 8, large); // Written in 8 bytes: its value is only known when writing.
        return size + (block.GroupExtras?.Length ?? 0);
    }

    private static async Task WriteBlockAsync(
        Output output, MatroskaBlock block, int trackNumber, long tick, long clusterTimestamp, long? previousTick, bool large, CancellationToken ct)
    {
        if (trackNumber > 126)
            throw new StreamFormatException("it has too many tracks");
        long blockSize = BlockHeaderSize + block.Size;
        var header = new byte[48];
        int at = 0;
        bool group = NeedsGroup(block);
        if (group)
        {
            long groupBody = GroupBodySize(block, blockSize, large);
            at += Ebml.WriteId(header.AsSpan(at), EbmlId.BlockGroup);
            at += Ebml.WriteSize(header.AsSpan(at), groupBody, Ebml.SizeLength(groupBody, large));
            at += Ebml.WriteId(header.AsSpan(at), EbmlId.Block);
        }
        else
        {
            at += Ebml.WriteId(header.AsSpan(at), EbmlId.SimpleBlock);
        }

        at += Ebml.WriteSize(header.AsSpan(at), blockSize, Ebml.SizeLength(blockSize, large));
        header[at++] = (byte)(0x80 | trackNumber);
        BinaryPrimitives.WriteInt16BigEndian(header.AsSpan(at), checked((short)(tick - clusterTimestamp)));
        at += 2;
        // A Block (in a group) has no keyframe or discardable flag: a ReferenceBlock says it isn't a keyframe.
        header[at++] = group ? (byte)(block.Flags & 0x0E) : (byte)((block.Key ? 0x80 : 0) | (block.Flags & 0x0F));
        await output.WriteAsync(header.AsMemory(0, at), ct).ConfigureAwait(false);
        await output.CopyAsync(block.Source, block.Offset, block.Size, ct).ConfigureAwait(false);

        if (group)
        {
            var w = new EbmlWriter(large);
            if (block.BlockDuration is { } duration)
                w.UInt(EbmlId.BlockDuration, (ulong)Ticks(duration));
            if (!block.Key)
            {
                Span<byte> reference = stackalloc byte[8];
                BinaryPrimitives.WriteInt64BigEndian(reference, (previousTick ?? tick + 1) - tick);
                w.Binary(EbmlId.ReferenceBlock, reference);
            }

            if (block.GroupExtras is { } extras)
                w.Raw(extras);
            await output.WriteAsync(w.ToArray(), ct).ConfigureAwait(false);
        }
    }

    /// <summary>The Segment's ID and size, always in 8 bytes.</summary>
    private static byte[] SegmentHeader(long size)
    {
        var header = new byte[12];
        int length = Ebml.WriteId(header, EbmlId.Segment);
        length += Ebml.WriteSize(header.AsSpan(length), size, 8);
        return header[..length];
    }

    private static byte[] EbmlHeader(bool webm, bool large)
    {
        var w = new EbmlWriter(large);
        w.Master(EbmlId.EbmlHeader, () =>
        {
            w.UInt(EbmlId.EbmlVersion, 1);
            w.UInt(EbmlId.EbmlReadVersion, 1);
            w.UInt(EbmlId.EbmlMaxIdLength, 4);
            w.UInt(EbmlId.EbmlMaxSizeLength, 8);
            w.String(EbmlId.DocType, webm ? "webm" : "matroska");
            w.UInt(EbmlId.DocTypeVersion, 4); // CodecDelay and SeekPreRoll are version 4.
            w.UInt(EbmlId.DocTypeReadVersion, 2);
        });
        return w.ToArray();
    }

    private static byte[] Info(IReadOnlyList<MatroskaTrack> tracks, long shift, bool large)
    {
        long end = tracks.SelectMany(t => t.Blocks.Select(b => b.Time + t.Delay + shift + b.Duration)).DefaultIfEmpty(0).Max();
        var w = new EbmlWriter(large);
        w.Master(EbmlId.Info, () =>
        {
            w.UInt(EbmlId.TimestampScale, TimestampScale);
            w.Float(EbmlId.Duration, (double)end / TimestampScale);
            w.String(EbmlId.MuxingApp, AppName);
            w.String(EbmlId.WritingApp, AppName);
        });
        return w.ToArray();
    }

    private static byte[] Tracks(IReadOnlyList<MatroskaTrack> tracks, bool large)
    {
        var w = new EbmlWriter(large);
        w.Master(EbmlId.Tracks, () =>
        {
            for (int i = 0; i < tracks.Count; i++)
            {
                w.Master(EbmlId.TrackEntry, () =>
                {
                    w.UInt(EbmlId.TrackNumber, (ulong)(i + 1));
                    w.UInt(EbmlId.TrackUid, (ulong)(i + 1));
                    w.Raw(tracks[i].Entry);
                });
            }
        });
        return w.ToArray();
    }

    /// <summary>
    /// Where playback can start: each cluster that begins with a keyframe of the first video track (every cluster for
    /// audio alone), pointing at the cluster and at that block in it.
    /// </summary>
    private static List<Cue> Cues(
        IReadOnlyList<MatroskaTrack> tracks, List<Placed> placed, List<Cluster> clusters, int cueTrack, bool cueOnKeyframes, bool large)
    {
        var cues = new List<Cue>();
        foreach (var cluster in clusters)
        {
            long relative = Ebml.ElementSize(EbmlId.Timestamp, Ebml.UIntLength((ulong)cluster.Timestamp), large);
            for (int i = cluster.First; i < cluster.First + cluster.Count; i++)
            {
                var block = tracks[placed[i].Track].Blocks[placed[i].Index];
                if (placed[i].Track == cueTrack)
                {
                    if (block.Key || !cueOnKeyframes)
                        cues.Add(new Cue(placed[i].Tick, cueTrack + 1, cluster, relative));
                    break;
                }

                relative += BlockElementSize(block, large);
            }
        }

        return cues;
    }

    private static byte[] CuesElement(List<Cue> cues, bool large)
    {
        var w = new EbmlWriter(large);
        w.Master(EbmlId.Cues, () =>
        {
            foreach (var cue in cues)
            {
                w.Master(EbmlId.CuePoint, () =>
                {
                    w.UInt(EbmlId.CueTime, (ulong)cue.Time);
                    w.Master(EbmlId.CueTrackPositions, () =>
                    {
                        w.UInt(EbmlId.CueTrack, (ulong)cue.Track);
                        w.FixedUInt(EbmlId.CueClusterPosition, (ulong)cue.Cluster.Position);
                        w.FixedUInt(EbmlId.CueRelativePosition, (ulong)cue.RelativePosition);
                    });
                });
            }
        });
        return w.ToArray();
    }

    /// <summary>Where the Info, Tracks and Cues are, from the start of the Segment's data.</summary>
    private static byte[] SeekHead(long info, long tracks, long? cues, bool large)
    {
        var w = new EbmlWriter(large);
        w.Master(EbmlId.SeekHead, () =>
        {
            Seek(w, EbmlId.Info, info);
            Seek(w, EbmlId.Tracks, tracks);
            if (cues is { } at)
                Seek(w, EbmlId.Cues, at);
        });
        return w.ToArray();
    }

    private static void Seek(EbmlWriter w, uint id, long position) =>
        w.Master(EbmlId.Seek, () =>
        {
            Span<byte> bytes = stackalloc byte[4];
            int length = Ebml.WriteId(bytes, id);
            w.Binary(EbmlId.SeekId, bytes[..length]);
            w.FixedUInt(EbmlId.SeekPosition, (ulong)position);
        });

    /// <summary>The file being written, through a buffer, with the source files open for reading as they are needed.</summary>
    private sealed class Output(string path, IReadOnlyList<string> sources) : IAsyncDisposable
    {
        private readonly FileStream _file = new(path, FileMode.Create, FileAccess.Write, FileShare.None, 1, useAsync: true);
        private readonly byte[] _buffer = new byte[CopyBufferSize];
        private readonly Dictionary<int, SafeFileHandle> _open = [];
        private int _used;

        public void Write(byte[] bytes)
        {
            if (bytes.Length > _buffer.Length - _used)
                throw new InvalidOperationException("Write the start of the file before anything else.");
            bytes.CopyTo(_buffer, _used);
            _used += bytes.Length;
        }

        public async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            while (!bytes.IsEmpty)
            {
                if (_used == _buffer.Length)
                    await FlushAsync(ct).ConfigureAwait(false);
                int count = Math.Min(bytes.Length, _buffer.Length - _used);
                bytes.Span[..count].CopyTo(_buffer.AsSpan(_used));
                _used += count;
                bytes = bytes[count..];
            }
        }

        public async Task CopyAsync(int source, long offset, int length, CancellationToken ct)
        {
            var handle = Open(source);
            while (length > 0)
            {
                if (_used == _buffer.Length)
                    await FlushAsync(ct).ConfigureAwait(false);
                int count = Math.Min(length, _buffer.Length - _used);
                int read = await RandomAccess.ReadAsync(handle, _buffer.AsMemory(_used, count), offset, ct).ConfigureAwait(false);
                if (read == 0)
                    throw new StreamFormatException("a saved segment is shorter than it was");
                _used += read;
                offset += read;
                length -= read;
            }
        }

        public async Task FlushAsync(CancellationToken ct)
        {
            await _file.WriteAsync(_buffer.AsMemory(0, _used), ct).ConfigureAwait(false);
            _used = 0;
        }

        private SafeFileHandle Open(int source)
        {
            if (_open.TryGetValue(source, out var handle))
                return handle;
            if (_open.Count >= MaxOpenFiles)
                CloseAll();
            handle = File.OpenHandle(sources[source], FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
            _open[source] = handle;
            return handle;
        }

        private void CloseAll()
        {
            foreach (var handle in _open.Values)
                handle.Dispose();
            _open.Clear();
        }

        public async ValueTask DisposeAsync()
        {
            CloseAll();
            await _file.DisposeAsync().ConfigureAwait(false);
        }
    }
}
