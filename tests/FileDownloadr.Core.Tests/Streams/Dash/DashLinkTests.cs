using FileDownloadr.Core.Files;
using FileDownloadr.Core.Streams.Dash;

namespace FileDownloadr.Core.Tests.Streams.Dash;

/// <summary>Telling DASH links from files, and naming what a DASH stream is saved as.</summary>
public sealed class DashLinkTests
{
    [Theory]
    [InlineData("https://example.test/show/manifest.mpd", true)]
    [InlineData("https://example.test/show/Manifest.MPD?token=abc&exp=1", true)]
    [InlineData("https://example.test/show/manifest.mpd/", false)]
    [InlineData("https://example.test/file.zip?name=a.mpd", false)]
    [InlineData("https://example.test/mpd", false)]
    public void ManifestLinks_EndIn_mpd(string url, bool expected) => Assert.Equal(expected, DashLinks.IsManifestLink(new Uri(url)));

    [Theory]
    [InlineData("application/dash+xml", true)]
    [InlineData("Application/DASH+XML ", true)]
    [InlineData("application/xml", false)]
    [InlineData("video/mp4", false)]
    [InlineData(null, false)]
    public void ManifestTypes_AreDashOnes(string? type, bool expected) => Assert.Equal(expected, DashLinks.IsManifestType(type));

    [Theory]
    [InlineData("https://example.test/akamai/bbb_30fps/bbb_30fps.mpd", null, "bbb_30fps.mp4")]
    [InlineData("https://example.test/shaka-demo-assets/angel-one/dash.mpd", null, "angel-one.mp4")]
    [InlineData("https://example.test/livesim2/testpic_2s/Manifest.mpd", null, "testpic_2s.mp4")]
    [InlineData("https://example.test/films/Big%20Film/dash/stream.mpd", null, "Big Film.mp4")]
    [InlineData("https://example.test/manifest.mpd", null, "stream.mp4")]
    [InlineData("https://example.test/manifest.mpd", "My film", "My film.mp4")]
    public void ADashStream_IsNamedFromItsLink_LikeAnHlsOne(string url, string? given, string expected) =>
        Assert.Equal(expected, FileNameResolver.ForStream(new Uri(url), given, ".mp4"));
}
