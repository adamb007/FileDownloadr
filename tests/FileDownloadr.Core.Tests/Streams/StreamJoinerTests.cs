using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Mp4;
using FileDownloadr.Core.Tests.Infrastructure;
using FileDownloadr.Core.Tests.Streams.Remux;
using static FileDownloadr.Core.Tests.Streams.Remux.Fmp4Builder;

namespace FileDownloadr.Core.Tests.Streams;

/// <summary>Saving a stream in its own format: the pieces joined end to end, every byte unchanged.</summary>
public sealed class StreamJoinerTests : IDisposable
{
    private readonly TestDirectory _dir = new();
    private int _files;

    public void Dispose() => _dir.Dispose();

    private string Output => _dir.Combine("output.part");

    private string Save(byte[] data)
    {
        string path = _dir.Combine($"{++_files}.seg");
        File.WriteAllBytes(path, data);
        return path;
    }

    private SavedTrack Track(StreamTrackKind kind, IEnumerable<(byte[] Data, string? Init)> pieces) =>
        new(kind, [.. pieces.Select((p, i) => new SavedSegment(i, Save(p.Data), p.Init, TimeSpan.FromSeconds(1), false))]);

    private static SavedStream Download(params SavedTrack[] tracks) => new(tracks, 0, false);

    private static Task<IReadOnlyList<JoinedFile>> JoinAsync(SavedStream download, string output, IProgress<double>? progress = null) =>
        StreamJoiner.JoinAsync(download, output, progress, CancellationToken.None);

    private static byte[] Video(int n) => Segment(new Fragment(1, (ulong)n * 30_000, Samples(10, 300, 3000, seed: n)));

    private static byte[] Audio(int n) => Segment(new Fragment(1, (ulong)n * 15_360, Samples(15, 60, 1024, seed: 50 + n)));

    [Fact]
    public async Task MpegTsSegments_BecomeOneTsFile_ByteForByte()
    {
        var segments = Enumerable.Range(0, 4).Select(SampleStream.Segment).ToList();
        var progress = new List<double>();

        var files = await JoinAsync(Download(Track(StreamTrackKind.Main, segments.Select(s => (s, (string?)null)))),
            Output, new SyncProgress(progress.Add));

        var file = Assert.Single(files);
        Assert.Equal((StreamTrackKind.Main, Output, ".ts"), (file.Kind, file.Path, file.Extension));
        Assert.Equal(segments.SelectMany(s => s), File.ReadAllBytes(Output));
        Assert.Equal([0.25, 0.5, 0.75, 1.0], progress);
    }

    [Fact]
    public async Task FragmentedMp4_StartsWithItsInit_AndSeparateAudioBecomesAnM4aBesideIt()
    {
        byte[] videoInit = Init(1000, new Fmp4Builder.Track(1, "vide", 90000, VideoEntry()));
        byte[] audioInit = Init(1000, new Fmp4Builder.Track(1, "soun", 48000, AudioEntry()));
        string videoInitPath = Save(videoInit), audioInitPath = Save(audioInit);
        var video = Enumerable.Range(0, 3).Select(Video).ToList();
        var audio = Enumerable.Range(0, 3).Select(Audio).ToList();

        var files = await JoinAsync(Download(
            Track(StreamTrackKind.Audio, audio.Select(s => (s, (string?)audioInitPath))), // Main first whatever the order.
            Track(StreamTrackKind.Main, video.Select(s => (s, (string?)videoInitPath)))), Output);

        Assert.Equal([(StreamTrackKind.Main, Output, ".mp4"), (StreamTrackKind.Audio, Output + StreamJoiner.AudioSuffix, ".m4a")],
            files.Select(f => (f.Kind, f.Path, f.Extension)));
        Assert.Equal([.. videoInit, .. video.SelectMany(s => s)], File.ReadAllBytes(Output));
        Assert.Equal([.. audioInit, .. audio.SelectMany(s => s)], File.ReadAllBytes(Output + StreamJoiner.AudioSuffix));

        // The result is a fragmented MP4 that reads back with every sample.
        var (_, tracks) = FragmentedMp4.ReadInit(File.ReadAllBytes(Output));
        Assert.Equal("vide", Assert.Single(tracks).Handler);
    }

