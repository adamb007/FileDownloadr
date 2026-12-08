using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FileDownloadr.App.Tests.Infrastructure;
using FileDownloadr.App.ViewModels;
using FileDownloadr.App.Views;
using FileDownloadr.Core.Browser;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Files;
using FileDownloadr.Core.Queue;
using FileDownloadr.Core.Streams.Subtitles;
using FileDownloadr.Core.Tests.Infrastructure;
using FileDownloadr.Core.Tests.Streams.Remux;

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
        vm.SetWhenDone(WhenDone.ShutDown);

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
        Assert.Contains("When done:", texts);
        Assert.Contains("Shut down", texts);
        Assert.Contains("Pause all", texts);

        // What happens when everything has finished, with the choice ticked.
        Assert.Equal(["Do nothing", "Sleep", "Shut down"], CaptureMenu(window.FindControl<DropDownButton>("WhenDoneButton")!, "menu-when-done"));
        Assert.Equal(["Shut down"], Ticked(vm.WhenDoneChoices));
        vm.SetWhenDone(WhenDone.Nothing);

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
        var row = window.FindControl<ListBox>("CurrentList")!.ContainerFromIndex(1)!.GetVisualDescendants().OfType<ColumnsPanel>()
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
    public async Task MainWindow_ColumnsSortAndResize_AndSeveralRowsCanBeSelected()
    {
        using var h = new AppHarness([]);
        var vm = h.CreateViewModel(action => Dispatcher.UIThread.Post(action));
        await vm.LoadAsync();
        foreach (var item in SampleDownloads())
            vm.OnAddedOrChanged(item);
        var window = new MainWindow { DataContext = vm, Width = 1100, Height = 560 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var list = window.FindControl<ListBox>("CurrentList")!;
        var header = window.FindControl<ColumnHeaderRow>("CurrentHeader")!;

        // Pick a row, then sort by size from its header: the rows move and the same one stays selected.
        var talk = vm.CurrentDownloads.Single(r => r.Name == "talk.mp4");
        Click(window, list.ContainerFromItem(talk)!);
        Assert.Same(talk, vm.SelectedCurrent);
        Click(window, Named<Button>(header, "Header_size"));
        Assert.Equal(["archive", "report.pdf", "talk.mp4", "backup.zip", "ubuntu-24.04-desktop-amd64.iso"],
            vm.CurrentDownloads.Select(r => r.Name));
        Assert.Same(talk, list.SelectedItem);
        Assert.Same(talk, vm.SelectedCurrent);
        Assert.Contains("▲", Texts(window));

        // Ctrl+click adds a row to the selection; the toolbar and status bar act on both.
        var ubuntu = vm.CurrentDownloads[4];
        Click(window, list.ContainerFromItem(ubuntu)!, RawInputModifiers.Control);
        Assert.Equal([talk, ubuntu], vm.SelectedDownloads);
        Assert.Contains("2 selected", Texts(window));
        Assert.True(vm.PauseSelectedCommand.CanExecute(null));

        // Both stay selected when the list is sorted the other way.
        Click(window, Named<Button>(header, "Header_size"));
        Assert.Equal("ubuntu-24.04-desktop-amd64.iso", vm.CurrentDownloads[0].Name);
        Assert.Equal([ubuntu, talk], vm.SelectedDownloads);
        Assert.Equal([ubuntu, talk], list.SelectedItems!.Cast<DownloadViewModel>().OrderBy(vm.CurrentDownloads.IndexOf));
        Assert.Same(talk, vm.SelectedCurrent);

        // Drag the boundary between Size and Progress 40 pixels right: the rows follow the header.
        Visual Cell(int column) => list.ContainerFromIndex(0)!.GetVisualDescendants().OfType<ColumnsPanel>().First()
            .Children.First(c => ColumnsPanel.GetColumn(c) == column);
        double X(Visual control) => control.TranslatePoint(default, window)!.Value.X;
        var progressHeader = Named<Button>(header, "Header_progress");
        var speedHeader = Named<Button>(header, "Header_speed");
        var (headerX, speedX, cellX, speedCellX) = (X(progressHeader), X(speedHeader), X(Cell(2)), X(Cell(3)));
        var grip = Named<Border>(header, "Grip_progress");
        var from = Centre(grip, window);
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(from + new Point(20, 0), RawInputModifiers.LeftMouseButton);
        window.MouseMove(from + new Point(40, 0), RawInputModifiers.LeftMouseButton);
        window.MouseUp(from + new Point(40, 0), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal((210, 130), (vm.CurrentColumns["size"].Width, vm.CurrentColumns["progress"].Width));
        Assert.Equal(headerX + 40, X(progressHeader), 0.5);
        Assert.Equal(cellX + 40, X(Cell(2)), 0.5);
        Assert.Equal(speedX, X(speedHeader), 0.5); // Columns further along stay put.
        Assert.Equal(speedCellX, X(Cell(3)), 0.5);
        Assert.Equal("size=210;progress=130;speed=120;timeLeft=90;status=100",
            new Services.SettingsStore(h.SettingsPath).Load().CurrentColumnWidths);
        Assert.Equal([ubuntu, talk], vm.SelectedDownloads); // Dragging didn't touch the selection.

        Capture(window, "main-sorted-selected");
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
    public async Task AddDownloadDialog_OffersAStreamsQualities_AskingOnTheUiThread()
    {
        using var h = new AppHarness([]);
        h.Engine.Streams.Add("/films/show/master.m3u8", SampleStream.Master(
            (360, 800_000, SampleStream.H264Aac), (1080, 5_000_000, SampleStream.H264Aac), (720, 2_500_000, SampleStream.H264Aac)));
        SampleStream.Serve(h.Engine.Streams, "/films/show/720p/", 2);
        // Answers come a moment later, as from a real server, so the engine carries on on another thread.
        h.Engine.Streams.Delay = _ => TimeSpan.FromMilliseconds(5);
        Directory.CreateDirectory(h.Engine.DownloadDirectory);
        await File.WriteAllTextAsync(Path.Combine(h.Engine.DownloadDirectory, "show.mp4"), "already here");
        h.Dialogs.ChooseAnswer = "Keep both";
        h.Dialogs.IsOnUiThread = Dispatcher.UIThread.CheckAccess;
        var manager = await DownloadManager.LoadAsync(h.Engine.Engine);
        var settings = new Services.AppSettings
        {
            DownloadFolder = h.Engine.DownloadDirectory, SortIntoFolders = false, IfFileExists = Services.FileExistsPreference.Ask,
        };
        var add = new AddDownloadViewModel(manager, h.Dialogs, settings, FakeStreamServer.Url("/films/show/master.m3u8").ToString());
        var offTheUiThread = new List<string>();
        add.PropertyChanged += (_, e) =>
        {
            if (!Dispatcher.UIThread.CheckAccess())
                offTheUiThread.Add(e.PropertyName!);
        };
        var window = new AddDownloadWindow { DataContext = add };
        window.Show();

        var adding = add.AddCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => add.IsChoosingQuality);
        Dispatcher.UIThread.RunJobs();
        var texts = Capture(window, "add-download-quality");

        Assert.Contains("Quality", texts);
        Assert.Contains(add.Qualities[0].Label, texts); // The best, chosen to start with.
        Assert.StartsWith("1080p", add.Qualities[0].Label, StringComparison.Ordinal);
        Assert.Contains("This link is a video stream. Choose the quality, then click Add to save it.", texts);
        Assert.DoesNotContain("Checking the link…", texts);
        Assert.False(window.FindControl<TextBox>("UrlBox")!.IsEnabled);
        Assert.True(window.FindControl<ComboBox>("QualityBox")!.IsFocused);
        AssertButtonsMatch(window, "Add", "Cancel");

        add.SelectedQuality = add.Qualities.Single(q => q.Variant.Height == 720);
        await add.AddCommand.ExecuteAsync(null);
        await adding;

        Assert.Empty(offTheUiThread);
        Assert.Single(h.Dialogs.Questions); // Whether to replace the show.mp4 already there...
        Assert.Equal(0, h.Dialogs.AskedOffTheUiThread); // ...asked on the UI thread, as dialogs must be.
        Assert.Equal(720, add.Added!.Stream!.Height);
        Assert.False(window.IsVisible); // Closed once added.
        await manager.DisposeAsync();
    }

    [AvaloniaFact]
    public async Task MainWindow_ShowsStreamsBeingDownloadedRecordedAndJoined()
    {
        using var h = new AppHarness([]);
        var vm = h.CreateViewModel(action => Dispatcher.UIThread.Post(action));
        await vm.LoadAsync();
        foreach (var item in SampleStreams())
            vm.OnAddedOrChanged(item);
        vm.SelectedCurrent = vm.CurrentDownloads.Single(r => r.Name == "evening-news.mp4");

        var window = new MainWindow { DataContext = vm, Width = 1100, Height = 420 };
        window.Show();
        var texts = Capture(window, "main-streams");

        Assert.Contains("Recording", texts);
        Assert.Contains("Joining", texts);
        Assert.Contains("Recording live (720p). Stop recording to save it.", texts);
        Assert.Contains("Joining the pieces into one file", texts);
        Assert.Contains("Stream · 1080p · media.example.com", texts);
        Assert.Contains($"{Services.Format.Bytes(62 * 1024 * 1024)} of ~{Services.Format.Bytes(169 * 1024 * 1024)}", texts);
        Assert.Contains("Stop recording", texts); // On the toolbar, for the selected recording.

        var row = window.FindControl<ListBox>("CurrentList")!.ContainerFromItem(vm.SelectedCurrent)!.GetVisualDescendants().OfType<ColumnsPanel>()
            .First(g => g.ContextMenu is not null);
        row.ContextMenu!.Open(row);
        Dispatcher.UIThread.RunJobs();
        Assert.True(row.ContextMenu.Items.OfType<MenuItem>().Single(m => m.Header as string == "Stop recording").IsVisible);
        row.ContextMenu.Close();

        vm.SelectedCurrent = vm.CurrentDownloads.Single(r => r.Name == "big-buck-bunny.mp4");
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain("Stop recording", Texts(window));

        await vm.ShutdownAsync();
        window.Close();
    }

    private static IEnumerable<DownloadItem> SampleStreams()
    {
        const long MB = 1024 * 1024;
        var created = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        DownloadItem Item(string url, string name, DownloadStatus status, StreamDetails stream) => new()
        {
            Id = Guid.NewGuid(),
            Url = new Uri(url),
            FileName = name,
            DestinationDirectory = @"C:\Users\Me\Downloads",
            Status = status,
            SupportsResume = true,
            CreatedAt = created,
            Stream = stream,
        };

        yield return Item("https://live.example.com/news/index.m3u8", "evening-news.mp4", DownloadStatus.Downloading,
            new StreamDetails { Height = 720, IsLive = true, Stage = StreamStage.Recording }) with
        {
            DownloadedBytes = 84 * MB, BytesPerSecond = 1.2 * MB, ActiveConnections = 1,
        };
        yield return Item("https://media.example.com/films/big-buck-bunny/master.m3u8", "big-buck-bunny.mp4", DownloadStatus.Downloading,
            new StreamDetails { Height = 1080, Stage = StreamStage.Downloading }) with
        {
            DownloadedBytes = 62 * MB, TotalBytes = 169 * MB, BytesPerSecond = 8.4 * MB, ActiveConnections = 8,
        };
        yield return Item("https://media.example.com/talks/lecture/master.m3u8", "lecture.mp4", DownloadStatus.Downloading,
            new StreamDetails { Height = 720, Stage = StreamStage.Joining, JoinedFraction = 0.4 }) with
        {
            DownloadedBytes = 310 * MB, TotalBytes = 310 * MB,
        };
        yield return Item("https://live.example.com/concert/index.m3u8", "concert.mp4", DownloadStatus.Paused,
            new StreamDetails { Height = 1080, FrameRate = 60, IsLive = true }) with
        {
            DownloadedBytes = 1_240 * MB,
        };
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
    public async Task AddDownloadDialog_FromTheBrowser_ShowsItsNameSizeAndSite()
    {
        using var h = new AppHarness([]);
        var manager = await DownloadManager.LoadAsync(h.Engine.Engine);
        var download = BrowserDownload.Parse(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "download",
            url = "https://downloads.example.com/releases/editor-setup-4.2.exe",
            fileName = "editor-setup-4.2.exe",
            fileSize = 88_604_672,
            pageUrl = "https://www.example.com/editor/download",
        }));
        var add = AddDownloadViewModel.FromBrowser(manager, h.Dialogs,
            new Services.AppSettings { DownloadFolder = @"C:\Users\Me\Downloads", SortIntoFolders = true }, download);

        var window = new AddDownloadWindow { DataContext = add };
        window.Show();
        var texts = Capture(window, "add-download-browser");

        Assert.Contains("84.5 MB, from www.example.com", texts);
        Assert.Equal("editor-setup-4.2.exe", window.GetVisualDescendants().OfType<TextBox>().Select(t => t.Text).ElementAt(2));
        Assert.Contains("Goes in the Programs subfolder (sorted by type)", texts);
        window.Close();
        await manager.DisposeAsync();
    }

    [AvaloniaFact]
    public void SettingsDialog_ShowsTheCurrentSettings()
    {
        var platform = new FakePlatform { IsEnabled = true };
        var current = new Services.AppSettings
        {
            DownloadFolder = @"D:\Downloads",
            Connections = 6,
            ShowNotifications = false,
            IgnoredSites = ["intranet.example", "updates.example.com"],
        };
        var settings = new SettingsViewModel(current, new FakeDialogs(), platform.Services);
        var window = new SettingsWindow { DataContext = settings };
        window.Show();
        var texts = Capture(window, "settings");

        var boxes = window.GetVisualDescendants().OfType<NumericUpDown>().Select(n => n.Value).ToList();
        Assert.Equal([6m, 3m], boxes);
        Assert.Contains("Keep running in the notification area when the window is closed", texts);
        Assert.Contains("Show a notification when a download finishes or fails", texts);
        Assert.Contains("Start FileDownloadr when I sign in", texts);
        var checks = window.GetVisualDescendants().OfType<CheckBox>().ToDictionary(c => c.Name!, c => c.IsChecked);
        Assert.Equal(true, checks["CloseToTrayBox"]);
        Assert.Equal(false, checks["NotificationsBox"]);
        Assert.Equal(true, checks["StartWithSystemBox"]);
        AssertButtonsMatch(window, "Save", "Cancel");

        // The folder, and the subfolders downloads are sorted into.
        window.FindControl<TabControl>("Pages")!.SelectedIndex = 1;
        texts = Capture(window, "settings-folders");
        var textBoxes = window.GetVisualDescendants().OfType<TextBox>().Select(t => t.Text).ToList();
        Assert.Equal(@"D:\Downloads", textBoxes[0]);
        Assert.Equal(FileCategories.Defaults.SelectMany(c => new[] { c.Folder, c.Extensions }), textBoxes.Skip(1));
        Assert.Contains("Sort downloads into subfolders by file type", texts);
        Assert.Equal(true, window.FindControl<CheckBox>("SortIntoFoldersBox")!.IsChecked);
        Assert.Equal([true, false, false], new[] { "RenameOption", "ReplaceOption", "AskOption" }
            .Select(name => window.FindControl<RadioButton>(name)!.IsChecked));
        Assert.Contains("If a file with the same name is already there", texts);
        settings.AskIfFileExists = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([false, false, true], new[] { "RenameOption", "ReplaceOption", "AskOption" }
            .Select(name => window.FindControl<RadioButton>(name)!.IsChecked));

        // How streams are saved: as one video file unless the user picks their own format.
        window.FindControl<TabControl>("Pages")!.SelectedIndex = 2;
        texts = Capture(window, "settings-streams");
        Assert.Contains("As one video file (recommended)", texts);
        Assert.Contains("In the stream's own format", texts);
        string[] streamOptions = ["RemuxStreamsOption", "KeepStreamFormatOption"];
        Assert.Equal([true, false], streamOptions.Select(name => window.FindControl<RadioButton>(name)!.IsChecked));
        Click(window, window.FindControl<RadioButton>("KeepStreamFormatOption")!);
        Assert.Equal(StreamOutput.Original, settings.StreamOutput);
        Assert.Equal([false, true], streamOptions.Select(name => window.FindControl<RadioButton>(name)!.IsChecked));

        // Subtitles: not saved unless the user asks.
        Assert.Contains("Subtitles", texts);
        string[] subtitleOptions = ["NoSubtitlesOption", "SubtitlesAsSentOption", "SubtitlesAsSrtOption"];
        Assert.Equal([true, false, false], subtitleOptions.Select(name => window.FindControl<RadioButton>(name)!.IsChecked));
        Click(window, window.FindControl<RadioButton>("SubtitlesAsSrtOption")!);
        Assert.Equal(SubtitleOutput.Srt, settings.Subtitles);
        Assert.Equal([false, false, true], subtitleOptions.Select(name => window.FindControl<RadioButton>(name)!.IsChecked));

        // The browser: its downloads taken by type, size, site and key, with the Add dialog first.
        window.FindControl<TabControl>("Pages")!.SelectedIndex = 3;
        texts = Capture(window, "settings-browser");
        Assert.Contains("Take over downloads from the browser", texts);
        Assert.Contains("Show the Add Download dialog first", texts);
        Assert.Contains("Downloads from YouTube are always left to the browser.", texts);
        Assert.Equal(true, window.FindControl<CheckBox>("TakeOverBrowserBox")!.IsChecked);
        Assert.Equal(true, window.FindControl<CheckBox>("ConfirmBrowserBox")!.IsChecked);
        Assert.Equal(BrowserRules.DefaultFileTypes, window.FindControl<TextBox>("BrowserFileTypesBox")!.Text);
        Assert.Equal("intranet.example" + Environment.NewLine + "updates.example.com", window.FindControl<TextBox>("IgnoredSitesBox")!.Text);
        Assert.Equal("Alt", ((BypassKeyChoice)window.FindControl<ComboBox>("BypassKeyBox")!.SelectedItem!).Label);
        Click(window, window.FindControl<CheckBox>("TakeOverBrowserBox")!);
        Assert.False(settings.TakeOverBrowserDownloads);
        Assert.False(window.FindControl<CheckBox>("ConfirmBrowserBox")!.IsEffectivelyEnabled);
        Assert.False(window.FindControl<TextBox>("IgnoredSitesBox")!.IsEffectivelyEnabled);
        Capture(window, "settings-browser-off");
        Click(window, window.FindControl<CheckBox>("TakeOverBrowserBox")!);
        Assert.True(settings.TakeOverBrowserDownloads);

        window.FindControl<TabControl>("Pages")!.SelectedIndex = 1;
        Dispatcher.UIThread.RunJobs();

        // A category that can't be used: Save says why and leaves the window open.
        settings.AddCategoryCommand.Execute(null);
        settings.Categories[^1].Folder = "Disc/images";
        settings.Categories[^1].Extensions = "iso";
        Click(window, window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Save"));
        Assert.True(window.IsVisible);
        texts = Capture(window, "settings-error");
        Assert.Contains("\"Disc/images\" can't be used as a folder name.", texts);
        window.Close();

        // Where the computer can't do these, they aren't offered.
        var unsupported = new SettingsWindow { DataContext = new SettingsViewModel(current, new FakeDialogs(), Platform.PlatformServices.Unsupported) };
        unsupported.Show();
        texts = Capture(unsupported, "settings-unsupported");
        Assert.DoesNotContain("Start FileDownloadr when I sign in", texts);
        Assert.DoesNotContain("Show a notification when a download finishes or fails", texts);
        Assert.Contains("Keep running in the notification area when the window is closed", texts);
        unsupported.Close();
    }

    [AvaloniaFact]
    public void CountdownWindow_CountsDownBeforeShuttingDown()
    {
        var countdown = new CountdownViewModel("Shutting down", left => $"All downloads have finished. The computer will shut down in {left}.", "Shut down now", 60);
        var window = new CountdownWindow { DataContext = countdown };
        window.Show();
        var texts = Capture(window, "countdown");

        Assert.Contains("Shutting down", texts);
        Assert.Contains("All downloads have finished. The computer will shut down in 60 seconds.", texts);
        AssertButtonsMatch(window, "Shut down now", "Cancel");
        Assert.True(window.FindControl<Button>("CancelButton")!.IsDefault); // Enter cancels rather than shutting down.
        Assert.True(window.Topmost);

        countdown.Tick();
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("All downloads have finished. The computer will shut down in 59 seconds.", Texts(window));

        window.FindControl<Button>("CancelButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.False(window.GoAhead);
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public void TheAppIcon_IsAWhiteArrowOnBlue()
    {
        Directory.CreateDirectory(ScreenshotFolder);
        string path = Path.Combine(ScreenshotFolder, "app-icon.png");
        AppIcon.SavePng(path, 256);
        using var icon = new Bitmap(path);
        Assert.Equal(new PixelSize(256, 256), icon.PixelSize);

        using var small = AppIcon.Render(64);
        var pixels = new byte[64 * 64 * 4];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            small.CopyPixels(new PixelRect(0, 0, 64, 64), handle.AddrOfPinnedObject(), pixels.Length, 64 * 4);
        }
        finally
        {
            handle.Free();
        }

        (byte B, byte G, byte R, byte A) At(int x, int y)
        {
            int i = (y * 64 + x) * 4;
            return (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]);
        }

        Assert.Equal(0, At(0, 0).A); // The rounded corner is see-through.
        Assert.Equal((255, 255, 255, 255), At(32, 20)); // The arrow.
        var background = At(8, 32);
        Assert.True(background.B > 150 && background.R < 80, $"Expected blue, got {background}.");
    }

    [AvaloniaFact]
    public void ConfirmAndSpeedLimitDialogs_Render()
    {
        var confirm = new ConfirmWindow("Remove download", "Remove \u201cbig.iso\u201d? The 1.2 GB downloaded so far will be deleted.", "Remove");
        confirm.Show();
        Assert.Contains("Remove", Capture(confirm, "confirm"));
        AssertButtonsMatch(confirm, "Remove", "Cancel");
        confirm.Close();

        var exists = new ConfirmWindow("File already exists",
            "\u201creport.pdf\u201d is already in C:\\Users\\Me\\Downloads\\Documents.\n\n" +
            "Replace it with this download, or keep both and save this one as \u201creport (1).pdf\u201d?",
            "Replace", "Keep both");
        exists.Show();
        Assert.Contains("Keep both", Capture(exists, "file-exists"));
        AssertButtonsMatch(exists, "Replace", "Keep both", "Cancel");
        var cancel = exists.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Cancel");
        Assert.True(cancel.IsDefault && cancel.IsCancel);
        exists.Close();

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
        return Texts(window);
    }

    private static T Named<T>(Visual parent, string name) where T : Control =>
        parent.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static Point Centre(Visual control, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    /// <summary>Clicks a control with the mouse, as a person would; for a row, near the start of its name.</summary>
    private static void Click(Window window, Visual control, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        var point = control is ListBoxItem
            ? control.TranslatePoint(new Point(40, control.Bounds.Height / 2), window)!.Value
            : Centre(control, window);
        window.MouseDown(point, MouseButton.Left, modifiers);
        window.MouseUp(point, MouseButton.Left, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    private static List<string> Texts(Window window) => window.GetVisualDescendants().OfType<TextBlock>()
        .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text))
        .Select(t => t.Text!)
        .ToList();

    private static List<string> Ticked(IEnumerable<MenuChoice> choices) => [.. choices.Where(c => c.IsSelected).Select(c => c.Label)];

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
