using System.Text;
using FileDownloadr.Core.Streams.Mp4;

namespace FileDownloadr.Core.Streams.Ts;

/// <summary>A track read from MPEG-TS or packed audio, ready to write: its start on the stream's timeline (seconds)
/// and how far into its media playback starts (the first picture's composition offset, in its timescale).</summary>
internal sealed record TsOutputTrack(Mp4OutputTrack Output, double Start, long MediaStart);

/// <summary>
/// Reads one HLS track's MPEG-TS (or packed audio) segments, in order, into MP4 samples. The sample data goes into a
/// file of its own (the caller's): H.264 and H.265 are changed from start codes to lengths, with the parameter sets moved into
/// the sample entry, and ADTS headers are left out; the coded audio and video are copied unchanged (rule 2).
/// </summary>
internal sealed class TsReader
{
    private const long Wrap = 1L << 33;
    private const uint Clock = 90000;
    private const string TimestampOwner = "com.apple.streaming.transportStreamTimestamp";

    private readonly Dictionary<(string Handler, int Ordinal), Track> _tracks = [];
    private readonly List<Track> _order = [];
    private long _reference;
    private long _offset;
    private long _end;
    private bool _started;

    private sealed class Track(string handler)
    {
        public string Handler { get; } = handler;

        public uint Timescale { get; set; }

        public List<byte[]> Entries { get; } = [];

        public int Entry { get; set; }

        public List<Sample> Samples { get; } = [];

        // H.264 and H.265: the parameter sets so far, by id (H.265 also has video parameter sets), and which codec.
        public bool Hevc { get; set; }

        public SortedDictionary<int, byte[]> Vps { get; } = [];

        public SortedDictionary<int, byte[]> Sps { get; } = [];

        public SortedDictionary<int, byte[]> Pps { get; } = [];

        public H264Picture? Picture { get; set; }

        // Audio: the header the current sample entry was made from, and when the next frame plays (in Timescale).
        public long? Config { get; set; }

        public double NextTime { get; set; } = double.NaN;

        /// <summary>Where the track ends on the 90 kHz timeline (estimated: the last duration isn't known yet).</summary>
        public long End { get; set; }

        public int EntryFor(byte[] entry)
        {
            int index = Entries.FindIndex(e => e.AsSpan().SequenceEqual(entry));
            if (index < 0)
            {
                Entries.Add(entry);
                index = Entries.Count - 1;
            }

            return index + 1;
        }
    }

    /// <param name="Time">Decode time: 90 kHz for video, the track's timescale for audio.</param>
    /// <param name="Nominal">An audio frame's length; the duration unless the timestamps show a gap.</param>
    private readonly record struct Sample(long Time, int CompositionOffset, long Offset, int Size, bool Sync, int Entry, long Nominal);

    /// <summary>One elementary stream of a segment, and what it holds.</summary>
    private sealed record Input(Track Track, AudioCodec? Audio, List<TsPes> Packets, bool Hevc = false);

    public bool HasTracks => _order.Count > 0;

    /// <summary>Reads an MPEG-TS segment, appending its samples' data to <paramref name="output"/>, which will be
    /// written to the samples file at <paramref name="fileOffset"/>.</summary>
    public void AddTs(ReadOnlySpan<byte> data, bool discontinuity, long fileOffset, MemoryStream output)
    {
        var inputs = new List<Input>();
        var ordinals = new Dictionary<string, int>();
        foreach (var stream in TsDemuxer.Read(data))
        {
            if (Classify(stream) is not { } kind)
                continue;
            int ordinal = ordinals.GetValueOrDefault(kind.Handler);
            ordinals[kind.Handler] = ordinal + 1;
            inputs.Add(new Input(TrackFor(kind.Handler, ordinal), kind.Audio, stream.Packets, kind.Hevc));
        }

        Process(inputs, discontinuity, fileOffset, output);
    }

    /// <summary>Reads a packed audio segment (ID3 tag with its timestamp, then audio frames).</summary>
    public void AddPackedAudio(ReadOnlySpan<byte> data, bool discontinuity, long fileOffset, MemoryStream output)
    {
        long? timestamp = null;
        while (data.Length >= 10 && data.StartsWith("ID3"u8))
        {
            int size = Syncsafe(data[6..]);
            int tagLength = 10 + size + ((data[5] & 0x10) != 0 ? 10 : 0);
            if (tagLength > data.Length)
                throw new StreamFormatException("an audio segment's ID3 tag is cut short");
            timestamp ??= Id3Timestamp(data[..(10 + size)]);
            data = data[tagLength..];
        }

        var codec = AudioFrames.Detect(data) ?? throw new StreamFormatException("an audio segment's format isn't recognised");
        var packets = new List<TsPes> { new(timestamp, null, 0xC0, data.ToArray()) };
        Process([new Input(TrackFor("soun", 0), codec, packets)], discontinuity, fileOffset, output);
    }

