using System.Buffers.Binary;
using FileDownloadr.Core.Streams.Mp4;

namespace FileDownloadr.Core.Streams.Matroska;

/// <summary>A track as a WebM (or Matroska) init segment describes it.</summary>
/// <param name="Type">1 for video, 2 for audio (others are left out).</param>
/// <param name="DefaultDuration">Nanoseconds per frame, if every frame is as long.</param>
/// <param name="Entry">Its TrackEntry's elements apart from those tying it to this file (number, UID, links to other tracks).</param>
/// <param name="Encodings">Its ContentEncodings element (compression: encryption is refused before this is read), if any.</param>
internal sealed record WebMTrackEntry(
    ulong Number, ulong Type, string CodecId, byte[]? CodecPrivate, long? DefaultDuration, byte[] Entry, byte[]? Encodings);

/// <summary>What an init segment says: how long a tick is (nanoseconds) and the tracks.</summary>
internal sealed record WebMHeader(long TimestampScale, IReadOnlyList<WebMTrackEntry> Tracks);

/// <summary>A block read from a cluster, with where its data (after the block header, lacing included) is.</summary>
/// <param name="Time">Its timestamp, in nanoseconds.</param>
/// <param name="Duration">The duration the source gave with it (BlockDuration), in nanoseconds.</param>
/// <param name="Frames">How many frames it holds (more than one when laced).</param>
internal readonly record struct WebMBlock(
    ulong Track, long Offset, int Size, long Time, bool Key, byte Flags, long? Duration, byte[]? GroupExtras, int Frames);

/// <summary>
/// Reads WebM / Matroska segments as HLS and DASH deliver them: an init segment (the EBML header and a Segment, often of
/// unknown size, with Info and Tracks) and media segments made of Clusters, or a whole file in one piece. Blocks are
/// found where they are, so their bytes can be copied unchanged.
/// </summary>
internal static class WebMReader
{
    private const long DefaultTimestampScale = 1_000_000;
    private const uint EncryptedBlock = 0xAF;
    private const uint ContentEncodings = 0x6D80;
    private const uint TrackTimestampScale = 0x23314F;

    /// <summary>Whether the data is WebM: it starts with the EBML header or a cluster.</summary>
    public static bool IsWebM(ReadOnlySpan<byte> data) =>
        EbmlRead.TryVint(data, keepMarker: true, out _, out ulong id) && id is EbmlId.EbmlHeader or EbmlId.Cluster;

    /// <summary>
    /// Reads a segment: its own header (Info and Tracks, if it has them) and the blocks of its clusters, timed with its
    /// own timestamp scale or else <paramref name="timestampScale"/> (the init segment's).
    /// </summary>
    public static (WebMHeader? Header, List<WebMBlock> Blocks) Read(ReadOnlySpan<byte> data, long timestampScale)
    {
        var blocks = new List<WebMBlock>();
        long? ownScale = null;
        List<WebMTrackEntry>? tracks = null;
        int at = 0;
        while (at < data.Length)
        {
            var element = HeaderAllowingTruncatedSegment(data, at);
            switch (element.Id)
            {
                case EbmlId.EbmlHeader:
                    CheckDocType(data, element);
                    at = element.End;
                    break;
                case EbmlId.Segment:
                    // An init segment cut from a file holds only the start of the Segment; a live one has no size.
                    int end = element.Size is { } size && size <= data.Length - element.DataStart ? element.End : data.Length;
                    ReadLevel1(data, element.DataStart, end, ref ownScale, ref tracks, timestampScale, blocks);
                    at = end;
                    break;
                default:
                    at = ReadLevel1Element(data, element, data.Length, ref ownScale, ref tracks, timestampScale, blocks);
                    break;
            }
        }

        var header = tracks is null ? null : new WebMHeader(ownScale ?? DefaultTimestampScale, tracks);
        return (header, blocks);
    }

