using System.Net;
using System.Text.Json;
using FileDownloadr.App.Services;
using FileDownloadr.App.Tests.Infrastructure;
using FileDownloadr.App.ViewModels;
using FileDownloadr.Core.Browser;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.App.Tests;

/// <summary>Downloads handed over by the browser extension (through the browser host), as Internet Download Manager takes them.</summary>
public class BrowserTests
{
    private static readonly byte[] Content = TestData.RandomBytes(200 * 1024);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Link(string path) => EngineHarness.BaseUrl + path;

    private static byte[] Message(object message) => JsonSerializer.SerializeToUtf8Bytes(message);

    /// <summary>A download as the extension sends it: from a page on www.example.com, with the browser's cookies.</summary>
    private static byte[] Download(string name, string id = "1", string source = "download", string[]? keys = null, long? size = null) => Message(new
    {
        type = "download",
        id,
        url = Link(name),
        fileName = name,
        fileSize = size ?? Content.Length,
        pageUrl = "https://www.example.com/get",
        referrer = "https://www.example.com/get",
        cookies = "session=abc; theme=dark",
        headers = new Dictionary<string, string> { ["User-Agent"] = "Browser/1.0", ["Accept-Language"] = "en-GB" },
        source,
        keys = keys ?? [],
    });

    private static AppHarness Harness(Func<AppSettings, AppSettings>? settings = null)
    {
        var h = new AppHarness(Content);
        var usual = new AppSettings { DownloadFolder = h.Engine.DownloadDirectory, SortIntoFolders = false };
        new SettingsStore(h.SettingsPath).Save(settings?.Invoke(usual) ?? usual);
        return h;
    }