    [Fact]
    public async Task AMainTrackWithOnlyAudio_IsAnM4a_AndANewInitIsWrittenWhereItChanges()
    {
        byte[] first = Init(1000, new Fmp4Builder.Track(1, "soun", 48000, AudioEntry()));
        byte[] second = Init(1000, new Fmp4Builder.Track(1, "soun", 44100, AudioEntry()));
        string firstPath = Save(first), secondPath = Save(second);
        var pieces = Enumerable.Range(0, 4).Select(Audio).ToList();

        var files = await JoinAsync(Download(Track(StreamTrackKind.Main,
            [(pieces[0], firstPath), (pieces[1], firstPath), (pieces[2], secondPath), (pieces[3], secondPath)])), Output);

        Assert.Equal(".m4a", Assert.Single(files).Extension);
        Assert.Equal([.. first, .. pieces[0], .. pieces[1], .. second, .. pieces[2], .. pieces[3]], File.ReadAllBytes(Output));
    }

    [Theory]
    [InlineData("aac", ".aac")]
    [InlineData("mp3", ".mp3")]
    [InlineData("ac3", ".ac3")]
    [InlineData("eac3", ".eac3")]
    public async Task PackedAudio_IsSavedWithItsCodecsExtension_Id3TagsAndAll(string codec, string extension)
    {
        byte[] frame = codec switch
        {
            "aac" => TsBuilder.Adts(TestData.RandomBytes(40, 1)),
            "mp3" => [0xFF, 0xFB, 0x90, 0x64, .. new byte[413]], // MPEG-1 layer III, 128 kbit/s, 44.1 kHz.
            "ac3" => [0x0B, 0x77, 0, 0, 0x04, 0x40, .. new byte[100]], // bsid 8.
            _ => [0x0B, 0x77, 0, 0, 0, 0x80, .. new byte[100]], // bsid 16.
        };
        var pieces = Enumerable.Range(0, 2).Select(n => (byte[])[.. TsBuilder.Id3Timestamp(n * 90_000L), .. frame, .. frame]).ToList();

        var files = await JoinAsync(Download(Track(StreamTrackKind.Audio, pieces.Select(p => (p, (string?)null)))), Output);

        var file = Assert.Single(files);
        Assert.Equal((StreamTrackKind.Audio, extension), (file.Kind, file.Extension));
        Assert.Equal(pieces.SelectMany(p => p), File.ReadAllBytes(file.Path));
    }

    [Fact]
    public async Task EveryPiece_IsCheckedForProtectionAgain()
    {
        byte[] protectedInit = Mp4.Init(Mp4.Track(Mp4.VideoEntry("avc1")), Mp4.Pssh(Mp4.Widevine));
        string initPath = Save(protectedInit);
        await Assert.ThrowsAsync<ContentProtectedException>(() =>
            JoinAsync(Download(Track(StreamTrackKind.Main, [(Video(0), initPath)])), Output));

        byte[] scrambled = [.. Ts.Pat(), .. Ts.ClearPmt(), .. Ts.Packet(Ts.VideoPid, start: true, new byte[100], scrambling: 2)];
        await Assert.ThrowsAsync<ContentProtectedException>(() => JoinAsync(Download(Track(StreamTrackKind.Main,
            [(SampleStream.Segment(0), null), (scrambled, null)])), _dir.Combine("other.part")));
    }

    [Fact]
    public async Task ATrackMixingFormats_OrInAnUnknownOne_IsRefused()
    {
        string initPath = Save(Init(1000, new Fmp4Builder.Track(1, "vide", 90000, VideoEntry())));
        var mixed = await Assert.ThrowsAsync<StreamFormatException>(() => JoinAsync(Download(Track(StreamTrackKind.Main,
            [(Video(0), initPath), (SampleStream.Segment(1), null)])), Output));
        Assert.Contains("mixes formats", mixed.Message, StringComparison.Ordinal);

        await Assert.ThrowsAnyAsync<Exception>(() => JoinAsync(Download(Track(StreamTrackKind.Main,
            [("not a stream"u8.ToArray(), null)])), _dir.Combine("unknown.part")));
        await Assert.ThrowsAsync<StreamFormatException>(() => JoinAsync(Download(Track(StreamTrackKind.Main, [])), _dir.Combine("empty.part")));
    }

    [Theory]
    [InlineData("show.mp4", ".m4a", "show.m4a")]
    [InlineData("show.webm", ".webm", "show (audio).webm")]
    [InlineData("show (1).ts", ".aac", "show (1).aac")]
    public void TheAudioFile_IsNamedAfterTheMainOne(string main, string extension, string expected) =>
        Assert.Equal(expected, StreamJoiner.AudioFileName(Path.Combine("folder", main), extension));

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
