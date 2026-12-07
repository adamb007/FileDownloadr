using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Hls;
using FileDownloadr.Core.Streams.Mp4;
using FileDownloadr.Core.Tests.Infrastructure;
using static FileDownloadr.Core.Tests.Streams.Remux.Fmp4Builder;

namespace FileDownloadr.Core.Tests.Streams.Remux;

public sealed class StreamRemuxerTests : IDisposable
{
    private readonly TestDirectory _dir = new();
    private int _files;

    public void Dispose() => _dir.Dispose();

    private string Output => _dir.Combine("output.mp4");

    private string Save(byte[] data)
    {
        string path = _dir.Combine($"{++_files}.seg");
        File.WriteAllBytes(path, data);
        return path;
    }

    private static SavedStream Download(params SavedTrack[] tracks) => new(tracks, 0, false);

    /// <summary>A track's segments, each fragment its own segment, all using one init segment.</summary>
    private SavedTrack Saved(StreamTrackKind kind, string initPath, IEnumerable<byte[]> segments) =>
        new(kind, [.. segments.Select((data, i) => new SavedSegment(i, Save(data), initPath, TimeSpan.FromSeconds(1), false))]);

    private sealed class Recorder : IProgress<double>
    {
        public List<double> Reports { get; } = [];

        public void Report(double value) => Reports.Add(value);
    }

    /// <summary>Every sample the output describes has exactly the expected contents and timing.</summary>
    private static void AssertSamples(byte[] file, Mp4Inspector.Track track, IReadOnlyList<Sample> expected, Func<Sample, uint>? duration = null)
    {
        Assert.Equal(expected.Count, track.Samples.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            var actual = track.Samples[i];
            Assert.Equal(expected[i].Data, file.AsSpan((int)actual.Offset, actual.Size).ToArray());
            Assert.Equal(duration?.Invoke(expected[i]) ?? expected[i].Duration, actual.Duration);
            Assert.Equal(expected[i].CompositionOffset, actual.CompositionOffset);
            Assert.Equal(expected[i].Sync, actual.Sync);
        }
    }

    [Fact]
    public async Task SeparateVideoAndAudio_BecomeOneFile_WithEveryFrameCopiedExactly()
    {
        string videoInit = Save(Init(1000, new Track(1, "vide", 90000, VideoEntry())));
        string audioInit = Save(Init(1000, new Track(1, "soun", 48000, AudioEntry()))); // The same track ID, in another file.
        var video = Enumerable.Range(0, 3).Select(k => Samples(10, 400, 3000, seed: k, everyFrameSync: false)
            .Select((s, i) => s with { CompositionOffset = i % 2 == 0 ? 6000 : 0 }).ToList()).ToList();
        var audio = Enumerable.Range(0, 3).Select(k => Samples(15, 64, 1024, seed: 10 + k)).ToList();
        var download = Download(
            Saved(StreamTrackKind.Main, videoInit, video.Select((samples, k) => Segment(new Fragment(1, (ulong)(k * 30000), samples)))),
            Saved(StreamTrackKind.Audio, audioInit, audio.Select((samples, k) => Segment(new Fragment(1, (ulong)(k * 15360), samples)))));
        var progress = new Recorder();

        var container = await StreamRemuxer.RemuxAsync(download, Output, progress);

        Assert.Equal(StreamContainer.Mp4, container);
        byte[] file = await File.ReadAllBytesAsync(Output);
        var mp4 = Mp4Inspector.Read(file);
        Assert.Equal(["ftyp", "moov", "mdat"], mp4.TopLevel); // The header first, so it plays straight away.
        Assert.Equal(1000u, mp4.MovieTimescale);
        Assert.Equal(1000, mp4.MovieDuration);
        Assert.Equal(3u, mp4.NextTrackId);

        var (v, a) = (mp4.Tracks[0], mp4.Tracks[1]);
        Assert.Equal((1u, "vide", 90000u, 90000L, 1000L), (v.Id, v.Handler, v.Timescale, v.MediaDuration, v.Duration));
        Assert.Equal((2u, "soun", 48000u, 46080L, 960L), (a.Id, a.Handler, a.Timescale, a.MediaDuration, a.Duration));
        Assert.Equal(["avc1"], v.EntryTypes);
        Assert.Equal(["mp4a"], a.EntryTypes);
        Assert.Equal(VideoEntry(), v.Entries[0]);
        Assert.Equal(1280u << 16, v.Width);
        Assert.Equal((ushort)0x15C7, v.Language);
        Assert.Equal((3u, (short)0), (v.Flags, v.AlternateGroup));
        Assert.Equal((3u, (short)1), (a.Flags, a.AlternateGroup));
        Assert.Empty(v.Edits);
        AssertSamples(file, v, [.. video.SelectMany(s => s)]);
        AssertSamples(file, a, [.. audio.SelectMany(s => s)]);

        // Interleaved by time: each run of one track's data starts no earlier than the run before it.
        var runs = mp4.Tracks.SelectMany(t => t.Samples.Select((s, i) => (s.Offset, Track: t, Time: (double)t.Samples.Take(i).Sum(x => (long)x.Duration) / t.Timescale)))
            .OrderBy(s => s.Offset).ToList();
        var starts = runs.Where((s, i) => i == 0 || runs[i - 1].Track != s.Track).Select(s => s.Time).ToList();
        Assert.Equal(5, starts.Count); // Video 0, audio 0 and 0.32, video 0.33, audio 0.64, video 0.67 seconds.
        Assert.Equal(starts.Order(), starts);

        Assert.Equal(1.0, progress.Reports[^1]);
    }

