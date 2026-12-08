using System.Text;
using System.Text.Json;
using FileDownloadr.Core.Browser;

namespace FileDownloadr.Core.Tests.Browser;

public class NativeMessagingTests
{
    [Fact]
    public async Task Messages_AreReadBack_OneAtATime_ThenNullAtTheEnd()
    {
        var stream = new MemoryStream();
        await NativeMessaging.WriteAsync(stream, "{\"a\":1}"u8.ToArray(), default);
        await NativeMessaging.WriteAsync(stream, Array.Empty<byte>(), default);
        await NativeMessaging.WriteAsync(stream, Encoding.UTF8.GetBytes("{\"b\":\"ä\"}"), default);
        stream.Position = 0;

        Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString((await NativeMessaging.ReadAsync(stream, 100, default))!));
        Assert.Empty((await NativeMessaging.ReadAsync(stream, 100, default))!);
        Assert.Equal("{\"b\":\"ä\"}", Encoding.UTF8.GetString((await NativeMessaging.ReadAsync(stream, 100, default))!));
        Assert.Null(await NativeMessaging.ReadAsync(stream, 100, default));
    }

    [Fact]
    public async Task TheLength_IsInTheComputersOwnByteOrder()
    {
        var stream = new MemoryStream();
        await NativeMessaging.WriteAsync(stream, new byte[258], default);

        byte[] header = stream.ToArray()[..4];
        Assert.Equal(258u, BitConverter.ToUInt32(header));
        if (BitConverter.IsLittleEndian)
            Assert.Equal(new byte[] { 2, 1, 0, 0 }, header);
    }

    [Theory]
    [InlineData(new byte[] { 5, 0 })] // Half a length.
    [InlineData(new byte[] { 5, 0, 0, 0, (byte)'{', (byte)'}' })] // Half a message.
    [InlineData(new byte[] { 0, 0, 0, 1, 0 })] // 16 MiB: longer than allowed.
    [InlineData(new byte[] { 255, 255, 255, 255 })]
    public async Task ABrokenMessage_IsRefused(byte[] bytes)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeMessaging.ReadAsync(new MemoryStream(bytes), 1024, default));
    }

    [Fact]
    public async Task AMessageLongerThanABrowserTakes_IsNotWritten()
    {
        var stream = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            NativeMessaging.WriteAsync(stream, new byte[NativeMessaging.MaxOutgoingBytes + 1], default));
        Assert.Equal(0, stream.Length);
    }
}

public class BrowserMessageTests
{
    internal static byte[] Json(object message) => JsonSerializer.SerializeToUtf8Bytes(message);

    [Fact]
    public void ADownload_IsRead_WithEverythingTheBrowserSent()
    {
        var download = BrowserDownload.Parse(Json(new
        {
            type = "download",
            id = "7",
            url = "https://files.example.com/setup.exe?x=1",
            referrer = "https://example.com/page",
            cookies = "session=abc; theme=dark",
            headers = new Dictionary<string, string>
            {
                ["User-Agent"] = "Mozilla/5.0 Test",
                ["Accept-Language"] = "en-GB,en;q=0.9",
                ["Authorization"] = "Bearer xyz",
            },
            fileName = "setup.exe",
            fileSize = 1234567,
            mimeType = "application/octet-stream",
            pageUrl = "https://example.com/page#downloads",
            pageTitle = "  Downloads  ",
            source = "link",
        }));

        Assert.Equal(new Uri("https://files.example.com/setup.exe?x=1"), download.Url);
        Assert.Equal(new Dictionary<string, string>
        {
            ["User-Agent"] = "Mozilla/5.0 Test",
            ["Accept-Language"] = "en-GB,en;q=0.9",
            ["Authorization"] = "Bearer xyz",
            ["Cookie"] = "session=abc; theme=dark",
            ["Referer"] = "https://example.com/page",
        }, download.Headers);
        Assert.Equal("setup.exe", download.FileName);
        Assert.Equal(1234567, download.Size);
        Assert.Equal("application/octet-stream", download.MimeType);
        Assert.Equal(new Uri("https://example.com/page#downloads"), download.Page);
        Assert.Equal("Downloads", download.PageTitle);
        Assert.Equal(BrowserDownloadSource.Link, download.Source);
    }

    [Fact]
    public void JustALink_IsEnough_AndIsABrowserDownload()
    {
        var download = BrowserDownload.Parse(Json(new { type = "download", url = "http://example.com/a.zip" }));

        Assert.Equal(new Uri("http://example.com/a.zip"), download.Url);
        Assert.Empty(download.Headers);
        Assert.Null(download.FileName);
        Assert.Null(download.Size);
        Assert.Null(download.Page);
        Assert.Equal(BrowserDownloadSource.Download, download.Source);
    }

