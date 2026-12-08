using System.Xml.Linq;
using FileDownloadr.Core.Browser;
using FileDownloadr.App.Platform;
using FileDownloadr.App.Services;
using FileDownloadr.App.ViewModels;

namespace FileDownloadr.App.Tests;

public class PlatformTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(new string[0], false, null)]
    [InlineData(new[] { "--tray" }, true, null)]
    [InlineData(new[] { "--TRAY", "https://example.com/a.zip" }, true, "https://example.com/a.zip")]
    [InlineData(new[] { "https://example.com/a.zip", "https://example.com/b.zip" }, false, "https://example.com/a.zip")]
    [InlineData(new[] { "--unknown", "not a link", "C:\\file.txt" }, false, null)]
    public void AppArguments_AreUnderstood(string[] args, bool startInTray, string? link)
    {
        Assert.Equal(new AppArguments(startInTray, link), AppArguments.Parse(args));
    }

    [Fact]
    public void TheCountdown_CountsToZero()
    {
        var countdown = new CountdownViewModel("Going to sleep", left => $"Sleeping in {left}.", "Sleep now", 2);
        var changes = new List<string?>();
        countdown.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        Assert.Equal("Sleeping in 2 seconds.", countdown.Message);
        Assert.False(countdown.Tick());
        Assert.Equal("Sleeping in 1 second.", countdown.Message);
        Assert.True(countdown.Tick());
        Assert.True(countdown.Tick()); // Stays at zero.
        Assert.Equal(0, countdown.SecondsLeft);
        Assert.Equal(2, countdown.TotalSeconds);
        Assert.Contains(nameof(CountdownViewModel.Message), changes);
    }

    [Fact]
    public async Task ASecondCopy_IsRefused_AndHandsItsArgumentsToTheFirst()
    {
        string name = "Tests." + Guid.NewGuid().ToString("N");
        using var first = SingleInstance.Claim(name);
        Assert.NotNull(first);
        Assert.Null(SingleInstance.Claim(name));

        var received = System.Threading.Channels.Channel.CreateUnbounded<string[]>();
        first.Listen(args => received.Writer.TryWrite(args));
        async Task<string[]> NextAsync() =>
            await received.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.True(await SingleInstance.SendAsync(name, ["--tray", "https://example.com/ä b.zip"], TimeSpan.FromSeconds(5)));
        Assert.Equal(["--tray", "https://example.com/ä b.zip"], await NextAsync());

        // It keeps listening for the next copy.
        Assert.True(await SingleInstance.SendAsync(name, ["https://example.com/2.zip"], TimeSpan.FromSeconds(5)));
        Assert.Equal(["https://example.com/2.zip"], await NextAsync());
    }

    [Fact]
    public async Task WhenTheFirstCopyHasClosed_TheNextOneRuns_AndThereIsNoOneToHandTo()
    {
        string name = "Tests." + Guid.NewGuid().ToString("N");
        SingleInstance.Claim(name)!.Dispose();

        using var next = SingleInstance.Claim(name);
        Assert.NotNull(next);
        Assert.False(await SingleInstance.SendAsync(name + ".nobody", ["x"], TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task TheBrowserHost_IsInstalledBesideTheApp_AndAnswersABrowser()
    {
        // Only hello: anything else would start the app beside it.
        Assert.True(File.Exists(BrowserHosts.InstalledHostPath));
        using var host = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(BrowserHosts.InstalledHostPath,
            ["chrome-extension://inocbgmnjnfnedkeefmhhpneeijhlccl/", "--parent-window=0"])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;

        var toHost = host.StandardInput.BaseStream;
        var fromHost = host.StandardOutput.BaseStream;
        await NativeMessaging.WriteAsync(toHost, "{\"type\":\"hello\",\"id\":\"1\"}"u8.ToArray(), Ct);
        var reply = BrowserReply.Parse((await NativeMessaging.ReadAsync(fromHost, NativeMessaging.MaxOutgoingBytes, Ct)
            .WaitAsync(TimeSpan.FromSeconds(30), Ct))!);
        Assert.Equal(("hello", "1", BrowserMessages.Protocol), (reply.Type, reply.Id, reply.Protocol!.Value));
        Assert.False(string.IsNullOrEmpty(reply.Version));

        // Nothing else was written for the browser, and closing the connection ends the host.
        host.StandardInput.Close();
        await host.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(0, host.ExitCode);
        Assert.Equal(-1, fromHost.ReadByte());
    }

    [Fact]
    public async Task TheBrowserHost_EndsWhenTheBrowserSendsSomethingThatIsntAMessage()
    {
        using var host = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(BrowserHosts.InstalledHostPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;

        await host.StandardInput.BaseStream.WriteAsync(new byte[] { 255, 255, 255, 255 }, Ct);
        await host.StandardInput.BaseStream.FlushAsync(Ct);
        await host.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal(1, host.ExitCode);
        Assert.Contains("longer than allowed", await host.StandardError.ReadToEndAsync(Ct));
    }

#if WINDOWS
    [Fact]
    public void ToastXml_HasTheTextAndButtons_Escaped()
    {
        var notification = new AppNotification("Download finished", "Tom & Jerry <1080p>.mp4")
        {
            Buttons = [new NotificationButton("Open", () => { }), new NotificationButton("Show \"in\" folder", () => { })],
        };

        var toast = XDocument.Parse(Platform.Windows.WindowsNotifications.ToastXml(notification)).Root!;

        Assert.Equal(["Download finished", "Tom & Jerry <1080p>.mp4"], toast.Descendants("text").Select(t => t.Value));
        Assert.Equal(["Open", "Show \"in\" folder"], toast.Descendants("action").Select(a => a.Attribute("content")!.Value));
        Assert.Equal(["button:0", "button:1"], toast.Descendants("action").Select(a => a.Attribute("arguments")!.Value));
        Assert.Empty(XDocument.Parse(Platform.Windows.WindowsNotifications.ToastXml(new AppNotification("A", "B"))).Descendants("actions"));
    }

    [Fact]
    public void ClickingAToast_RunsWhatWasClicked()
    {
        var clicked = new List<string>();
        var notification = new AppNotification("Download finished", "a.zip")
        {
            Clicked = () => clicked.Add("toast"),
            Buttons = [new NotificationButton("Open", () => clicked.Add("open")), new NotificationButton("Folder", () => clicked.Add("folder"))],
        };

        foreach (string arguments in new[] { "open", "button:1", "button:0", "button:7", "button:x", "" })
            Platform.Windows.WindowsNotifications.OnActivated(notification, arguments);

        Assert.Equal(["toast", "folder", "open", "toast", "toast", "toast"], clicked);
    }

    [Fact]
    public void StartingWithWindows_IsAValueThatRunsTheAppInTheNotificationArea()
    {
        // A key of the test's own, never the real Run key.
        string keyPath = @"Software\FileDownloadr.Tests\" + Guid.NewGuid().ToString("N");
        var startup = new Platform.Windows.WindowsStartWithSystem(keyPath, "FileDownloadr");
        try
        {
            Assert.True(startup.IsSupported);
            Assert.False(startup.IsEnabled);

            startup.SetEnabled(true);
            Assert.True(startup.IsEnabled);
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(keyPath)!)
            {
                Assert.Equal($"\"{Environment.ProcessPath}\" --tray", key.GetValue("FileDownloadr"));
            }

            startup.SetEnabled(false);
            startup.SetEnabled(false); // Already off.
            Assert.False(startup.IsEnabled);
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\FileDownloadr.Tests", throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void TheBrowserHosts_AreRegisteredForChromiumBrowsersAndFirefox_ThenRemoved()
    {
        // A key and folder of the test's own, never the browsers' real ones.
        string keyRoot = @"Software\FileDownloadr.Tests\" + Guid.NewGuid().ToString("N");
        string folder = Path.Combine(Path.GetTempPath(), "FileDownloadr.Tests", Guid.NewGuid().ToString("N"));
        var hosts = new Platform.Windows.WindowsBrowserHosts(folder, keyRoot);
        string ManifestOf(string browser)
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{keyRoot}\{browser}\NativeMessagingHosts\filedownloadr");
            return (string)key!.GetValue("")!;
        }

        try
        {
            hosts.Register(@"C:\Old\FileDownloadr.BrowserHost.exe");
            hosts.Register(@"C:\Program Files\FileDownloadr\FileDownloadr.BrowserHost.exe"); // The app moved.

            foreach (string browser in new[] { @"Google\Chrome", @"Microsoft\Edge", "Chromium" })
                Assert.Equal(Path.Combine(folder, "filedownloadr.chromium.json"), ManifestOf(browser));
            Assert.Equal(Path.Combine(folder, "filedownloadr.firefox.json"), ManifestOf("Mozilla"));

            using (var chromium = System.Text.Json.JsonDocument.Parse(File.ReadAllText(ManifestOf(@"Google\Chrome"))))
            {
                Assert.Equal(@"C:\Program Files\FileDownloadr\FileDownloadr.BrowserHost.exe", chromium.RootElement.GetProperty("path").GetString());
                Assert.True(chromium.RootElement.TryGetProperty("allowed_origins", out _));
            }

            using (var firefox = System.Text.Json.JsonDocument.Parse(File.ReadAllText(ManifestOf("Mozilla"))))
                Assert.True(firefox.RootElement.TryGetProperty("allowed_extensions", out _));

            hosts.Unregister();
            hosts.Unregister(); // Already gone.
            foreach (string browser in new[] { @"Google\Chrome", @"Microsoft\Edge", "Chromium", "Mozilla" })
                Assert.Null(Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{keyRoot}\{browser}\NativeMessagingHosts\filedownloadr"));
            Assert.Empty(Directory.GetFiles(folder));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\FileDownloadr.Tests", throwOnMissingSubKey: false);
            Directory.Delete(folder, recursive: true);
        }
    }
#endif
}
