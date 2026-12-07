namespace FileDownloadr.Core.Streams.Mp4;

/// <summary>A track to write: how to describe it, and its samples in decode order.</summary>
internal sealed class Mp4OutputTrack
{
    public required string Handler { get; init; }

    public required uint Timescale { get; init; }

    public ushort Language { get; init; } = Mp4Writer.UndeterminedLanguage;

    public string HandlerName { get; init; } = "";

    public byte[] Matrix { get; init; } = Mp4Writer.IdentityMatrix;

    public uint Width { get; init; }

    public uint Height { get; init; }

    public bool Enabled { get; set; } = true;

    /// <summary>Tracks in the same group are alternatives (such as audio languages); 0 for none.</summary>
    public short AlternateGroup { get; set; }

    public List<byte[]> SampleEntries { get; } = [];

    public List<Mp4Sample> Samples { get; } = [];

    /// <summary>The edit list, durations in the movie's timescale; empty for none.</summary>
    public List<Mp4Edit> Edits { get; set; } = [];

    public long MediaDuration => Samples.Sum(sample => (long)sample.Duration);
}

/// <summary>
/// Writes an ordinary (not fragmented) MP4: the header with every track's sample tables first, so it can start playing
/// before it has all been read, then the media, interleaved by time. Sample data is copied byte for byte from the
/// files it came from: nothing is re-encoded (CLAUDE.md, rule 2).
/// </summary>
internal static class Mp4Writer
{
    public const ushort UndeterminedLanguage = 0x55C4; // "und"

    public static readonly byte[] IdentityMatrix =
    [
        0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0x40, 0, 0, 0,
    ];

    private const int CopyBufferSize = 1024 * 1024;

    /// <summary>Samples of one track stored together, read from one place in one file.</summary>
    private sealed record Chunk(int Track, int First, int Count, double Start, int Source, long SourceOffset, long Length, int DescriptionIndex)
    {
        public long MdatOffset { get; set; }
    }

    public static async Task WriteAsync(
        string path,
        uint movieTimescale,
        IReadOnlyList<Mp4OutputTrack> tracks,
        IReadOnlyList<string> sources,
        IProgress<double>? progress,
        CancellationToken ct,
        bool alwaysLarge = false)
    {
        var chunks = tracks.SelectMany((track, index) => ChunksOf(track, index))
            .OrderBy(chunk => chunk.Start)
            .ThenBy(chunk => chunk.Track)
            .ToList();
        long mdatPayload = 0;
        foreach (var chunk in chunks)
        {
            chunk.MdatOffset = mdatPayload;
            mdatPayload += chunk.Length;
        }

        // 64-bit offsets and an mdat with a 64-bit size only when the file needs them.
        bool large = alwaysLarge || mdatPayload > uint.MaxValue - (64L * 1024 * 1024);
        int mdatHeader = large ? 16 : 8;
        byte[] ftyp = Ftyp(tracks);
        long headerLength = Moov(movieTimescale, tracks, chunks, 0, large).Length;
        byte[] moov = Moov(movieTimescale, tracks, chunks, ftyp.Length + headerLength + mdatHeader, large);

        var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
        await using (output.ConfigureAwait(false))
        {
            await output.WriteAsync(ftyp, ct).ConfigureAwait(false);
            await output.WriteAsync(moov, ct).ConfigureAwait(false);
            var mdat = new Mp4BoxWriter();
            if (large)
            {
                mdat.U32(1);
                mdat.Ascii("mdat");
                mdat.U64((ulong)(mdatPayload + 16));
            }
            else
            {
                mdat.U32((uint)(mdatPayload + 8));
                mdat.Ascii("mdat");
            }

            await output.WriteAsync(mdat.ToArray(), ct).ConfigureAwait(false);
            await CopyMediaAsync(output, chunks, sources, mdatPayload, progress, ct).ConfigureAwait(false);
        }
    }