    private Track TrackFor(string handler, int ordinal)
    {
        if (!_tracks.TryGetValue((handler, ordinal), out var track))
        {
            track = new Track(handler);
            _tracks[(handler, ordinal)] = track;
            _order.Add(track);
        }

        return track;
    }

    private static (string Handler, AudioCodec? Audio, bool Hevc)? Classify(TsElementaryStream stream)
    {
        switch (stream.StreamType)
        {
            case 0x1B: return ("vide", null, false);
            case 0x24: return ("vide", null, true);
            case 0x0F: return ("soun", AudioCodec.Aac, false);
            case 0x03 or 0x04: return ("soun", AudioCodec.MpegAudio, false);
            case 0x81: return ("soun", AudioCodec.Ac3, false);
            case 0x87: return ("soun", AudioCodec.Eac3, false);
            case 0x06:
                // Private data: AC-3 or E-AC-3 when a descriptor says so (DVB), otherwise subtitles, teletext and such.
                for (int i = 0; i + 2 <= stream.Descriptors.Length; i += 2 + stream.Descriptors[i + 1])
                {
                    var body = stream.Descriptors.AsSpan(i + 2, Math.Min(stream.Descriptors[i + 1], stream.Descriptors.Length - i - 2));
                    if (stream.Descriptors[i] == 0x6A || (stream.Descriptors[i] == 0x05 && body.SequenceEqual("AC-3"u8)))
                        return ("soun", AudioCodec.Ac3, false);
                    if (stream.Descriptors[i] == 0x7A || (stream.Descriptors[i] == 0x05 && body.SequenceEqual("EAC3"u8)))
                        return ("soun", AudioCodec.Eac3, false);
                }

                return null;
        }

        string? name = stream.StreamType switch
        {
            0x01 => "MPEG-1 video",
            0x02 => "MPEG-2 video",
            0x10 => "MPEG-4 Part 2 video",
            0x11 => "LATM AAC audio",
            0x42 => "AVS video",
            0xEA => "VC-1 video",
            _ => null,
        };
        if (name is null && stream.Packets.Any(p => p.StreamId is >= 0xC0 and <= 0xEF))
            name = $"audio or video of MPEG-TS stream type 0x{stream.StreamType:X2}";
        return name is null ? null : throw new StreamFormatException($"its {name} in MPEG-TS can't be saved yet");
    }

    private void Process(List<Input> inputs, bool discontinuity, long fileOffset, MemoryStream output)
    {
        // Timestamps are 33 bits and wrap (about every 26 hours); a discontinuity starts a new timeline, which is
        // moved to carry on where the last segment ended.
        var firsts = inputs.Select(i => i.Packets.Select(p => p.Dts ?? p.Pts).FirstOrDefault(t => t is not null)).Where(t => t is not null).ToList();
        if (firsts.Count > 0)
        {
            bool restart = !_started || discontinuity;
            long reference = restart ? firsts[0]!.Value : Nearest(firsts[0]!.Value, _reference);
            if (_started && discontinuity)
                _offset = _end - firsts.Min(t => Nearest(t!.Value, reference));
            _reference = reference;
        }

        long Map(long raw) => Nearest(raw, _reference) + _offset;

        foreach (var input in inputs)
        {
            long start = output.Position;
            if (input.Audio is { } codec)
                ReadAudio(input.Track, codec, input.Packets, Map, fileOffset, output);
            else
                ReadVideo(input.Track, input.Hevc, input.Packets, Map, fileOffset, output);
            if (output.Position > start || input.Track.Samples.Count > 0)
                _started = true;
            _end = Math.Max(_end, input.Track.End);
        }
    }

    private static long Nearest(long raw, long reference)
    {
        long value = raw + (reference - raw) / Wrap * Wrap;
        if (value - reference > Wrap / 2)
            value -= Wrap;
        else if (reference - value > Wrap / 2)
            value += Wrap;
        return value;
    }

