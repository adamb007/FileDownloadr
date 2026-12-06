using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FileDownloadr.App.Tests.Infrastructure;
using FileDownloadr.App.ViewModels;
using FileDownloadr.App.Views;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Queue;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.App.Tests;

/// <summary>
/// Renders the real windows headless, checks what they show, and saves screenshots (light and dark) to the
/// test output's <c>screenshots</c> folder for a person to look at.
/// </summary>
public class WindowRenderingTests
{
    private static readonly string ScreenshotFolder = Path.Combine(AppContext.BaseDirectory, "screenshots");

    [AvaloniaFact]
    public async Task MainWindow_ShowsEveryKindOfDownload()
    {
        using var h = new AppHarness([]);
        var vm = h.CreateViewModel(action => Dispatcher.UIThread.Post(action));
        await vm.LoadAsync();
        foreach (var item in SampleDownloads())
            vm.Downloads.Add(new DownloadViewModel(item, vm));
        vm.SelectedDownload = vm.Downloads[0];
        vm.SelectedSpeedLimit = SpeedLimitOption.Presets[5];

        var window = new MainWindow { DataContext = vm, Width = 1100, Height = 560 };
        window.Show();
        var texts = Capture(window, "main");

        Assert.Contains("ubuntu-24.04-desktop-amd64.iso", texts);
        Assert.Contains("Downloading", texts);
        Assert.Contains("Interrupted", texts);
        Assert.Contains("Done", texts);
        Assert.Contains("Failed", texts);
        Assert.Contains("Access denied by the server (403). The link may have expired or require a login.", texts);
        Assert.Contains("2 downloading \u00b7 1 queued \u00b7 1 failed", texts);
        Assert.Contains("Limit " + Services.Format.Speed(1024 * 1024), texts);
        await vm.ShutdownAsync();
        window.Close();
    }

    [AvaloniaFact]
    public async Task MainWindow_WithNoDownloads_SaysHowToAddOne()
    {
        using var h = new AppHarness([]);
        var vm = h.CreateViewModel(action => Dispatcher.UIThread.Post(action));
        await vm.LoadAsync();

        var window = new MainWindow { DataContext = vm, Width = 1000, Height = 420 };
        window.Show();
        var texts = Capture(window, "main-empty");

        Assert.Contains("No downloads yet", texts);
        await vm.ShutdownAsync();
        window.Close();
    }

    [AvaloniaFact]
    public async Task AddDownloadDialog_ShowsProblemsWithTheLink()
    {
        using var h = new AppHarness([]);
        var manager = await DownloadManager.LoadAsync(h.Engine.Engine);
        var add = new AddDownloadViewModel(manager, h.Dialogs, new Services.AppSettings { DownloadFolder = @"C:\Users\Me\Downloads" }, "not a link");
        await add.AddCommand.ExecuteAsync(null);

        var window = new AddDownloadWindow { DataContext = add };
        window.Show();
        var texts = Capture(window, "add-download");

        Assert.Contains("Enter a link that starts with http:// or https://", texts);
        window.Close();
        await manager.DisposeAsync();
    }

    [AvaloniaFact]
    public void SettingsDialog_ShowsTheCurrentSettings()
    {
        var settings = new SettingsViewModel(new Services.AppSettings { DownloadFolder = @"D:\Downloads", Connections = 6 }, new FakeDialogs());
        var window = new SettingsWindow { DataContext = settings };
        window.Show();
        Capture(window, "settings");

        var boxes = window.GetVisualDescendants().OfType<NumericUpDown>().Select(n => n.Value).ToList();
        Assert.Equal([6m, 3m], boxes);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBox>(), t => t.Text == @"D:\Downloads");
        window.Close();
    }

    [AvaloniaFact]
    public void ConfirmAndSpeedLimitDialogs_Render()
    {
        var confirm = new ConfirmWindow("Remove download", "Remove \u201cbig.iso\u201d? The 1.2 GB downloaded so far will be deleted.", "Remove");
        confirm.Show();
        Assert.Contains("Remove", Capture(confirm, "confirm"));
        confirm.Close();

        var limit = new SpeedLimitWindow("big.iso", SpeedLimitOption.Presets[2]);
        limit.Show();
        Capture(limit, "speed-limit");
        Assert.Equal(SpeedLimitOption.Presets[2], limit.GetVisualDescendants().OfType<ComboBox>().Single().SelectedItem);
        limit.Close();
    }

    /// <summary>Saves light and dark screenshots and returns all the text on show.</summary>
    private static List<string> Capture(Window window, string name)
    {
        Directory.CreateDirectory(ScreenshotFolder);
        foreach (var (variant, suffix) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") })
        {
            Application.Current!.RequestedThemeVariant = variant;
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            frame.Save(Path.Combine(ScreenshotFolder, $"{name}-{suffix}.png"), PngBitmapEncoderOptions.Default);
        }

        Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
        return window.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text))
            .Select(t => t.Text!)
            .ToList();
    }

    private static IEnumerable<DownloadItem> SampleDownloads()
    {
        const long MB = 1024 * 1024;
        var created = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        DownloadItem Item(string url, string name, DownloadStatus status) => new()
        {
            Id = Guid.NewGuid(),
            Url = new Uri(url),
            FileName = name,
            DestinationDirectory = @"C:\Users\Me\Downloads",
            Status = status,
            SupportsResume = true,
            CreatedAt = created,
        };

        yield return Item("https://releases.example.com/24.04/ubuntu-24.04-desktop-amd64.iso", "ubuntu-24.04-desktop-amd64.iso", DownloadStatus.Downloading) with
        {
            DownloadedBytes = 2_400 * MB, TotalBytes = 5_900 * MB, BytesPerSecond = 13.6 * MB, ActiveConnections = 8,
        };
        yield return Item("https://cdn.example.org/videos/talk.mp4", "talk.mp4", DownloadStatus.Downloading) with
        {
            DownloadedBytes = 310 * MB, TotalBytes = 820 * MB, BytesPerSecond = 0.98 * MB, ActiveConnections = 4, SpeedLimit = 1 * MB,
        };
        yield return Item("https://stream.example.net/live/archive", "archive", DownloadStatus.Queued);
        yield return Item("https://files.example.com/backup.zip", "backup.zip", DownloadStatus.Paused) with
        {
            DownloadedBytes = 142 * MB, TotalBytes = 1_024 * MB, WasInterrupted = true,
        };
        yield return Item("https://github.com/jqlang/jq/releases/download/jq-1.8.1/jq-windows-amd64.exe", "jq-windows-amd64.exe", DownloadStatus.Completed) with
        {
            DownloadedBytes = 2 * MB, TotalBytes = 2 * MB, FinalPath = @"C:\Users\Me\Downloads\jq-windows-amd64 (1).exe",
        };
        yield return Item("https://private.example.com/report.pdf?token=expired", "report.pdf", DownloadStatus.Failed) with
        {
            DownloadedBytes = 0, TotalBytes = 3 * MB, Error = "Access denied by the server (403). The link may have expired or require a login.",
        };
    }
}