    /// <summary>A track's samples, grouped into chunks: a new one wherever the data stops being contiguous.</summary>
    private static IEnumerable<Chunk> ChunksOf(Mp4OutputTrack track, int index)
    {
        var samples = track.Samples;
        long time = 0;
        int first = 0;
        long chunkTime = 0;
        for (int i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            if (i > first)
            {
                var previous = samples[i - 1];
                bool contiguous = sample.Source == previous.Source && sample.Offset == previous.Offset + previous.Size
                    && sample.DescriptionIndex == previous.DescriptionIndex;
                if (!contiguous)
                {
                    yield return MakeChunk(track, index, first, i, chunkTime);
                    first = i;
                    chunkTime = time;
                }
            }

            time += sample.Duration;
        }

        if (samples.Count > first)
            yield return MakeChunk(track, index, first, samples.Count, chunkTime);
    }

    private static Chunk MakeChunk(Mp4OutputTrack track, int index, int first, int end, long time)
    {
        var start = track.Samples[first];
        long length = 0;
        for (int i = first; i < end; i++)
            length += track.Samples[i].Size;
        return new Chunk(index, first, end - first, (double)time / track.Timescale, start.Source, start.Offset, length, start.DescriptionIndex);
    }

    private static async Task CopyMediaAsync(
        FileStream output, List<Chunk> chunks, IReadOnlyList<string> sources, long total, IProgress<double>? progress, CancellationToken ct)
    {
        byte[] buffer = new byte[CopyBufferSize];
        FileStream? input = null;
        int openSource = -1;
        long copied = 0;
        try
        {
            foreach (var chunk in chunks)
            {
                if (chunk.Source != openSource)
                {
                    if (input is not null)
                        await input.DisposeAsync().ConfigureAwait(false);
                    input = new FileStream(sources[chunk.Source], FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
                    openSource = chunk.Source;
                }

                input!.Position = chunk.SourceOffset;
                long remaining = chunk.Length;
                while (remaining > 0)
                {
                    int read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct).ConfigureAwait(false);
                    if (read == 0)
                        throw new StreamFormatException("a saved segment is shorter than it was");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    remaining -= read;
                    copied += read;
                }

                progress?.Report(total == 0 ? 1 : (double)copied / total);
            }
        }
        finally
        {
            if (input is not null)
                await input.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static byte[] Ftyp(IReadOnlyList<Mp4OutputTrack> tracks)
    {
        var w = new Mp4BoxWriter();
        w.Box("ftyp", () =>
        {
            w.Ascii("isom");
            w.U32(0x200);
            w.Ascii("isomiso2");
            if (tracks.Any(t => t.SampleEntries.Any(e => EntryType(e) is "avc1" or "avc3")))
                w.Ascii("avc1");
            w.Ascii("mp41");
        });
        return w.ToArray();
    }

    /// <summary>The codec of a sample entry: its box type, such as "avc1" or "mp4a".</summary>
    public static string EntryType(byte[] entry) => System.Text.Encoding.ASCII.GetString(entry, 4, 4);

    private static byte[] Moov(uint movieTimescale, IReadOnlyList<Mp4OutputTrack> tracks, List<Chunk> chunks, long mdatStart, bool large)
    {
        var w = new Mp4BoxWriter();
        var durations = tracks.Select(track => TrackDuration(track, movieTimescale)).ToList();
        w.Box("moov", () =>
        {
            long duration = durations.Count == 0 ? 0 : durations.Max();
            bool v1 = duration > uint.MaxValue;
            w.FullBox("mvhd", (byte)(v1 ? 1 : 0), 0, () =>
            {
                Times(w, v1);
                w.U32(movieTimescale);
                Duration(w, v1, duration);
                w.U32(0x00010000); // Rate 1.0
                w.U16(0x0100); // Volume 1.0
                w.Zeros(10);
                w.Bytes(IdentityMatrix);
                w.Zeros(24);
                w.U32((uint)tracks.Count + 1);
            });

            for (int i = 0; i < tracks.Count; i++)
            {
                var trackChunks = chunks.Where(chunk => chunk.Track == i).OrderBy(chunk => chunk.First).ToList();
                Trak(w, tracks[i], (uint)(i + 1), durations[i], trackChunks, mdatStart, large);
            }
        });
        return w.ToArray();
    }

    private static long TrackDuration(Mp4OutputTrack track, uint movieTimescale) =>
        track.Edits.Count > 0
            ? track.Edits.Sum(edit => edit.Duration)
            : Rescale(track.MediaDuration, track.Timescale, movieTimescale);

    public static long Rescale(long value, uint from, uint to) => from == to ? value : (long)Math.Round((double)value * to / from);

    private static void Trak(Mp4BoxWriter w, Mp4OutputTrack track, uint trackId, long duration, List<Chunk> chunks, long mdatStart, bool large)
    {
        w.Box("trak", () =>
        {
            bool v1 = duration > uint.MaxValue;
            w.FullBox("tkhd", (byte)(v1 ? 1 : 0), track.Enabled ? 3u : 2u, () =>
            {
                Times(w, v1);
                w.U32(trackId);
                w.U32(0);
                Duration(w, v1, duration);
                w.Zeros(8);
                w.U16(0); // Layer
                w.U16((ushort)track.AlternateGroup);
                w.U16(track.Handler == "soun" ? (ushort)0x0100 : (ushort)0);
                w.U16(0);
                w.Bytes(track.Matrix);
                w.U32(track.Width);
                w.U32(track.Height);
            });

            if (track.Edits.Count > 0)
            {
                bool elstV1 = track.Edits.Any(e => e.Duration > uint.MaxValue || e.MediaTime > int.MaxValue || e.MediaTime < -1);
                w.Box("edts", () => w.FullBox("elst", (byte)(elstV1 ? 1 : 0), 0, () =>
                {
                    w.U32((uint)track.Edits.Count);
                    foreach (var edit in track.Edits)
                    {
                        if (elstV1)
                        {
                            w.U64((ulong)edit.Duration);
                            w.I64(edit.MediaTime);
                        }
                        else
                        {
                            w.U32((uint)edit.Duration);
                            w.I32((int)edit.MediaTime);
                        }

                        w.U16(1); // Rate 1.0
                        w.U16(0);
                    }
                }));
            }

            w.Box("mdia", () =>
            {
                long mediaDuration = track.MediaDuration;
                bool mdhdV1 = mediaDuration > uint.MaxValue;
                w.FullBox("mdhd", (byte)(mdhdV1 ? 1 : 0), 0, () =>
                {
                    Times(w, mdhdV1);
                    w.U32(track.Timescale);
                    Duration(w, mdhdV1, mediaDuration);
                    w.U16(track.Language);
                    w.U16(0);
                });
                w.FullBox("hdlr", 0, 0, () =>
                {
                    w.U32(0);
                    w.Ascii(track.Handler);
                    w.Zeros(12);
                    w.Bytes(System.Text.Encoding.UTF8.GetBytes(track.HandlerName));
                    w.U8(0);
                });
                w.Box("minf", () =>
                {
                    switch (track.Handler)
                    {
                        case "vide":
                            w.FullBox("vmhd", 0, 1, () => w.Zeros(8));
                            break;
                        case "soun":
                            w.FullBox("smhd", 0, 0, () => w.Zeros(4));
                            break;
                        default:
                            w.FullBox("nmhd", 0, 0, () => { });
                            break;
                    }

                    w.Box("dinf", () => w.FullBox("dref", 0, 0, () =>
                    {
                        w.U32(1);
                        w.FullBox("url ", 0, 1, () => { }); // The media is in this file.
                    }));
                    SampleTables(w, track, chunks, mdatStart, large);
                });
            });
        });
    }

    private static void SampleTables(Mp4BoxWriter w, Mp4OutputTrack track, List<Chunk> chunks, long mdatStart, bool large)
    {
        var samples = track.Samples;
        w.Box("stbl", () =>
        {
            w.FullBox("stsd", 0, 0, () =>
            {
                w.U32((uint)track.SampleEntries.Count);
                foreach (byte[] entry in track.SampleEntries)
                    w.Bytes(entry);
            });

            var durations = RunLengths(samples.Select(s => (long)s.Duration));
            w.FullBox("stts", 0, 0, () =>
            {
                w.U32((uint)durations.Count);
                foreach (var (count, value) in durations)
                {
                    w.U32((uint)count);
                    w.U32((uint)value);
                }
            });

            if (samples.Any(s => s.CompositionOffset != 0))
            {
                var offsets = RunLengths(samples.Select(s => (long)s.CompositionOffset));
                w.FullBox("ctts", (byte)(samples.Any(s => s.CompositionOffset < 0) ? 1 : 0), 0, () =>
                {
                    w.U32((uint)offsets.Count);
                    foreach (var (count, value) in offsets)
                    {
                        w.U32((uint)count);
                        w.I32((int)value);
                    }
                });
            }

            if (samples.Any(s => !s.IsSync))
            {
                var sync = Enumerable.Range(0, samples.Count).Where(i => samples[i].IsSync).ToList();
                w.FullBox("stss", 0, 0, () =>
                {
                    w.U32((uint)sync.Count);
                    foreach (int i in sync)
                        w.U32((uint)(i + 1));
                });
            }

            bool sameSize = samples.Count > 0 && samples.All(s => s.Size == samples[0].Size);
            w.FullBox("stsz", 0, 0, () =>
            {
                w.U32(sameSize ? (uint)samples[0].Size : 0);
                w.U32((uint)samples.Count);
                if (!sameSize)
                {
                    foreach (var sample in samples)
                        w.U32((uint)sample.Size);
                }
            });

            var perChunk = new List<(int FirstChunk, int Count, int Description)>();
            for (int i = 0; i < chunks.Count; i++)
            {
                if (perChunk.Count == 0 || perChunk[^1].Count != chunks[i].Count || perChunk[^1].Description != chunks[i].DescriptionIndex)
                    perChunk.Add((i + 1, chunks[i].Count, chunks[i].DescriptionIndex));
            }

            w.FullBox("stsc", 0, 0, () =>
            {
                w.U32((uint)perChunk.Count);
                foreach (var (firstChunk, count, description) in perChunk)
                {
                    w.U32((uint)firstChunk);
                    w.U32((uint)count);
                    w.U32((uint)description);
                }
            });

            w.FullBox(large ? "co64" : "stco", 0, 0, () =>
            {
                w.U32((uint)chunks.Count);
                foreach (var chunk in chunks)
                {
                    long offset = mdatStart + chunk.MdatOffset;
                    if (large)
                        w.U64((ulong)offset);
                    else
                        w.U32((uint)offset);
                }
            });
        });
    }

    private static List<(int Count, long Value)> RunLengths(IEnumerable<long> values)
    {
        var runs = new List<(int Count, long Value)>();
        foreach (long value in values)
        {
            if (runs.Count > 0 && runs[^1].Value == value)
                runs[^1] = (runs[^1].Count + 1, value);
            else
                runs.Add((1, value));
        }

        return runs;
    }

    /// <summary>Creation and modification times: left at zero (unknown), as many tools do.</summary>
    private static void Times(Mp4BoxWriter w, bool v1) => w.Zeros(v1 ? 16 : 8);

    private static void Duration(Mp4BoxWriter w, bool v1, long duration)
    {
        if (v1)
            w.U64((ulong)duration);
        else
            w.U32((uint)duration);
    }
}