    private static void ReadVideo(Track track, bool hevc, List<TsPes> packets, Func<long, long> map, long fileOffset, MemoryStream output)
    {
        track.Timescale = Clock;
        if (track.Hevc != hevc)
        {
            // The codec changed (at a discontinuity): the old parameter sets mean nothing to the new one.
            track.Hevc = hevc;
            track.Vps.Clear();
            track.Sps.Clear();
            track.Pps.Clear();
        }

        // An access unit (a picture) starts with a timestamped PES packet; packets without one continue it.
        var units = new List<(long Pts, long Dts, MemoryStream Data)>();
        foreach (var pes in packets)
        {
            if (pes.Pts is { } pts)
                units.Add((map(pts), map(pes.Dts ?? pts), new MemoryStream()));
            if (units.Count > 0)
                units[^1].Data.Write(pes.Payload);
        }

        Span<byte> length = stackalloc byte[4];
        foreach (var (pts, dts, data) in units)
        {
            var nals = H264.NalUnits(data.ToArray());
            bool changed = false, sync = false;
            var keep = new List<ArraySegment<byte>>();
            foreach (var nal in nals)
            {
                int type = hevc ? H265.Type(nal) : H264.Type(nal);
                SortedDictionary<int, byte[]>? sets = hevc
                    ? type switch { H265.Vps => track.Vps, H265.Sps => track.Sps, H265.Pps => track.Pps, _ => null }
                    : type switch { H264.Sps => track.Sps, H264.Pps => track.Pps, _ => null };
                if (sets is not null)
                {
                    int id = hevc ? H265.ParameterSetId(nal) : H264.ParameterSetId(nal);
                    if (!sets.TryGetValue(id, out byte[]? existing) || !existing.AsSpan().SequenceEqual(nal))
                    {
                        sets[id] = nal.ToArray();
                        changed = true;
                    }
                }
                else if (type != (hevc ? H265.AccessUnitDelimiter : H264.AccessUnitDelimiter))
                {
                    sync |= hevc ? H265.IsSyncPoint(nal) : H264.IsSyncPoint(nal);
                    keep.Add(nal);
                }
            }

            if (changed && track.Sps.Count > 0 && track.Pps.Count > 0)
            {
                if (hevc)
                {
                    var sps = H265.ReadSps(track.Sps.Values.First());
                    track.Picture ??= new H264Picture(sps.Width, sps.Height, 1, 1, sps.ChromaFormat, sps.LumaBitDepth, sps.ChromaBitDepth);
                    track.Entry = track.EntryFor(H265.SampleEntry([.. track.Vps.Values], [.. track.Sps.Values], [.. track.Pps.Values], sps));
                }
                else
                {
                    var picture = H264.ReadSps(track.Sps.Values.First());
                    track.Picture ??= picture;
                    track.Entry = track.EntryFor(H264.SampleEntry([.. track.Sps.Values], [.. track.Pps.Values], picture));
                }
            }

            if (track.Entry == 0 || keep.Count == 0)
                continue; // Pictures before the first parameter sets can't be decoded.

            long position = output.Position;
            foreach (var nal in keep)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(length, (uint)nal.Count);
                output.Write(length);
                output.Write(nal);
            }

            int size = (int)(output.Position - position);
            track.Samples.Add(new Sample(dts, (int)Math.Clamp(pts - dts, int.MinValue, int.MaxValue), fileOffset + position, size, sync, track.Entry, 0));
        }

