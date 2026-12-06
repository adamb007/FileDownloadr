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
            vm.OnAddedOrChanged(item);
        vm.SelectedCurrent = vm.CurrentDownloads[0];
        await vm.SetOverallSpeedLimitAsync(5 * 1024 * 1024);

        var window = new MainWindow { DataContext = vm, Width = 1100, Height = 560 };
        window.Show();
        var texts = Capture(window, "main");

        Assert.Contains("Current downloads", texts);
        Assert.Contains("Completed downloads", texts);
        Assert.Contains("5", texts); // Count badges.
        Assert.Contains("2", texts);
        Assert.Contains("ubuntu-24.04-desktop-amd64.iso", texts);
        Assert.Contains("Downloading", texts);
        Assert.Contains("Interrupted", texts);
        Assert.Contains("Failed", texts);
        Assert.DoesNotContain("jq-windows-amd64 (1).exe", texts); // On the other tab.
        Assert.Contains("Access denied by the server (403). The link may have expired or require a login.", texts);
        Assert.Contains("2 downloading \u00b7 1 queued \u00b7 1 failed", texts);
        Assert.Contains("Limit " + Services.Format.Speed(1024 * 1024), texts);
        Assert.Contains("5 MB/s", texts);
        Assert.Contains("3 at a time", texts);
        Assert.Contains("Pause all", texts);

        // The overall speed limit menu, with the current limit ticked.
        var menuTexts = CaptureMenu(window.FindControl<DropDownButton>("OverallSpeedLimitButton")!, "menu-speed-limit");
        Assert.Equal([.. SpeedLimitOption.Presets.Select(p => p.Label), "Custom\u2026"], menuTexts);

        vm.SelectedTab = MainWindowViewModel.CompletedTab;
        vm.SelectedCompleted = vm.CompletedDownloads[0];
        texts = Capture(window, "main-completed");

        Assert.Contains("jq-windows-amd64 (1).exe", texts);
        Assert.Contains(@"C:\Users\Me\Downloads", texts);
        Assert.Contains("Clear list", texts);
        Assert.DoesNotContain("Pause all", texts);
        Assert.DoesNotContain("ubuntu-24.04-desktop-amd64.iso", texts);

        // A download's own speed limit, from the toolbar.
        vm.SelectedTab = MainWindowViewModel.CurrentTab;
        vm.SelectedCurrent = vm.CurrentDownloads[1];
        CaptureMenu(window.FindControl<DropDownButton>("SelectedSpeedLimitButton")!, "menu-download-speed-limit");
        Assert.Equal(["1 MB/s"], vm.SelectedDownload!.SpeedLimitChoices.Where(c => c.IsSelected).Select(c => c.Label));

        // And from the row's right-click menu.
        var row = window.FindControl<ListBox>("CurrentList")!.ContainerFromIndex(1)!.GetVisualDescendants().OfType<Grid>()
            .First(g => g.ContextMenu is not null);
        row.ContextMenu!.Open(row);
        Dispatcher.UIThread.RunJobs();
        var speedMenu = row.ContextMenu.Items.OfType<MenuItem>().Single(m => m.Header as string == "Speed limit");
        speedMenu.Open();
        Dispatcher.UIThread.RunJobs();
        var entries = Enumerable.Range(0, speedMenu.ItemCount).Select(i => (MenuItem)speedMenu.ContainerFromIndex(i)!).ToList();
        Assert.Equal(vm.SelectedDownload.SpeedLimitChoices.Select(c => c.Command), entries.Select(e => e.Command));
        row.ContextMenu.Close();
        Dispatcher.UIThread.RunJobs();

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
        Assert.DoesNotContain("0", texts); // No count badges.

        vm.SelectedTab = MainWindowViewModel.CompletedTab;
        Assert.Contains("No finished downloads", Capture(window, "main-completed-empty"));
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
        Assert.Contains("Start now", window.GetVisualDescendants().OfType<CheckBox>().Single().Content as string);
        AssertButtonsMatch(window, "Add", "Cancel");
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

        var custom = new CustomSpeedLimitViewModel("“big.iso”", 2_621_440);
        var limit = new CustomSpeedLimitWindow { DataContext = custom };
        limit.Show();
        Assert.Contains("Limit the speed of “big.iso” to:", Capture(limit, "custom-speed-limit"));
        Assert.Equal(2.5m, limit.GetVisualDescendants().OfType<NumericUpDown>().Single().Value);
        Assert.Equal("MB/s", limit.GetVisualDescendants().OfType<ComboBox>().Single().SelectedItem);
        AssertButtonsMatch(limit, "Set limit", "Cancel");

        custom.Amount = 0; // Not a usable limit.
        Dispatcher.UIThread.RunJobs();
        Assert.False(limit.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Set limit").IsEnabled);
        limit.Close();
    }

    /// <summary>The dialog's buttons are the same size, with their text centred.</summary>
    private static void AssertButtonsMatch(Window window, params string[] labels)
    {
        var buttons = labels
            .Select(label => window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == label))
            .ToList();
        Assert.All(buttons, b => Assert.Equal(buttons[0].Bounds.Size, b.Bounds.Size));
        foreach (var button in buttons)
        {
            var text = button.GetVisualDescendants().OfType<TextBlock>().Single();
            var offset = text.TranslatePoint(new Point(0, 0), button)!.Value;
            double left = offset.X, right = button.Bounds.Width - offset.X - text.Bounds.Width;
            Assert.True(Math.Abs(left - right) <= 2, $"“{button.Content}” text isn't centred ({left:0} left, {right:0} right).");
        }
    }

    /// <summary>Opens a drop-down button's menu, saves screenshots of it, and returns its entries.</summary>
    private static List<string> CaptureMenu(DropDownButton button, string name)
    {
        var flyout = (MenuFlyout)button.Flyout!;
        flyout.ShowAt(button);
        Dispatcher.UIThread.RunJobs();
        try
        {
            // The menu is in a popup, which is a top level of its own.
            var root = TopLevel.GetTopLevel(flyout.Popup.Child)!;
            Directory.CreateDirectory(ScreenshotFolder);
            foreach (var (variant, suffix) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") })
            {
                Application.Current!.RequestedThemeVariant = variant;
                Dispatcher.UIThread.RunJobs();
                using var frame = root.CaptureRenderedFrame();
                frame?.Save(Path.Combine(ScreenshotFolder, $"{name}-{suffix}.png"), PngBitmapEncoderOptions.Default);
            }

            Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
            return [.. root.GetVisualDescendants().OfType<MenuItem>().Select(m => ((MenuChoice)m.DataContext!).Label)];
        }
        finally
        {
            flyout.Hide();
            Dispatcher.UIThread.RunJobs();
        }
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
            CompletedAt = created.AddDays(-2),
        };
        yield return Item("https://downloads.example.com/tools/setup-4.2.msi", "setup-4.2.msi", DownloadStatus.Completed) with
        {
            DownloadedBytes = 48 * MB, TotalBytes = 48 * MB, FinalPath = @"D:\Installers\setup-4.2.msi",
            CompletedAt = created.AddMinutes(-20),
        };
        yield return Item("https://private.example.com/report.pdf?token=expired", "report.pdf", DownloadStatus.Failed) with
        {
            DownloadedBytes = 0, TotalBytes = 3 * MB, Error = "Access denied by the server (403). The link may have expired or require a login.",
        };
    }
}