    [Fact]
    public void HeadersTheEngineSetsItself_OrThatCouldAddALine_AreLeftOut()
    {
        var download = BrowserDownload.Parse(Json(new
        {
            type = "download",
            url = "https://example.com/a.zip",
            headers = new Dictionary<string, string?>
            {
                ["Host"] = "evil.example",
                ["Range"] = "bytes=5-",
                ["accept-encoding"] = "gzip",
                ["Content-Length"] = "4",
                ["Connection"] = "close",
                ["If-None-Match"] = "\"x\"",
                ["X-Injected"] = "a\r\nHost: evil.example",
                ["X-Unicode"] = "café",
                [":authority"] = "example.com",
                ["Bad Name"] = "x",
                [""] = "x",
                ["X-Null"] = null,
                ["X-Kept"] = " fine\tvalue ",
                ["Sec-Fetch-Dest"] = "document",
            },
        }));

        Assert.Equal(new Dictionary<string, string> { ["X-Kept"] = "fine\tvalue", ["Sec-Fetch-Dest"] = "document" }, download.Headers);
    }

    [Fact]
    public void CookiesAndTheReferrer_ReplaceTheRequestsOwn_AndBadOnesAreLeftOut()
    {
        var download = BrowserDownload.Parse(Json(new
        {
            type = "download",
            url = "https://example.com/a.zip",
            referrer = "javascript:alert(1)",
            cookies = "a=1; nämé=x; ; b=2;novalue; c=3\r\nHost: x",
            headers = new Dictionary<string, string> { ["cookie"] = "old=1", ["referer"] = "https://old.example/" },
        }));

        Assert.Equal(new Dictionary<string, string> { ["Cookie"] = "a=1; b=2" }, download.Headers);
    }

    [Fact]
    public void ManyHeaders_AreCut()
    {
        var headers = Enumerable.Range(0, 100).ToDictionary(i => $"X-H{i}", i => "v");
        var download = BrowserDownload.Parse(Json(new { type = "download", url = "https://example.com/a.zip", headers, cookies = "a=1" }));

        Assert.Equal(65, download.Headers.Count); // 64, then the cookies.
    }

    [Fact]
    public void LongOrOddDetails_AreCutOrLeftOut()
    {
        var download = BrowserDownload.Parse(Json(new
        {
            type = "download",
            url = "https://example.com/a.zip",
            fileSize = -1,
            mimeType = new string('x', 300),
            pageUrl = "file:///C:/secret.txt",
            pageTitle = new string('t', 5000),
            fileName = "   ",
        }));

        Assert.Null(download.Size);
        Assert.Null(download.MimeType);
        Assert.Null(download.Page);
        Assert.Equal(1024, download.PageTitle!.Length);
        Assert.Null(download.FileName);
    }

