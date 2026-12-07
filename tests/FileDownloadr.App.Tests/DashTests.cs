using FileDownloadr.App.Tests.Infrastructure;
using FileDownloadr.App.ViewModels;
using FileDownloadr.Core.Tests.Infrastructure;
using FileDownloadr.Core.Tests.Streams.Dash;
using static FileDownloadr.Core.Tests.Streams.Dash.SampleDash;

namespace FileDownloadr.App.Tests;

/// <summary>DASH links in the app: the same Add dialog, qualities and list as HLS ones.</summary>
public class DashTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Link(string path) => FakeStreamServer.Url(path).ToString();

    [Fact]
    public async Task ADashLink_ShowsItsQualities_AndTheOneChosenIsSavedAsAnMp4()
    {
        using var h = new AppHarness([]);
        Serve(h.Engine.Streams, "/films/show/", 3, ("sd", 360, 800_000, H264), ("fhd", 1080, 5_000_000, H264), ("hd", 720, 2_500_000, H264));
        var vm = await h.LoadViewModelAsync();
        List<string>? labels = null;
        h.Dialogs.OnAddDownload = async add =>
        {
            add.Url = Link("/films/show/manifest.mpd");
            var adding = add.AddCommand.ExecuteAsync(null);
            await Wait.UntilAsync(() => add.IsChoosingQuality);
            labels = [.. add.Qualities.Select(q => q.Label)];
            add.SelectedQuality = add.Qualities.Single(q => q.Variant.Height == 720);
            await add.AddCommand.ExecuteAsync(null);
            await adding;
        };

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        Assert.Equal(["1080p · ", "720p · ", "360p · "], labels!.Select(l => l[..(l.IndexOf('·') + 2)]));
        var row = vm.CompletedDownloads[0];
        Assert.Equal("show.mp4", row.Name);
        string path = Path.Combine(h.Engine.DownloadDirectory, "show.mp4");
        Assert.Equal(path, row.Item.FinalPath);
        Assert.Equal("ftyp"u8.ToArray(), (await File.ReadAllBytesAsync(path, Ct))[4..8]);
        Assert.Contains("/films/show/hd/1.m4s", h.Engine.Streams.Requested);
        Assert.DoesNotContain(h.Engine.Streams.Requested, p => p.StartsWith("/films/show/fhd/", StringComparison.Ordinal));
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task AProtectedDashManifest_IsRefused_InTheDialog()
    {
        using var h = new AppHarness([]);
        h.Engine.Streams.Add("/drm/manifest.mpd", Mpd(Period(NumberTemplate, ("hd", 720, 2_500_000, H264)).Replace(
            "<AdaptationSet contentType=\"video\" mimeType=\"video/mp4\" segmentAlignment=\"true\">",
            "<AdaptationSet contentType=\"video\" mimeType=\"video/mp4\" segmentAlignment=\"true\"><ContentProtection schemeIdUri=\"urn:uuid:edef8ba9-79d6-4ace-a3c8-27dcd51d21ed\"/>",
            StringComparison.Ordinal)));
        var vm = await h.LoadViewModelAsync();
        AddDownloadViewModel? dialog = null;
        h.Dialogs.OnAddDownload = async add =>
        {
            dialog = add;
            add.Url = Link("/drm/manifest.mpd");
            await add.AddCommand.ExecuteAsync(null);
        };

        await vm.AddCommand.ExecuteAsync(null);

        Assert.Equal("This stream is DRM-protected and can't be downloaded.", dialog!.Error);
        Assert.Empty(vm.CurrentDownloads);
        Assert.Equal(["/drm/manifest.mpd"], h.Engine.Streams.Requested);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task ALiveDashStream_ShowsAsRecording_AndIsSavedWhenStopped()
    {
        using var h = new AppHarness([]);
        int fetches = -1;
        h.Engine.Streams.Add("/live/news/manifest.mpd", () =>
        {
            int first = Interlocked.Increment(ref fetches);
            string template = $"""
                <SegmentTemplate media="$RepresentationID$/$Number$.m4s" initialization="$RepresentationID$/init.mp4" timescale="1" startNumber="{first + 1}">
                  <SegmentTimeline><S t="{first}" d="1" r="2"/></SegmentTimeline>
                </SegmentTemplate>
                """;
            return Mpd(Period(template, ("hd", 720, 2_500_000, H264)), """type="dynamic" availabilityStartTime="2026-12-07T12:00:00Z" minimumUpdatePeriod="PT1S" """);
        });
        AddPieces(h.Engine.Streams, "/live/news/hd/", 300, video: true);
        AddPieces(h.Engine.Streams, "/live/news/audio/", 300, video: false);
        var vm = await h.LoadViewModelAsync();
        h.Dialogs.OnAddDownload = async add =>
        {
            add.Url = Link("/live/news/manifest.mpd");
            await add.AddCommand.ExecuteAsync(null);
        };

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CurrentDownloads is [{ StatusText: "Recording", Item.DownloadedBytes: > 0 }]);
        vm.SelectedCurrent = vm.CurrentDownloads[0];
        bool canStop = vm.CanStopRecordingSelected;
        await vm.StopRecordingSelectedCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        Assert.True(canStop);
        var done = vm.CompletedDownloads[0];
        Assert.Equal("news.mp4", done.Name);
        Assert.True(File.Exists(done.Item.FinalPath));
        await vm.ShutdownAsync();
    }
}