    [Fact]
    public async Task ADownloadFromTheBrowser_IsShownInTheAddDialog_ThenDownloadedWithTheBrowsersCookies()
    {
        using var h = Harness();
        AddDownloadViewModel? shown = null;
        h.Dialogs.OnAddDownload = async add =>
        {
            shown = add;
            await add.AddCommand.ExecuteAsync(null);
        };
        var vm = await h.LoadViewModelAsync();

        var reply = vm.TakeFromBrowser(Download("setup.exe"));

        Assert.Equal(BrowserReply.Result("1", BrowserReplyStatus.Accepted), reply);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);
        Assert.Equal(1, h.Dialogs.MainWindowShown);
        Assert.Equal(Link("setup.exe"), shown!.Url);
        Assert.Equal("setup.exe", shown.FileName);
        Assert.Equal($"{Format.Bytes(Content.Length)}, from www.example.com", shown.Details);
        Assert.Equal(Content, await File.ReadAllBytesAsync(vm.CompletedDownloads[0].Item.FinalPath!, Ct));
        Assert.All(h.Server.Requests, request =>
        {
            Assert.Equal("session=abc; theme=dark", request.Headers["Cookie"]);
            Assert.Equal("https://www.example.com/get", request.Headers["Referer"]);
            Assert.Equal("Browser/1.0", request.Headers["User-Agent"]);
            Assert.Equal("en-GB", request.Headers["Accept-Language"]);
        });
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task CancellingTheDialog_AddsNothing()
    {
        using var h = Harness();
        var vm = await h.LoadViewModelAsync();

        Assert.Equal(BrowserReplyStatus.Accepted, vm.TakeFromBrowser(Download("setup.exe")).Status);
        await h.Ui.UntilAsync(() => h.Dialogs.MainWindowShown == 1);

        Assert.Empty(vm.AllDownloads);
        Assert.Empty(h.Server.Requests);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task WithoutTheDialog_ItStartsStraightAway()
    {
        using var h = Harness(s => s with { ConfirmBrowserDownloads = false });
        int dialogs = 0;
        h.Dialogs.OnAddDownload = _ =>
        {
            dialogs++;
            return Task.CompletedTask;
        };
        var vm = await h.LoadViewModelAsync();

        Assert.Equal(BrowserReplyStatus.Accepted, vm.TakeFromBrowser(Download("tool.zip")).Status);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        Assert.Equal("tool.zip", Path.GetFileName(vm.CompletedDownloads[0].Item.FinalPath));
        Assert.Equal(0, dialogs);
        Assert.Equal(0, h.Dialogs.MainWindowShown);
        Assert.All(h.Server.Requests, request => Assert.Equal("session=abc; theme=dark", request.Headers["Cookie"]));
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task WithoutTheDialog_AProblemOpensTheDialog_SayingWhat()
    {
        using var h = Harness(s => s with { ConfirmBrowserDownloads = false });
        h.Server.Faults = _ => new Fault.Status(HttpStatusCode.NotFound);
        AddDownloadViewModel? shown = null;
        h.Dialogs.OnAddDownload = add =>
        {
            shown = add;
            return Task.CompletedTask;
        };
        var vm = await h.LoadViewModelAsync();

        vm.TakeFromBrowser(Download("gone.zip"));
        await h.Ui.UntilAsync(() => shown is not null);

        Assert.NotNull(shown!.Error);
        Assert.Equal(Link("gone.zip"), shown.Url);
        Assert.Equal(1, h.Dialogs.MainWindowShown);
        Assert.Empty(vm.AllDownloads);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task ALinkChangedToAnotherSite_DoesntGetTheBrowsersCookies()
    {
        using var h = Harness();
        h.Dialogs.OnAddDownload = async add =>
        {
            add.Url = "https://elsewhere.example.test/setup.exe";
            await add.AddCommand.ExecuteAsync(null);
        };
        var vm = await h.LoadViewModelAsync();

        vm.TakeFromBrowser(Download("setup.exe"));
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        Assert.All(h.Server.Requests, request =>
        {
            Assert.Equal("elsewhere.example.test", request.Url.Host);
            Assert.False(request.Headers.ContainsKey("Cookie"));
            Assert.False(request.Headers.ContainsKey("Referer"));
        });
        await vm.ShutdownAsync();
    }

    public static TheoryData<string, byte[], string?> Rules => new()
    {
        { "a listed type", Download("setup.exe"), null },
        { "a type in capitals", Download("SETUP.EXE"), null },
        { "a type not listed", Download("notes.txt"), "FileDownloadr isn't set to take this type of file." },
        { "no type", Download("download"), "FileDownloadr isn't set to take this type of file." },
        { "smaller than the minimum", Download("small.zip", size: 5 * 1024), "The file is smaller than FileDownloadr is set to take." },
        { "the bypass key held", Download("setup.exe", keys: ["alt"]), "The key for leaving downloads to the browser was held." },
        { "another key held", Download("setup.exe", keys: ["shift"]), null },
        { "a link the user sent, of any type", Download("notes.txt", source: "link"), null },
        { "a link sent while the key is held", Download("notes.txt", source: "link", keys: ["alt"]), null },
        {
            "from an ignored site",
            Message(new { type = "download", id = "1", url = "https://cdn.intranet.example/setup.exe" }),
            "Downloads from intranet.example are left to the browser."
        },
        {
            "with a page on an ignored site",
            Message(new { type = "download", id = "1", url = Link("setup.exe"), pageUrl = "https://intranet.example/files" }),
            "Downloads from intranet.example are left to the browser."
        },
        {
            "from YouTube",
            Message(new { type = "download", id = "1", url = "https://rr1.googlevideo.com/videoplayback.mp4", source = "media" }),
            "FileDownloadr doesn't download from YouTube."
        },
        {
            "on a YouTube page",
            Message(new { type = "download", id = "1", url = Link("clip.mp4"), pageUrl = "https://m.youtube.com/watch?v=x", source = "link" }),
            "FileDownloadr doesn't download from YouTube."
        },
    };

    [Theory]
    [MemberData(nameof(Rules))]
    public async Task TheRules_DecideWhichDownloadsAreTaken_AsInTheSettings(string what, byte[] message, string? declined)
    {
        _ = what;
        using var h = Harness(s => s with { BrowserMinimumSizeKb = 10, IgnoredSites = ["intranet.example"] });
        var vm = await h.LoadViewModelAsync();

        var reply = vm.TakeFromBrowser(message);

        Assert.Equal(declined is null ? BrowserReplyStatus.Accepted : BrowserReplyStatus.Declined, reply.Status);
        Assert.Equal(declined, reply.Message);
        Assert.Equal("1", reply.Id);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task AVideoFromTheButton_IsNamedAfterItsPage_AndTakenWhateverTheRules()
    {
        using var h = Harness(s => s with { TakeOverBrowserDownloads = false, BrowserFileTypes = "zip" });
        AddDownloadViewModel? shown = null;
        h.Dialogs.OnAddDownload = add =>
        {
            shown = add;
            return Task.CompletedTask;
        };
        var vm = await h.LoadViewModelAsync();

        var reply = vm.TakeFromBrowser(Message(new
        {
            type = "download",
            id = "media-1",
            url = Link("v/stream_720.mp4?token=1"),
            pageUrl = "https://www.example.com/films/5",
            pageTitle = "Big Buck Bunny / Example films",
            source = "media",
        }));

        Assert.Equal(BrowserReply.Result("media-1", BrowserReplyStatus.Accepted), reply);
        await h.Ui.UntilAsync(() => shown is not null);
        Assert.Equal("Big Buck Bunny - Example films.mp4", shown!.FileName);
        await vm.ShutdownAsync();
    }

    [Theory]
    [InlineData("https://cdn.example.net/v/clip.mp4", "media", "My clip", "My clip.mp4")]
    [InlineData("https://cdn.example.net/v/clip.WEBM", "media", "My clip", "My clip.webm")]
    [InlineData("https://cdn.example.net/v/clip.mp4", "media", "My clip.mp4", "My clip.mp4")]
    [InlineData("https://cdn.example.net/v/master.m3u8", "media", "A\\B/C", "A-B-C")] // A stream's extension comes from its codecs.
    [InlineData("https://cdn.example.net/v/manifest.mpd", "media", "Live", "Live")]
    [InlineData("https://cdn.example.net/videoplayback", "media", "No extension", "No extension")]
    [InlineData("https://cdn.example.net/v/clip.mp4", "media", null, null)]
    [InlineData("https://cdn.example.net/v/clip.mp4", "link", "A page", null)] // Only videos are named after their page.
    public void AVideosName_ComesFromItsPagesTitle(string url, string source, string? title, string? expected)
    {
        var download = BrowserDownload.Parse(Message(new { type = "download", id = "1", url, pageTitle = title, source }));

        Assert.Equal(expected, AddDownloadViewModel.VideoName(download));
    }

    [Fact]
    public async Task SwitchedOff_OnlyLinksTheUserSendsAreTaken()
    {
        using var h = Harness(s => s with { TakeOverBrowserDownloads = false });
        var vm = await h.LoadViewModelAsync();

        Assert.Equal(BrowserReplyStatus.Declined, vm.TakeFromBrowser(Download("setup.exe")).Status);
        Assert.Equal(BrowserReplyStatus.Accepted, vm.TakeFromBrowser(Download("setup.exe", source: "link")).Status);
        await vm.ShutdownAsync();
    }

    [Theory]
    [InlineData("{\"type\":\"later\",\"id\":\"7\"}", "This version of FileDownloadr doesn't understand that message.")]
    [InlineData("{\"type\":\"download\",\"id\":\"7\",\"url\":\"file:///C:/Windows/win.ini\"}", "The download's link isn't a web link.")]
    [InlineData("{\"type\":\"download\",\"id\":\"7\",\"url\":[]}", "The download's details couldn't be read.")]
    public async Task MessagesItCantUse_AreAnsweredAsFailed(string message, string why)
    {
        using var h = Harness();
        var vm = await h.LoadViewModelAsync();

        Assert.Equal(BrowserReply.Result("7", BrowserReplyStatus.Failed, why), vm.TakeFromBrowser(System.Text.Encoding.UTF8.GetBytes(message)));
        Assert.Equal(0, h.Dialogs.MainWindowShown);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task TheBrowserSettings_AreSavedAndUsed()
    {
        using var h = Harness();
        h.Dialogs.OnSettings = settings =>
        {
            Assert.True(settings.TakeOverBrowserDownloads);
            Assert.True(settings.ConfirmBrowserDownloads);
            Assert.Equal(BrowserRules.DefaultFileTypes, settings.BrowserFileTypes);
            Assert.Equal(BrowserKeys.Alt, settings.BrowserBypassKey.Key);

            settings.BrowserFileTypes = "*.TXT, .log";
            settings.BrowserMinimumSizeKb = 2;
            settings.IgnoredSites = "https://Intranet.Example/files\r\n\r\n  *.corp.example  \n";
            settings.BrowserBypassKey = SettingsViewModel.BypassKeys.Single(k => k.Key == BrowserKeys.Ctrl);
            settings.ConfirmBrowserDownloads = false;
            return settings.Validate();
        };
        var vm = await h.LoadViewModelAsync();
        await vm.SettingsCommand.ExecuteAsync(null);

        var saved = new SettingsStore(h.SettingsPath).Load();
        Assert.Equal("txt log", saved.BrowserFileTypes);
        Assert.Equal(2, saved.BrowserMinimumSizeKb);
        Assert.Equal(["intranet.example", "corp.example"], saved.IgnoredSites);
        Assert.Equal(BrowserKeys.Ctrl, saved.BrowserBypassKey);
        Assert.False(saved.ConfirmBrowserDownloads);
        Assert.Contains("\"browserBypassKey\": \"ctrl\"", await File.ReadAllTextAsync(h.SettingsPath, Ct));

        Assert.Equal(BrowserReplyStatus.Accepted, vm.TakeFromBrowser(Download("notes.txt")).Status);
        Assert.Equal(BrowserReplyStatus.Declined, vm.TakeFromBrowser(Download("setup.exe")).Status);
        Assert.Equal(BrowserReplyStatus.Declined, vm.TakeFromBrowser(Download("notes.txt", keys: ["ctrl"])).Status);
        Assert.Equal(BrowserReplyStatus.Accepted, vm.TakeFromBrowser(Download("notes.txt", keys: ["alt"])).Status);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 2);
        await vm.ShutdownAsync();
    }

    [Theory]
    [InlineData("", "a.example", "Enter the file types to take from the browser, such as \"zip exe\".")]
    [InlineData("zip", "a.example\nnot a site!", "\"not a site!\" isn't a site. Enter one a line, such as example.com.")]
    [InlineData("zip", "http://", "\"http://\" isn't a site. Enter one a line, such as example.com.")]
    public void BrowserSettingsThatCantBeUsed_AreRefusedWithAReason(string fileTypes, string sites, string error)
    {
        var settings = new SettingsViewModel(new AppSettings(), new FakeDialogs(), new FakePlatform().Services)
        {
            BrowserFileTypes = fileTypes,
            IgnoredSites = sites,
        };

        Assert.False(settings.Validate());
        Assert.Equal(error, settings.Error);
    }

    [Fact]
    public void NoFileTypes_IsFine_WhenTakingOverIsSwitchedOff()
    {
        var settings = new SettingsViewModel(new AppSettings(), new FakeDialogs(), new FakePlatform().Services)
        {
            TakeOverBrowserDownloads = false,
            BrowserFileTypes = "",
        };

        Assert.True(settings.Validate());
    }

    [Theory]
    [InlineData("\"browserBypassKey\": \"shift\"", BrowserKeys.Shift)]
    [InlineData("\"browserBypassKey\": \"none\"", BrowserKeys.None)]
    [InlineData("\"browserBypassKey\": \"alt, ctrl\"", BrowserKeys.Alt)]
    [InlineData("\"browserBypassKey\": 64", BrowserKeys.Alt)]
    public void AHandEditedBypassKey_IsReadOrIgnored(string value, BrowserKeys expected)
    {
        using var folder = new TestDirectory();
        string path = folder.Combine("settings.json");
        File.WriteAllText(path, $"{{ {value}, \"browserMinimumSizeKb\": -5, \"ignoredSites\": [\"ok.example\", \"bad site\", null], \"browserFileTypes\": null }}");

        var settings = new SettingsStore(path).Load();

        Assert.Equal(expected, settings.BrowserBypassKey);
        Assert.Equal(0, settings.BrowserMinimumSizeKb);
        Assert.Equal(["ok.example"], settings.IgnoredSites);
        Assert.Equal(BrowserRules.DefaultFileTypes, settings.BrowserFileTypes);
    }
}