    private static EbmlElement HeaderAllowingTruncatedSegment(ReadOnlySpan<byte> data, int at)
    {
        if (EbmlRead.TryVint(data[at..], keepMarker: true, out int idLength, out ulong id) && id == EbmlId.Segment
            && EbmlRead.TryVint(data[(at + idLength)..], keepMarker: false, out int sizeLength, out ulong size))
        {
            bool unknown = size == (1UL << (7 * sizeLength)) - 1;
            return new EbmlElement(EbmlId.Segment, at, at + idLength + sizeLength, unknown ? null : (long)Math.Min(size, long.MaxValue));
        }

        return EbmlRead.Header(data, at, data.Length);
    }

    private static void CheckDocType(ReadOnlySpan<byte> data, EbmlElement header)
    {
        foreach (var child in EbmlRead.Children(data, header))
        {
            if (child.Id == EbmlId.DocType && EbmlRead.String(data, child) is not ("webm" or "matroska"))
                throw new StreamFormatException("a segment is an EBML file but not WebM");
        }
    }

    private static void ReadLevel1(
        ReadOnlySpan<byte> data, int start, int end, ref long? scale, ref List<WebMTrackEntry>? tracks, long fallbackScale, List<WebMBlock> blocks)
    {
        int at = start;
        while (at < end)
        {
            var element = EbmlRead.Header(data, at, end);
            at = ReadLevel1Element(data, element, end, ref scale, ref tracks, fallbackScale, blocks);
        }
    }

    /// <summary>Reads one of the Segment's children and returns where the next one starts.</summary>
    private static int ReadLevel1Element(
        ReadOnlySpan<byte> data, EbmlElement element, int end, ref long? scale, ref List<WebMTrackEntry>? tracks, long fallbackScale, List<WebMBlock> blocks)
    {
        if (element.Id == EbmlId.Cluster)
            return ReadCluster(data, element, end, scale ?? fallbackScale, blocks);
        if (element.Size is null)
            throw new StreamFormatException("a WebM element's size is missing");

        if (element.Id == EbmlId.Info)
        {
            foreach (var child in EbmlRead.Children(data, element))
            {
                if (child.Id == EbmlId.TimestampScale)
                    scale = (long)EbmlRead.UInt(data, child);
            }

            if (scale is <= 0)
                throw new StreamFormatException("a WebM segment's timestamp scale is damaged");
        }
        else if (element.Id == EbmlId.Tracks)
        {
            tracks = [];
            foreach (var entry in EbmlRead.Children(data, element))
            {
                if (entry.Id == EbmlId.TrackEntry)
                    tracks.Add(ReadTrack(data, entry));
            }
        }

        return element.End; // SeekHead, Cues, Tags, Void and the rest describe the source file: not needed.
    }

    private static WebMTrackEntry ReadTrack(ReadOnlySpan<byte> data, EbmlElement entry)
    {
        ulong number = 0, type = 0;
        string? codec = null;
        byte[]? codecPrivate = null, encodings = null;
        long? defaultDuration = null;
        var kept = new MemoryStream();
        foreach (var child in EbmlRead.Children(data, entry))
        {
            switch (child.Id)
            {
                case EbmlId.TrackNumber:
                    number = EbmlRead.UInt(data, child);
                    continue;
                case EbmlId.TrackUid or EbmlId.TrackOverlay or EbmlId.TrackTranslate or EbmlId.TrackOperation:
                    continue; // These refer to this file's tracks; the writer gives the tracks its own.
                case EbmlId.TrackType:
                    type = EbmlRead.UInt(data, child);
                    break;
                case EbmlId.CodecId:
                    codec = EbmlRead.String(data, child);
                    break;
                case EbmlId.CodecPrivate:
                    codecPrivate = EbmlRead.Body(data, child).ToArray();
                    break;
                case EbmlId.DefaultDuration:
                    defaultDuration = (long)EbmlRead.UInt(data, child);
                    break;
                case ContentEncodings:
                    encodings = data[child.Start..child.End].ToArray();
                    break;
                case TrackTimestampScale when EbmlRead.Float(data, child) != 1.0:
                    throw new StreamFormatException("a WebM track has its own timestamp scale, which isn't supported");
            }

            kept.Write(data[child.Start..child.End]);
        }

        if (number == 0 || codec is null)
            throw new StreamFormatException("a WebM track's description is incomplete");
        return new WebMTrackEntry(number, type, codec, codecPrivate, defaultDuration, kept.ToArray(), encodings);
    }

