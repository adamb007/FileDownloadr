using FileDownloadr.Core.Browser;

namespace FileDownloadr.Core.Tests.Browser;

public class BrowserRulesTests
{
    private static BrowserDownload Download(string url, string? fileName = null, long? size = null, string? page = null,
        string? referrer = null, BrowserKeys keys = BrowserKeys.None, BrowserDownloadSource source = BrowserDownloadSource.Download) =>
        new()
        {
            Url = new Uri(url),
            FileName = fileName,
            Size = size,
            Page = page is null ? null : new Uri(page),
            Headers = referrer is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Referer"] = referrer },
            Keys = keys,
            Source = source,
        };

    [Theory]
    [InlineData("https://example.com/a.zip", null, null)]
    [InlineData("https://example.com/get?id=5", "report.PDF", null)] // The browser's name decides, not the link.
    [InlineData("https://example.com/a.zip", "a.html", "FileDownloadr isn't set to take this type of file.")]
    [InlineData("https://example.com/disc%20image.iso", null, null)]
    [InlineData("https://example.com/", null, "FileDownloadr isn't set to take this type of file.")]
    [InlineData("https://example.com/archive.tar.gz", null, null)]
    [InlineData("https://example.com/archive.tar.", null, "FileDownloadr isn't set to take this type of file.")]
    public void TheFileType_ComesFromTheBrowsersName_OrTheLink(string url, string? fileName, string? declined)
    {
        Assert.Equal(declined, new BrowserRules().Check(Download(url, fileName)));
    }

    [Theory]
    [InlineData(null, null)] // Unknown: taken.
    [InlineData(1023L, "The file is smaller than FileDownloadr is set to take.")]
    [InlineData(1024L, null)]
    public void TheMinimumSize_LeavesSmallerFilesToTheBrowser(long? size, string? declined)
    {
        Assert.Equal(declined, new BrowserRules { MinimumSize = 1024 }.Check(Download("https://example.com/a.zip", size: size)));
    }

    [Theory]
    [InlineData(BrowserKeys.Alt, BrowserKeys.Alt, false)]
    [InlineData(BrowserKeys.Alt, BrowserKeys.Alt | BrowserKeys.Shift, false)]
    [InlineData(BrowserKeys.Alt, BrowserKeys.Ctrl, true)]
    [InlineData(BrowserKeys.None, BrowserKeys.Alt | BrowserKeys.Ctrl | BrowserKeys.Shift, true)]
    [InlineData(BrowserKeys.Shift, BrowserKeys.None, true)]
    public void TheBypassKey_LeavesTheDownloadToTheBrowser(BrowserKeys bypass, BrowserKeys held, bool taken)
    {
        string? declined = new BrowserRules { BypassKey = bypass }.Check(Download("https://example.com/a.zip", keys: held));
        Assert.Equal(taken, declined is null);
    }

    [Theory]
    [InlineData("https://example.com/a.zip", null, null, "example.com")]
    [InlineData("https://dl.cdn.example.com/a.zip", null, null, "example.com")]
    [InlineData("https://EXAMPLE.com./a.zip", null, null, "example.com")]
    [InlineData("https://files.test/a.zip", "https://www.example.com/page", null, "example.com")]
    [InlineData("https://files.test/a.zip", null, "https://example.com/", "example.com")]
    [InlineData("https://notexample.com/a.zip", null, null, null)]
    [InlineData("https://example.com.evil.test/a.zip", null, null, null)]
    [InlineData("https://xn--bcher-kva.example/a.zip", null, null, "xn--bcher-kva.example")]
    public void IgnoredSites_IncludeTheirSubdomains_ByTheLinkItsPageOrReferrer(string url, string? page, string? referrer, string? ignored)
    {
        var rules = new BrowserRules { IgnoredSites = ["example.com", "bücher.example", "not a site"] };

        string? declined = rules.Check(Download(url, page: page, referrer: referrer));

        Assert.Equal(ignored is null ? null : $"Downloads from {ignored} are left to the browser.", declined);
    }

    [Theory]
    [InlineData("example.com", "example.com")]
    [InlineData("  *.Example.COM  ", "example.com")]
    [InlineData(".example.com.", "example.com")]
    [InlineData("https://www.Example.com/downloads?x=1", "www.example.com")]
    [InlineData("example.com/downloads", "example.com")]
    [InlineData("example.com:8080", "example.com")]
    [InlineData("bücher.example", "xn--bcher-kva.example")]
    [InlineData("192.168.1.10", "192.168.1.10")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("not a site", null)]
    [InlineData("http://", null)]
    [InlineData("*", null)]
    public void ASitesName_IsReadFromWhatWasTyped(string entry, string? site)
    {
        Assert.Equal(site, BrowserRules.SiteName(entry));
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=1", null)]
    [InlineData("https://youtu.be/1", null)]
    [InlineData("https://rr3---sn-abc.googlevideo.com/videoplayback", null)]
    [InlineData("https://i.ytimg.com/vi/1/maxres.jpg", null)]
    [InlineData("https://files.test/a.mp4", "https://music.youtube.com/")]
    [InlineData("https://files.test/a.mp4", "https://www.youtube-nocookie.com/embed/1")]
    public void YouTube_IsNeverTaken_WhateverTheSettingsOrHowItWasSent(string url, string? page)
    {
        foreach (var source in Enum.GetValues<BrowserDownloadSource>())
        {
            var rules = new BrowserRules { FileTypes = "mp4 jpg", BypassKey = BrowserKeys.None };
            Assert.Equal("FileDownloadr doesn't download from YouTube.", rules.Check(Download(url, "a.mp4", page: page, source: source)));
        }
    }

    [Fact]
    public void ALinkOrVideoTheUserSent_IsTaken_WhateverTheRules()
    {
        var rules = new BrowserRules { Enabled = false, FileTypes = "", MinimumSize = long.MaxValue, IgnoredSites = ["example.com"] };

        foreach (var source in new[] { BrowserDownloadSource.Link, BrowserDownloadSource.Media })
            Assert.Null(rules.Check(Download("https://example.com/page", size: 1, keys: BrowserKeys.Alt, source: source)));
        Assert.Equal("Taking over the browser's downloads is switched off in FileDownloadr.",
            rules.Check(Download("https://example.com/a.zip")));
    }

    [Fact]
    public void TheKeysHeld_AreRead_IgnoringOnesItDoesntKnow()
    {
        var download = BrowserDownload.Parse(BrowserMessageTests.Json(new
        {
            type = "download",
            url = "https://example.com/a.zip",
            keys = new[] { "shift", "meta", "alt", "ALT" },
        }));

        Assert.Equal(BrowserKeys.Alt | BrowserKeys.Shift, download.Keys);
        Assert.Equal(BrowserKeys.None, BrowserDownload.Parse(BrowserMessageTests.Json(new { type = "download", url = "https://example.com/a" })).Keys);
    }
}
