using System.Globalization;
using FileDownloadr.App.Services;
using FileDownloadr.App.Tests.Infrastructure;
using FileDownloadr.App.ViewModels;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Subtitles;
using FileDownloadr.Core.Tests.Infrastructure;
using FileDownloadr.Core.Tests.Streams.Remux;

namespace FileDownloadr.App.Tests;

/// <summary>Stream links (HLS) in the app: choosing a quality, recording live streams, and what the list shows.</summary>
public class StreamTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Link(string path) => FakeStreamServer.Url(path).ToString();

    private static AppHarness WithShow(out string master)
    {
        var h = new AppHarness([]);
        h.Engine.Streams.Add("/films/show/master.m3u8", SampleStream.Master(
            (360, 800_000, SampleStream.H264Aac), (1080, 5_000_000, SampleStream.H264Aac), (720, 2_500_000, SampleStream.H264Aac)));
        SampleStream.Serve(h.Engine.Streams, "/films/show/720p/", 3);
        master = Link("/films/show/master.m3u8");
        return h;
    }

    [Fact]
    public async Task AStreamLink_ShowsItsQualities_AndTheOneChosenIsSavedAsAnMp4()
    {
        using var h = WithShow(out string master);
        var vm = await h.LoadViewModelAsync();
        List<string>? labels = null;
        bool couldEdit = true, couldAdd = false;
        h.Dialogs.OnAddDownload = async add =>
        {
            add.Url = master;
            var adding = add.AddCommand.ExecuteAsync(null);
            await Wait.UntilAsync(() => add.IsChoosingQuality);
            labels = [.. add.Qualities.Select(q => q.Label)];
            (couldEdit, couldAdd) = (add.CanEdit, add.AddCommand.CanExecute(null));
            add.SelectedQuality = add.Qualities.Single(q => q.Variant.Height == 720);
            await add.AddCommand.ExecuteAsync(null);
            await adding;
        };

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        Assert.Equal(["1080p · ", "720p · ", "360p · "], labels!.Select(l => l[..(l.IndexOf('·') + 2)]));
        Assert.False(couldEdit); // The link and options are fixed while a quality is chosen for them...
        Assert.True(couldAdd); // ...and Add adds it.
        var row = vm.CompletedDownloads[0];
        Assert.Equal("show.mp4", row.Name);
        string path = Path.Combine(h.Engine.DownloadDirectory, "show.mp4");
        Assert.Equal(path, row.Item.FinalPath);
        Assert.Equal("ftyp"u8.ToArray(), (await File.ReadAllBytesAsync(path, Ct))[4..8]);
        Assert.DoesNotContain("/films/show/1080p/index.m3u8", h.Engine.Streams.Requested);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task CancellingWhileChoosingAQuality_AddsNothing()
    {
        using var h = WithShow(out string master);
        var vm = await h.LoadViewModelAsync();
        AddDownloadViewModel? dialog = null;
        bool closed = false;
        h.Dialogs.OnAddDownload = async add =>
        {
            dialog = add;
            add.CloseRequested += (_, _) => closed = true;
            add.Url = master;
            var adding = add.AddCommand.ExecuteAsync(null);
            await Wait.UntilAsync(() => add.IsChoosingQuality);
            add.CancelCommand.Execute(null);
            await adding;
        };

        await vm.AddCommand.ExecuteAsync(null);

        Assert.True(closed);
        Assert.Null(dialog!.Added);
        Assert.Null(dialog.Error);
        Assert.False(dialog.IsChoosingQuality);
        Assert.Empty(vm.CurrentDownloads);
        Assert.Empty(await h.Engine.OpenStore().LoadAllAsync(Ct));
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task AProtectedStream_IsRefused_InTheDialog()
    {
        using var h = new AppHarness([]);
        h.Engine.Streams.Add("/drm/index.m3u8",
            "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"skd://key\",KEYFORMAT=\"com.apple.streamingkeydelivery\"\n#EXTINF:1,\n0.ts\n#EXT-X-ENDLIST\n");
        var vm = await h.LoadViewModelAsync();
        AddDownloadViewModel? dialog = null;
        h.Dialogs.OnAddDownload = async add =>
        {
            dialog = add;
            add.Url = Link("/drm/index.m3u8");
            await add.AddCommand.ExecuteAsync(null);
        };

        await vm.AddCommand.ExecuteAsync(null);

        Assert.Equal("This stream is DRM-protected and can't be downloaded.", dialog!.Error);
        Assert.Empty(vm.CurrentDownloads);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task ALiveRecording_ShowsAsRecording_AndIsSavedWhenStopped()
    {
        using var h = new AppHarness([]);
        int reloads = -1;
        h.Engine.Streams.Add("/live/news/index.m3u8", () =>
            SampleStream.Playlist(Enumerable.Range(Interlocked.Increment(ref reloads), 3), ended: false));
        SampleStream.AddSegments(h.Engine.Streams, "/live/news/", 300);
        var vm = await h.LoadViewModelAsync();
        h.Dialogs.OnAddDownload = async add =>
        {
            add.Url = Link("/live/news/index.m3u8");
            await add.AddCommand.ExecuteAsync(null);
        };

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CurrentDownloads is [{ StatusText: "Recording", Item.DownloadedBytes: > 0 }]);
        var row = vm.CurrentDownloads[0];
        vm.SelectedCurrent = row;
        var (detail, indeterminate, menu, toolbar) = (row.Detail, row.IsIndeterminate, row.IsLive, vm.CanStopRecordingSelected);
        await vm.StopRecordingSelectedCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        Assert.Equal("Recording live. Stop recording to save it.", detail);
        Assert.True(indeterminate); // A recording has no end to measure against.
        Assert.True(menu);
        Assert.True(toolbar);
        var done = vm.CompletedDownloads[0];
        Assert.Equal("news.mp4", done.Name);
        Assert.True(File.Exists(done.Item.FinalPath));
        Assert.False(done.CanStopRecording);
        Assert.False(vm.CanStopRecordingSelected);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task KeepingAStreamsOwnFormat_IsSavedInSettings_AndUsedForStreamsAddedAfter()
    {
        using var h = new AppHarness([]);
        SampleStream.Serve(h.Engine.Streams, "/news/", 3);
        h.Dialogs.OnSettings = settings =>
        {
            Assert.True(settings.RemuxStreams); // The usual choice.
            settings.KeepStreamFormat = true;
            settings.RemuxStreams = false; // Unticking a radio button on its own changes nothing.
            Assert.Equal(StreamOutput.Original, settings.StreamOutput);
            return settings.Validate();
        };
        var vm = await h.LoadViewModelAsync();
        await vm.SettingsCommand.ExecuteAsync(null);
        h.Dialogs.OnAddDownload = async add =>
        {
            add.Url = Link("/news/index.m3u8");
            await add.AddCommand.ExecuteAsync(null);
        };

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        Assert.Contains("\"streamOutput\": \"original\"", await File.ReadAllTextAsync(h.SettingsPath, Ct));
        var done = vm.CompletedDownloads[0];
        Assert.Equal("news.ts", done.Name);
        byte[] expected = [.. Enumerable.Range(0, 3).SelectMany(SampleStream.Segment)];
        Assert.Equal(expected, await File.ReadAllBytesAsync(done.Item.FinalPath!, Ct));
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task SavingSubtitles_IsSavedInSettings_AndUsedForStreamsAddedAfter()
    {
        using var h = new AppHarness([]);
        h.Engine.Streams.Add("/film/master.m3u8",
            "#EXTM3U\n#EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID=\"s\",NAME=\"English\",LANGUAGE=\"en\",URI=\"en.m3u8\"\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360,CODECS=\"avc1.42c00d,mp4a.40.2\",SUBTITLES=\"s\"\n360p/index.m3u8\n");
        SampleStream.Serve(h.Engine.Streams, "/film/360p/", 2);
        h.Engine.Streams.Add("/film/en.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:0.4,\nen.vtt\n#EXT-X-ENDLIST\n");
        h.Engine.Streams.Add("/film/en.vtt", "WEBVTT\n\n00:00:00.100 --> 00:00:00.300\nHello\n");
        h.Dialogs.OnSettings = settings =>
        {
            Assert.True(settings.NoSubtitles); // Not saved unless asked.
            settings.SubtitlesAsSent = true;
            settings.NoSubtitles = false;
            Assert.Equal(SubtitleOutput.AsSent, settings.Subtitles);
            return settings.Validate();
        };
        var vm = await h.LoadViewModelAsync();
        await vm.SettingsCommand.ExecuteAsync(null);
        h.Dialogs.OnAddDownload = async add =>
        {
            add.Url = Link("/film/master.m3u8");
            await add.AddCommand.ExecuteAsync(null);
        };

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        Assert.Contains("\"subtitles\": \"asSent\"", await File.ReadAllTextAsync(h.SettingsPath, Ct));
        string video = vm.CompletedDownloads[0].Item.FinalPath!;
        Assert.Equal("film.mp4", Path.GetFileName(video));
        string subtitles = Path.ChangeExtension(video, ".en.vtt");
        Assert.Equal("WEBVTT\n\n00:00:00.100 --> 00:00:00.300\nHello\n", await File.ReadAllTextAsync(subtitles, Ct));
        await vm.ShutdownAsync();
    }

    [Theory]
    [InlineData("\"original\"", StreamOutput.Original)]
    [InlineData("\"remux\"", StreamOutput.Remux)]
    [InlineData("7", StreamOutput.Remux)]
    public void AHandEditedStreamChoice_IsReadOrIgnored(string value, StreamOutput expected)
    {
        using var dir = new TestDirectory();
        string path = dir.Combine("settings.json");
        File.WriteAllText(path, $"{{ \"streamOutput\": {value} }}");
        Assert.Equal(expected, new SettingsStore(path).Load().StreamOutput);
    }

    [Fact]
    public void QualityLabels_SayThePictureAndBitRate_AndTheCodecWhenThereIsAChoice()
    {
        using var _ = new InvariantCulture();
        StreamQuality Variant(int? height, long bandwidth, string codecs, double? fps = null) => new()
        {
            Height = height,
            Width = height * 16 / 9,
            Bandwidth = bandwidth,
            FrameRate = fps,
            Codecs = codecs.Split(','),
        };

        var labels = QualityChoice.For(
        [
            Variant(2160, 16_000_000, "hvc1.2.4.L153.B0,mp4a.40.2"),
            Variant(2160, 18_000_000, "vp09.02.51.10,opus"),
            Variant(1080, 6_000_000, "avc1.640028,mp4a.40.2", fps: 59.94),
            Variant(1080, 6_000_000, "avc1.640028,ec-3", fps: 59.94), // The same picture with other audio: listed once.
            Variant(720, 2_400_000, "avc1.4d401f,mp4a.40.2"),
            Variant(null, 128_000, "mp4a.40.2"),
        ]).Select(q => q.Label);

        Assert.Equal(
            ["2160p · 16.0 Mbit/s · HEVC", "2160p · 18.0 Mbit/s · VP9", "1080p60 · 6.0 Mbit/s · H.264", "720p · 2.4 Mbit/s · H.264",
                "Audio only · 128 kbit/s"],
            labels);
        Assert.Equal(["720p · 2.4 Mbit/s"], QualityChoice.For([Variant(720, 2_400_000, "avc1.4d401f,mp4a.40.2")]).Select(q => q.Label));
        Assert.Equal(["360p · 500 kbit/s · H.264", "360p · 400 kbit/s · VP8"], QualityChoice.For(
            [Variant(360, 500_000, "avc1.42c01e,mp4a.40.2"), Variant(360, 400_000, "vp8,vorbis")]).Select(q => q.Label));
    }

    [Fact]
    public void StreamRows_SayWhatTheStreamIsDoing()
    {
        using var _ = new InvariantCulture();
        using var h = new AppHarness([]);
        var vm = h.CreateViewModel();
        var item = new Core.Queue.DownloadItem
        {
            Id = Guid.NewGuid(),
            Url = new Uri("https://media.example.test/show/master.m3u8"),
            FileName = "show.mp4",
            DestinationDirectory = h.Engine.DownloadDirectory,
            Status = DownloadStatus.Downloading,
            SupportsResume = true,
            DownloadedBytes = 50 * 1024 * 1024,
            TotalBytes = 200 * 1024 * 1024,
            BytesPerSecond = 2 * 1024 * 1024,
            Stream = new Core.Queue.StreamDetails { Height = 1080, Stage = StreamStage.Downloading },
        };
        var row = new DownloadViewModel(item, vm);

        Assert.Equal(("Downloading", "Stream · 1080p · media.example.test", "50.0 MB of ~200.0 MB", "25.0%"),
            (row.StatusText, row.Detail, row.SizeText, row.PercentText));
        Assert.False(row.IsLive);

        row.Update(item with { TotalBytes = 50 * 1024 * 1024, BytesPerSecond = 0, Stream = item.Stream with { Stage = StreamStage.Joining, JoinedFraction = 0.4 } });
        Assert.Equal(("Joining", "Joining the pieces into one file", "50.0 MB", "40.0%", ""),
            (row.StatusText, row.Detail, row.SizeText, row.PercentText, row.SpeedText));
        row.Update(row.Item with { Stream = row.Item.Stream! with { Output = StreamOutput.Original } });
        Assert.Equal("Joining the pieces as they were sent", row.Detail);

        row.Update(item with { Status = DownloadStatus.Paused, TotalBytes = null, Stream = new Core.Queue.StreamDetails { Height = 720, FrameRate = 50, IsLive = true } });
        Assert.Equal(("Paused", "50.0 MB"), (row.StatusText, row.SizeText));
        Assert.StartsWith("Live stream, paused", row.Detail, StringComparison.Ordinal);
        Assert.True(row.CanStopRecording);

        row.Update(row.Item with { Status = DownloadStatus.Downloading, Stream = row.Item.Stream! with { Stage = StreamStage.Recording } });
        Assert.Equal(("Recording", "Recording live (720p50). Stop recording to save it."), (row.StatusText, row.Detail));

        row.Update(row.Item with { Stream = row.Item.Stream! with { RecordingStopped = true } });
        Assert.Equal("Stopping the recording, to save what has been recorded", row.Detail);
        Assert.False(row.CanStopRecording);
        Assert.False(row.StopRecordingCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(1080, null, false, "1080p")]
    [InlineData(1080, 29.97, false, "1080p")]
    [InlineData(720, 59.94, false, "720p60")]
    [InlineData(null, null, true, "Audio only")]
    [InlineData(null, null, false, null)]
    public void StreamQuality(int? height, double? fps, bool audioOnly, string? expected)
    {
        using var _ = new InvariantCulture();
        Assert.Equal(expected, Format.StreamQuality(height, fps, audioOnly));
    }

    [Theory]
    [InlineData(800_000, "800 kbit/s")]
    [InlineData(5_000_000, "5.0 Mbit/s")]
    [InlineData(500, "1 kbit/s")]
    public void BitRate(long bits, string expected)
    {
        using var _ = new InvariantCulture();
        Assert.Equal(expected, Format.BitRate(bits));
    }
}