    /// <summary>Reads a cluster's blocks and returns where the cluster ends.</summary>
    private static int ReadCluster(ReadOnlySpan<byte> data, EbmlElement cluster, int end, long scale, List<WebMBlock> blocks)
    {
        if (cluster.Size is { } size && size > end - cluster.DataStart)
            throw new StreamFormatException("a WebM cluster is cut short (it carries on in the next piece)");
        int clusterEnd = cluster.Size is null ? end : cluster.End;
        long? timestamp = null;
        int at = cluster.DataStart;
        while (at < clusterEnd)
        {
            var element = EbmlRead.Header(data, at, clusterEnd);
            if (cluster.Size is null && EbmlId.IsTopLevel(element.Id))
                return at; // A cluster of unknown size ends where the next top-level element starts.
            if (element.Size is null)
                throw new StreamFormatException("a WebM element's size is missing");

            switch (element.Id)
            {
                case EbmlId.Timestamp:
                    timestamp = (long)EbmlRead.UInt(data, element);
                    break;
                case EbmlId.SimpleBlock:
                {
                    var block = ReadBlock(data, element, Require(timestamp), scale);
                    byte flags = data[(int)block.Offset - 1];
                    blocks.Add(block with { Key = (flags & 0x80) != 0, Flags = (byte)(flags & 0x0F) });
                    break;
                }

                case EbmlId.BlockGroup:
                    blocks.Add(ReadGroup(data, element, Require(timestamp), scale));
                    break;
                case EncryptedBlock:
                    throw new ContentProtectedException(ProtectionCheck.Protected("A WebM cluster holds an encrypted block."));
            }

            at = element.End;
        }

        return clusterEnd;
    }

    private static long Require(long? timestamp) =>
        timestamp ?? throw new StreamFormatException("a WebM cluster has blocks before its timestamp");

    private static WebMBlock ReadGroup(ReadOnlySpan<byte> data, EbmlElement group, long clusterTime, long scale)
    {
        WebMBlock? block = null;
        bool referenced = false;
        long? duration = null;
        var extras = new MemoryStream();
        foreach (var child in EbmlRead.Children(data, group))
        {
            switch (child.Id)
            {
                case EbmlId.Block:
                    block = ReadBlock(data, child, clusterTime, scale);
                    break;
                case EbmlId.ReferenceBlock:
                    referenced = true;
                    break;
                case EbmlId.BlockDuration:
                    duration = checked((long)EbmlRead.UInt(data, child) * scale);
                    break;
                default:
                    extras.Write(data[child.Start..child.End]); // DiscardPadding, BlockAdditions...
                    break;
            }
        }

        var found = block ?? throw new StreamFormatException("a WebM block group has no block");
        return found with
        {
            Key = !referenced,
            Flags = (byte)(data[(int)found.Offset - 1] & 0x0E),
            Duration = duration,
            GroupExtras = extras.Length > 0 ? extras.ToArray() : null,
        };
    }

    /// <summary>A SimpleBlock or Block: track number, timestamp relative to the cluster, flags, then the frames.</summary>
    private static WebMBlock ReadBlock(ReadOnlySpan<byte> data, EbmlElement element, long clusterTime, long scale)
    {
        var body = EbmlRead.Body(data, element);
        if (!EbmlRead.TryVint(body, keepMarker: false, out int trackLength, out ulong track) || body.Length < trackLength + 3)
            throw new StreamFormatException("a WebM block is damaged");
        long relative = BinaryPrimitives.ReadInt16BigEndian(body[trackLength..]);
        byte flags = body[trackLength + 2];
        int headerLength = trackLength + 3;
        int frames = 1;
        if ((flags & 0x06) != 0)
        {
            if (body.Length <= headerLength)
                throw new StreamFormatException("a WebM block is damaged");
            frames = body[headerLength] + 1;
        }

        return new WebMBlock(track, element.DataStart + headerLength, body.Length - headerLength,
            checked((clusterTime + relative) * scale), Key: false, Flags: 0, Duration: null, GroupExtras: null, frames);
    }
}