    [Theory]
    [InlineData(false)] // Sizes and durations in the track fragment header; a fragment's data follows the one before.
    [InlineData(true)] // Sizes and durations from the init segment.
    public async Task OneInitWithBothTracks_AndValuesLeftToDefaults_AreRead(bool fromInit)
    {
        var style = fromInit ? Style.TrexDefaults : Style.ImplicitBaseWithDefaults;
        string init = Save(Init(600,
            new Track(1, "vide", 30, VideoEntry()) { TrexDuration = 1, TrexSize = 300 },
            new Track(2, "soun", 48000, AudioEntry()) { TrexDuration = 1024, TrexSize = 50 }));
        var video = Enumerable.Range(0, 2).Select(k => Samples(6, 300, 1, seed: k)).ToList();
        var audio = Enumerable.Range(0, 2).Select(k => Samples(9, 50, 1024, seed: 20 + k)).ToList();
        var segments = Enumerable.Range(0, 2).Select(k => Segment(style,
            new Fragment(1, (ulong)(k * 6), video[k]), new Fragment(2, (ulong)(k * 9 * 1024), audio[k])));

        await StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, init, segments)), Output);

        byte[] file = await File.ReadAllBytesAsync(Output);
        var mp4 = Mp4Inspector.Read(file);
        Assert.Equal(600u, mp4.MovieTimescale);
        Assert.Equal(["vide", "soun"], mp4.Tracks.Select(t => t.Handler));
        AssertSamples(file, mp4.Tracks[0], [.. video.SelectMany(s => s)]);
        AssertSamples(file, mp4.Tracks[1], [.. audio.SelectMany(s => s)]);
    }

    [Fact]
    public async Task ANewInitAfterADiscontinuity_AddsItsCodecDescription_AndKeepsTheTiming()
    {
        string main = Save(Init(1000, new Track(1, "vide", 90000, VideoEntry(0x64))));
        string advert = Save(Init(1000, new Track(7, "vide", 30000, VideoEntry(0x4D)))); // Another profile and timescale.
        string mainAgain = Save(Init(1000, new Track(1, "vide", 90000, VideoEntry(0x64)))); // Another file, same codec.
        var parts = Enumerable.Range(0, 3).Select(k => Samples(5, 200, k == 1 ? 1000u : 3000u, seed: k)).ToList();
        var download = Download(new SavedTrack(StreamTrackKind.Main,
        [
            new SavedSegment(0, Save(Segment(new Fragment(1, 0, parts[0]))), main, TimeSpan.FromSeconds(1), false),
            new SavedSegment(1, Save(Segment(new Fragment(7, 0, parts[1]))), advert, TimeSpan.FromSeconds(1), true),
            new SavedSegment(2, Save(Segment(new Fragment(1, 15000, parts[2]))), mainAgain, TimeSpan.FromSeconds(1), true),
        ]));

        await StreamRemuxer.RemuxAsync(download, Output);

        byte[] file = await File.ReadAllBytesAsync(Output);
        var track = Assert.Single(Mp4Inspector.Read(file).Tracks);
        Assert.Equal([VideoEntry(0x64), VideoEntry(0x4D)], track.Entries);
        Assert.Equal(Enumerable.Repeat(1, 5).Concat(Enumerable.Repeat(2, 5)).Concat(Enumerable.Repeat(1, 5)), track.Samples.Select(s => s.Description));
        Assert.Equal(90000u, track.Timescale);
        AssertSamples(file, track, [.. parts.SelectMany(s => s)], s => 3000); // 1000 at 30000 is 3000 at 90000.
        Assert.Equal(45000, track.MediaDuration);
    }

    [Fact]
    public async Task EditLists_AreKept_AndATrackThatStartsLaterWaits()
    {
        string videoInit = Save(Init(1000, new Track(1, "vide", 90000, VideoEntry())));
        string audioInit = Save(Init(1000, new Track(1, "soun", 48000, AudioEntry()) { Edits = [(0, 2048)] })); // Skip the encoder's priming.
        var video = Samples(30, 100, 3000, seed: 1);
        var audio = Samples(50, 40, 1024, seed: 2);
        var download = Download(
            Saved(StreamTrackKind.Main, videoInit, [Segment(new Fragment(1, 9000 + 900000, video))]), // Starts 0.1 s after the audio.
            Saved(StreamTrackKind.Audio, audioInit, [Segment(new Fragment(1, 480000, audio))]));

        await StreamRemuxer.RemuxAsync(download, Output);

        var mp4 = Mp4Inspector.Read(await File.ReadAllBytesAsync(Output));
        Assert.Equal([(100L, -1L), (1000L, 0L)], mp4.Tracks[0].Edits);
        Assert.Equal([(Mp4Writer.Rescale(50 * 1024 - 2048, 48000, 1000), 2048L)], mp4.Tracks[1].Edits);
        Assert.Equal(1100, mp4.Tracks[0].Duration);
    }

    [Fact]
    public async Task NegativeCompositionOffsets_AreKept()
    {
        string init = Save(Init(1000, new Track(1, "vide", 90000, VideoEntry())));
        var samples = Samples(8, 100, 3000, seed: 3).Select((s, i) => s with { CompositionOffset = i % 3 == 1 ? -3000 : 3000 }).ToList();

        await StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, init, [Segment(new Fragment(1, 0, samples))])), Output);

        byte[] file = await File.ReadAllBytesAsync(Output);
        AssertSamples(file, Mp4Inspector.Read(file).Tracks[0], samples);
    }

    [Fact]
    public async Task LargeFiles_Use64BitOffsets()
    {
        string init = Save(Init(1000, new Track(1, "vide", 90000, VideoEntry()), new Track(2, "soun", 48000, AudioEntry())));
        var video = Samples(12, 500, 3000, seed: 4, everyFrameSync: false);
        var audio = Samples(20, 30, 1024, seed: 5);

        await StreamRemuxer.RemuxAsync(
            Download(Saved(StreamTrackKind.Main, init, [Segment(new Fragment(1, 0, video), new Fragment(2, 0, audio))])),
            Output, null, alwaysLarge: true, CancellationToken.None);

        byte[] file = await File.ReadAllBytesAsync(Output);
        var mp4 = Mp4Inspector.Read(file);
        AssertSamples(file, mp4.Tracks[0], video);
        AssertSamples(file, mp4.Tracks[1], audio);
        int mdat = file.AsSpan().IndexOf("mdat"u8) - 4;
        Assert.Equal(1u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(mdat))); // A 64-bit size follows.
    }

    [Fact]
    public async Task OnlyAudioAndVideo_AreKept()
    {
        string init = Save(Init(1000, new Track(1, "vide", 90000, VideoEntry()), new Track(2, "subt", 1000, Streams.Mp4.Box("wvtt", new byte[8]))));
        var video = Samples(4, 100, 3000, seed: 6);
        var captions = Samples(2, 20, 500, seed: 7);

        await StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, init, [Segment(new Fragment(1, 0, video), new Fragment(2, 0, captions))])), Output);

        Assert.Equal(["vide"], Mp4Inspector.Read(await File.ReadAllBytesAsync(Output)).Tracks.Select(t => t.Handler));
    }

    [Fact]
    public async Task AProtectedInitSegment_IsRefusedAgain_AndNothingIsWritten()
    {
        string init = Save(Streams.Mp4.Init(Streams.Mp4.Track(Streams.Mp4.VideoEntry("encv", Streams.Mp4.Sinf("avc1")))));

        await Assert.ThrowsAsync<ContentProtectedException>(() =>
            StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, init, [Segment(new Fragment(1, 0, Samples(2, 10, 1, 1)))])), Output));

        Assert.False(File.Exists(Output));
    }

    [Fact]
    public async Task AProtectedMediaSegment_IsRefusedAgain()
    {
        string init = Save(Init(1000, new Track(1, "vide", 90000, VideoEntry())));
        byte[] segment = [.. Segment(new Fragment(1, 0, Samples(2, 10, 3000, 1))), .. Streams.Mp4.Pssh(Streams.Mp4.Widevine)];

        await Assert.ThrowsAsync<ContentProtectedException>(() =>
            StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, init, [segment])), Output));

        Assert.False(File.Exists(Output));
    }

    [Fact]
    public async Task ASegmentWithNoAudioOrVideo_SaysSo()
    {
        var download = Download(new SavedTrack(StreamTrackKind.Main,
            [new SavedSegment(0, Save(Ts.Segment(Ts.Pat(), Ts.ClearPmt(), Ts.Media(Ts.VideoPid))), null, TimeSpan.FromSeconds(6), false)]));

        var error = await Assert.ThrowsAsync<StreamFormatException>(() => StreamRemuxer.RemuxAsync(download, Output));

        Assert.Equal("The stream couldn't be saved: it has no audio or video.", error.Message);
    }

    [Fact]
    public void StreamsThatNeedWebMOrMkv_CanBeSaved_ExceptDolbyVisionOutsideMp4()
    {
        var url = new Uri("https://cdn.example.com/video.m3u8");

        StreamRemuxer.EnsureCanSave(new HlsStreamPlan { Playlist = url, Container = StreamContainer.Mp4 });
        StreamRemuxer.EnsureCanSave(new HlsStreamPlan { Playlist = url, Container = StreamContainer.WebM });
        StreamRemuxer.EnsureCanSave(StreamContainer.Mkv, ["avc1.640028", "opus"]);
        StreamRemuxer.EnsureCanSave(StreamContainer.Mp4, ["dvh1.05.06", "ec-3"]);
        var error = Assert.Throws<StreamFormatException>(() => StreamRemuxer.EnsureCanSave(StreamContainer.Mkv, ["dvh1.05.06", "opus"]));

        Assert.Equal("The stream couldn't be saved: its codecs (dvh1.05.06, opus) need an MKV file, which can't hold Dolby Vision.", error.Message);
        Assert.False(StreamRemuxer.CanSave(StreamContainer.Mkv, ["dvh1.05.06", "opus"]));
        Assert.True(StreamRemuxer.CanSave(StreamContainer.WebM, ["vp09.00.40.08", "opus"]));
    }

    [Fact]
    public async Task ACodecThatCantBeCarriedOverToWebMOrMkv_IsRefusedWithAReason()
    {
        string noOpusConfig = Save(Init(1000, new Track(1, "vide", 90000, Streams.Mp4.Box("vp09", new byte[78])), new Track(2, "soun", 48000, AudioEntry("Opus"))));
        string mpeg4Visual = Save(Init(1000, new Track(1, "vide", 90000, Streams.Mp4.Box("mp4v", new byte[78]))));
        byte[] segment = Segment(new Fragment(1, 0, Samples(2, 10, 3000, 1)), new Fragment(2, 0, Samples(2, 10, 960, 2)));

        var error = await Assert.ThrowsAsync<StreamFormatException>(() => StreamRemuxer.RemuxAsync(
            Download(Saved(StreamTrackKind.Main, noOpusConfig, [segment])), Output));
        var unknown = await Assert.ThrowsAsync<StreamFormatException>(() => StreamRemuxer.RemuxAsync(
            Download(Saved(StreamTrackKind.Main, mpeg4Visual, [Segment(new Fragment(1, 0, Samples(2, 10, 3000, 1)))])), Output));

        Assert.Contains("has no \"dOps\" box", error.Message);
        Assert.Equal("The stream couldn't be saved: its codec (mp4v) can't be saved in a WebM or MKV file.", unknown.Message);
        Assert.False(File.Exists(Output));
    }

    [Fact]
    public async Task ADamagedSegment_SaysSo()
    {
        string init = Save(Init(1000, new Track(1, "vide", 90000, VideoEntry())));
        byte[] whole = Segment(new Fragment(1, 0, Samples(5, 100, 3000, 1)));
        byte[] lying = [.. whole];
        int trun = lying.AsSpan().IndexOf("trun"u8);
        lying[trun + 11] = 9; // Says 9 samples, but has data for 5.

        // A file cut short fails the protection check first, which refuses what it can't read (rule 1).
        var cutShort = await Assert.ThrowsAsync<ContentProtectedException>(() =>
            StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, init, [whole[..^20]])), Output));
        Assert.Equal(ProtectionStatus.Uncertain, cutShort.Check.Status);
        var error = await Assert.ThrowsAsync<StreamFormatException>(() =>
            StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, init, [lying])), Output));
        await Assert.ThrowsAsync<ContentProtectedException>(() =>
            StreamRemuxer.RemuxAsync(Download(Saved(StreamTrackKind.Main, Save(Init(1000, new Track(1, "vide", 90000, VideoEntry()))[..^40]), [whole])), Output));

        Assert.StartsWith("The stream couldn't be saved: ", error.Message);
    }
}