    [Theory]
    [InlineData("{\"type\":\"download\",\"url\":\"file:///C:/Windows/win.ini\"}")]
    [InlineData("{\"type\":\"download\",\"url\":\"javascript:alert(1)\"}")]
    [InlineData("{\"type\":\"download\",\"url\":\"ftp://example.com/a.zip\"}")]
    [InlineData("{\"type\":\"download\",\"url\":\"/a.zip\"}")]
    [InlineData("{\"type\":\"download\"}")]
    [InlineData("{\"type\":\"download\",\"url\":5}")]
    [InlineData("{\"type\":\"download\",\"url\":\"https://example.com/a\",\"source\":\"page-scan\"}")]
    [InlineData("{\"type\":\"download\",\"url\":\"https://example.com/a\",\"source\":2}")]
    [InlineData("{\"type\":\"download\",\"url\":\"https://example.com/a\",\"headers\":[\"x\"]}")]
    [InlineData("{\"type\":\"hello\",\"url\":\"https://example.com/a\"}")]
    [InlineData("{\"url\":\"https://example.com/a\"}")]
    [InlineData("[\"download\"]")]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("")]
    public void AnythingButADownloadOfAWebLink_IsRefused(string message)
    {
        Assert.Throws<InvalidDataException>(() => BrowserDownload.Parse(Encoding.UTF8.GetBytes(message)));
    }

    [Theory]
    [InlineData("{\"type\":\"download\",\"id\":\"a1\"}", "download", "a1")]
    [InlineData("{\"id\":\"a1\",\"type\":\"hello\",\"x\":[1,2]}", "hello", "a1")]
    [InlineData("{\"type\":\"hello\"}", "hello", null)]
    [InlineData("{\"type\":1,\"id\":2}", null, null)]
    [InlineData("[1]", null, null)]
    [InlineData("{\"type\":\"hello\"", null, null)]
    [InlineData("", null, null)]
    public void PeekingAtAMessage_GivesItsTypeAndId_OnlyIfTheyAreStrings(string message, string? type, string? id)
    {
        Assert.Equal((type, id), BrowserMessages.Peek(Encoding.UTF8.GetBytes(message)));
    }

    [Fact]
    public void AVeryLongId_IsNotRepeated()
    {
        string message = $"{{\"type\":\"hello\",\"id\":\"{new string('i', 129)}\"}}";
        Assert.Equal(("hello", null), BrowserMessages.Peek(Encoding.UTF8.GetBytes(message)));
    }

    [Fact]
    public void Replies_AreWrittenForTheExtension_WithoutEmptyFields()
    {
        Assert.Equal("{\"type\":\"result\",\"id\":\"9\",\"status\":\"declined\",\"message\":\"Switched off\"}",
            Encoding.UTF8.GetString(BrowserReply.Result("9", BrowserReplyStatus.Declined, "Switched off").ToJson()));
        Assert.Equal("{\"type\":\"result\",\"status\":\"accepted\"}",
            Encoding.UTF8.GetString(BrowserReply.Result(null, BrowserReplyStatus.Accepted).ToJson()));
        Assert.Equal("{\"type\":\"hello\",\"id\":\"1\",\"protocol\":1,\"version\":\"1.2.3\"}",
            Encoding.UTF8.GetString(BrowserReply.Hello("1", "1.2.3").ToJson()));

        var reply = BrowserReply.Parse(BrowserReply.Result("9", BrowserReplyStatus.Failed, "x").ToJson());
        Assert.Equal(BrowserReply.Result("9", BrowserReplyStatus.Failed, "x"), reply);
    }

    [Fact]
    public void TheManifests_NameTheHost_AndOnlyOurExtensions()
    {
        string hostPath = Path.Combine(Path.GetTempPath(), "Fd \"x\"", "FileDownloadr.BrowserHost.exe");

        using var chromium = JsonDocument.Parse(NativeHostManifest.ForChromium(hostPath));
        Assert.Equal("filedownloadr", chromium.RootElement.GetProperty("name").GetString());
        Assert.Equal(hostPath, chromium.RootElement.GetProperty("path").GetString());
        Assert.Equal("stdio", chromium.RootElement.GetProperty("type").GetString());
        Assert.Equal(["chrome-extension://inocbgmnjnfnedkeefmhhpneeijhlccl/"],
            chromium.RootElement.GetProperty("allowed_origins").EnumerateArray().Select(o => o.GetString()));
        Assert.False(chromium.RootElement.TryGetProperty("allowed_extensions", out _));

        using var firefox = JsonDocument.Parse(NativeHostManifest.ForFirefox(hostPath));
        Assert.Equal(hostPath, firefox.RootElement.GetProperty("path").GetString());
        Assert.Equal(["{b261e3aa-0478-4829-89c6-f0041215979f}"],
            firefox.RootElement.GetProperty("allowed_extensions").EnumerateArray().Select(o => o.GetString()));
        Assert.False(firefox.RootElement.TryGetProperty("allowed_origins", out _));
    }

    [Fact]
    public void TheDevelopmentKey_GivesTheExtensionIdTheHostAllows()
    {
        // Chromium's ID for an unpacked extension with a "key": the SHA-256 of the public key, first 32 hex digits, 0-f as a-p.
        string root = TestRoot();
        string key = File.ReadAllLines(Path.Combine(root, "browser", "dev-key.txt")).Single(line => !line.StartsWith('#'));
        byte[] hash = System.Security.Cryptography.SHA256.HashData(Convert.FromBase64String(key));
        string id = new(Convert.ToHexStringLower(hash)[..32].Select(c => (char)('a' + Convert.ToInt32(c.ToString(), 16))).ToArray());

        Assert.Equal(NativeHostManifest.ChromiumExtensionIds[0], id);
    }

    [Fact]
    public void TheExtension_AgreesWithTheApp_OnTheHostTheKeyAndYouTube()
    {
        string extension = Path.Combine(TestRoot(), "browser", "extension");
        string common = File.ReadAllText(Path.Combine(extension, "common.js"));

        Assert.Contains($"export const HOST = \"{NativeHostManifest.HostName}\";", common);
        var neverHandled = System.Text.RegularExpressions.Regex.Match(common, @"export const NEVER_HANDLED = \[([^\]]*)\]");
        Assert.Equal(BrowserRules.NeverHandled, neverHandled.Groups[1].Value.Split(',').Select(s => s.Trim().Trim('"')));

        // The video button's script can't import common.js (content scripts aren't modules), so it has its own copy.
        string media = File.ReadAllText(Path.Combine(extension, "media.js"));
        var buttonNeverShown = System.Text.RegularExpressions.Regex.Match(media, @"const NEVER_HANDLED = \[([^\]]*)\]");
        Assert.Equal(BrowserRules.NeverHandled, buttonNeverShown.Groups[1].Value.Split(',').Select(s => s.Trim().Trim('"')));

        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(extension, "manifest.json")));
        string key = File.ReadAllLines(Path.Combine(TestRoot(), "browser", "dev-key.txt")).Single(line => !line.StartsWith('#'));
        Assert.Equal(key, manifest.RootElement.GetProperty("key").GetString());
        Assert.Equal("not_allowed", manifest.RootElement.GetProperty("incognito").GetString());

        // Only what it uses, so the stores' reviewers see nothing more: no reading pages, tabs or web traffic.
        Assert.Equal(["downloads", "nativeMessaging", "cookies", "contextMenus", "storage", "notifications"],
            manifest.RootElement.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(["<all_urls>"], manifest.RootElement.GetProperty("host_permissions").EnumerateArray().Select(p => p.GetString()));
    }

    private static string TestRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "FileDownloadr.slnx")))
                return folder.FullName;
        }

        throw new InvalidOperationException("The repository wasn't found.");
    }
}
