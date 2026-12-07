using FileDownloadr.Core.Files;
using FileDownloadr.Core.Streams.Hls;

namespace FileDownloadr.Core.Tests.Streams.Hls;

/// <summary>Telling stream links from files, and naming what a stream is saved as.</summary>
public sealed class HlsLinkTests
{
    [Theory]
    [InlineData("https://example.test/show/master.m3u8", true)]
    [InlineData("https://example.test/show/MASTER.M3U8?token=abc&exp=1", true)]
    [InlineData("https://example.test/show/master.m3u8/", false)]
    [InlineData("https://example.test/radio.m3u", false)]
    [InlineData("https://example.test/file.zip?name=a.m3u8", false)]
    [InlineData("https://example.test/m3u8", false)]
    public void PlaylistLinks_EndIn_m3u8(string url, bool expected) => Assert.Equal(expected, HlsLinks.IsPlaylistLink(new Uri(url)));

    [Theory]
    [InlineData("application/vnd.apple.mpegurl", true)]
    [InlineData("Application/X-MpegURL", true)]
    [InlineData("application/mpegurl", true)]
    [InlineData("audio/x-mpegurl", false)] // Also plain M3U lists, which are files to save.
    [InlineData("audio/mpegurl", false)]
    [InlineData("video/mp2t", false)]
    [InlineData(null, false)]
    public void PlaylistTypes_AreHlsOnes(string? type, bool expected) => Assert.Equal(expected, HlsLinks.IsPlaylistType(type));

    [Theory]
    [InlineData("https://example.test/films/big-buck-bunny/master.m3u8", null, "big-buck-bunny.mp4")]
    [InlineData("https://example.test/x36xhzz/x36xhzz.m3u8", null, "x36xhzz.mp4")]
    [InlineData("https://example.test/a/Show%20Name/hls/1080p/index.m3u8", null, "1080p.mp4")]
    [InlineData("https://example.test/a/Show%20Name/video/index.m3u8", null, "Show Name.mp4")]
    [InlineData("https://example.test/master.m3u8", null, "stream.mp4")]
    [InlineData("https://example.test/live/play", null, "play.mp4")]
    [InlineData("https://example.test/master.m3u8", "My film", "My film.mp4")]
    [InlineData("https://example.test/master.m3u8", "My film.MP4", "My film.MP4")]
    [InlineData("https://example.test/master.m3u8", "..\\..\\evil", "evil.mp4")]
    [InlineData("https://example.test/a%3Cb%3E.m3u8", null, "a_b_.mp4")]
    public void AStream_IsNamedFromItsLink_OrTheNameGiven(string url, string? given, string expected) =>
        Assert.Equal(expected, FileNameResolver.ForStream(new Uri(url), given, ".mp4"));
}