        var samples = track.Samples;
        if (samples.Count > 0)
            track.End = samples[^1].Time + (samples.Count > 1 ? Math.Max(0, samples[^1].Time - samples[^2].Time) : 0);
    }

    private static void ReadAudio(Track track, AudioCodec codec, List<TsPes> packets, Func<long, long> map, long fileOffset, MemoryStream output)
    {
        // Frames may span PES packets: join them, remembering where each timestamped one starts.
        var data = new MemoryStream();
        var times = new List<(long Position, long Time)>();
        foreach (var pes in packets)
        {
            if (pes.Pts is { } pts)
                times.Add((data.Position, map(pts)));
            data.Write(pes.Payload);
        }

        byte[] bytes = data.ToArray();
        int next = 0;
        long? pending = null;
        int groupFrames = 0;
        (long Time, long Offset, int Size, long Samples, double Nominal) group = default;
        int p = 0;
        while (p < bytes.Length)
        {
            while (next < times.Count && times[next].Position <= p)
                pending = times[next++].Time;
            if (AudioFrames.Read(codec, bytes.AsSpan(p)) is not { } frame)
            {
                p++; // Not a frame header: look for the next one.
                continue;
            }

            if (p + frame.Length > bytes.Length)
                break; // Cut off at the end of the segment.

            if (track.Timescale == 0)
                track.Timescale = (uint)frame.SampleRate;
            if (track.Config != frame.Config)
            {
                track.Config = frame.Config;
                track.Entry = track.EntryFor(AudioFrames.SampleEntry(codec, frame, bytes.AsSpan(p)));
            }

            double nominal = (double)frame.Samples * track.Timescale / frame.SampleRate;
            if (pending is { } time)
            {
                // A timestamp is followed only when it differs from where the frames have got to by more than half a
                // frame (a gap); otherwise the rounding in timestamps would make the durations jitter.
                double at = (double)time * track.Timescale / Clock;
                if (double.IsNaN(track.NextTime) || Math.Abs(at - track.NextTime) > nominal / 2)
                    track.NextTime = at;
                pending = null;
            }
            else if (double.IsNaN(track.NextTime))
            {
                track.NextTime = 0;
            }

            long position = output.Position;
            output.Write(bytes, p + frame.Skip, frame.Length - frame.Skip);
            if (groupFrames == 0)
                group = ((long)Math.Round(track.NextTime), fileOffset + position, 0, 0, 0);
            group = (group.Time, group.Offset, group.Size + frame.Length - frame.Skip, group.Samples + frame.Samples, group.Nominal + nominal);
            groupFrames++;
            track.NextTime += nominal;

            // E-AC-3 frames of fewer than six blocks are joined into samples of 1536, as MP4 stores them.
            if (codec != AudioCodec.Eac3 || group.Samples >= 1536)
            {
                AddAudioSample(track, group);
                groupFrames = 0;
            }

            p += frame.Length;
        }

        if (groupFrames > 0)
            AddAudioSample(track, group);
        if (!double.IsNaN(track.NextTime))
            track.End = (long)Math.Round(track.NextTime * Clock / track.Timescale);
    }

    private static void AddAudioSample(Track track, (long Time, long Offset, int Size, long Samples, double Nominal) group) =>
        track.Samples.Add(new Sample(group.Time, 0, group.Offset, group.Size, true, track.Entry, (long)Math.Round(group.Nominal)));

    private static int Syncsafe(ReadOnlySpan<byte> b) => (b[0] & 0x7F) << 21 | (b[1] & 0x7F) << 14 | (b[2] & 0x7F) << 7 | (b[3] & 0x7F);

    /// <summary>The MPEG-TS timestamp HLS puts in packed audio's ID3 tag (a PRIV frame), if it is there.</summary>
    private static long? Id3Timestamp(ReadOnlySpan<byte> tag)
    {
        int version = tag[3];
        int at = 10;
        if ((tag[5] & 0x40) != 0 && tag.Length >= 14)
            at += version >= 4 ? Syncsafe(tag[10..]) : 4 + (int)Mp4Read.U32(tag, 10);
        while (at + 10 <= tag.Length && tag[at] != 0)
        {
            int size = version >= 4 ? Syncsafe(tag[(at + 4)..]) : (int)Mp4Read.U32(tag, at + 4);
            int body = at + 10;
            if (size < 0 || body + size > tag.Length)
                break;
            if (tag.Slice(at, 4).SequenceEqual("PRIV"u8))
            {
                var frame = tag.Slice(body, size);
                int nul = frame.IndexOf((byte)0);
                if (nul > 0 && Encoding.ASCII.GetString(frame[..nul]) == TimestampOwner && frame.Length - nul - 1 >= 8)
                    return (long)(Mp4Read.U64(frame, nul + 1) & (Wrap - 1));
            }

            at = body + size;
        }

        return null;
    }

    /// <summary>The tracks read, with their durations worked out from the timestamps.</summary>
    public List<TsOutputTrack> Finish(int scratchSource)
    {
        var result = new List<TsOutputTrack>();
        foreach (var track in _order.Where(t => t.Samples.Count > 0))
        {
            var output = new Mp4OutputTrack
            {
                Handler = track.Handler,
                Timescale = track.Timescale,
                HandlerName = track.Handler == "vide" ? "VideoHandler" : "SoundHandler",
                Width = track.Picture is { } pic ? (uint)Math.Round((double)pic.Width * pic.SarWidth / pic.SarHeight * 65536) : 0,
                Height = track.Picture is { } p ? (uint)p.Height << 16 : 0,
            };
            output.SampleEntries.AddRange(track.Entries);

            var samples = track.Samples;
            for (int i = 0; i < samples.Count; i++)
            {
                var s = samples[i];
                long duration = i + 1 < samples.Count
                    ? samples[i + 1].Time - s.Time
                    : track.Handler == "vide" ? (i > 0 ? s.Time - samples[i - 1].Time : 3000) : s.Nominal;
                if (track.Handler == "soun" && i + 1 < samples.Count && Math.Abs(duration - s.Nominal) <= 1)
                    duration = s.Nominal;
                output.Samples.Add(new Mp4Sample(scratchSource, s.Offset, s.Size, (uint)Math.Clamp(duration, 0, uint.MaxValue),
                    s.CompositionOffset, s.Sync, s.Entry));
            }

            long firstPresentation = samples.Min(s => s.Time + s.CompositionOffset);
            result.Add(new TsOutputTrack(output, (double)firstPresentation / track.Timescale, firstPresentation - samples[0].Time));
        }

        return result;
    }
}
