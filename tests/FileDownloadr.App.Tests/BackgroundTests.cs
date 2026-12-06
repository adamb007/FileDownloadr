using System.Net;
using FileDownloadr.App.Services;
using FileDownloadr.App.Tests.Infrastructure;
using FileDownloadr.App.ViewModels;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.App.Tests;

/// <summary>
/// The app working in the background: notifications, the notification-area icon, sleep or shut down when downloads
/// finish, starting when the user signs in, and links passed on by a second copy.
/// </summary>
public class BackgroundTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AFinishedDownload_IsAnnounced_WhenTheAppIsntInFront()
    {
        var content = TestData.RandomBytes(50_000);
        using var h = new AppHarness(content);
        h.AnswerAddDialog("song.mp3");
        var vm = await h.LoadViewModelAsync();

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        var notification = Assert.Single(h.Platform.Notifications);
        Assert.Equal("Download finished", notification.Title);
        Assert.Equal("song.mp3", notification.Message);
        Assert.Equal(["Open", "Show in folder"], notification.Buttons.Select(b => b.Label));

        string saved = Path.Combine(h.Engine.DownloadDirectory, "song.mp3");
        notification.Buttons[0].Clicked();
        Assert.Equal([saved], h.Dialogs.OpenedFiles);
        notification.Buttons[1].Clicked();
        Assert.Equal([h.Engine.DownloadDirectory], h.Dialogs.OpenedFolders);

        // Clicking the notification itself shows the download in the window.
        vm.SelectedTab = MainWindowViewModel.CurrentTab;
        notification.Clicked!();
        Assert.Equal(1, h.Dialogs.MainWindowShown);
        Assert.Equal(MainWindowViewModel.CompletedTab, vm.SelectedTab);
        Assert.Same(vm.CompletedDownloads[0], vm.SelectedDownload);
        await vm.ShutdownAsync();
    }

    [Theory]
    [InlineData(true, true)] // The user is looking at the window.
    [InlineData(false, false)] // Switched off in Settings.
    public async Task FinishedDownloads_AreNotAnnounced_WhenNotWanted(bool appInFront, bool notificationsOn)
    {
        using var h = new AppHarness(TestData.RandomBytes(20_000));
        new SettingsStore(h.SettingsPath).Save(new AppSettings { DownloadFolder = h.Engine.DownloadDirectory, ShowNotifications = notificationsOn });
        h.Dialogs.IsAppInFront = appInFront;
        h.AnswerAddDialog("file.bin");
        var vm = await h.LoadViewModelAsync();

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        Assert.Empty(h.Platform.Notifications);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task AFailedDownload_IsAnnounced_AndCanBeTriedAgainFromTheNotification()
    {
        var content = TestData.RandomBytes(30_000);
        using var h = new AppHarness(content);
        h.Server.FailAllDownloads(new Fault.Status(HttpStatusCode.Forbidden));
        h.AnswerAddDialog("report.pdf");
        var vm = await h.LoadViewModelAsync();

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CurrentDownloads.SingleOrDefault()?.IsFailed == true);

        var notification = Assert.Single(h.Platform.Notifications);
        Assert.Equal("Download failed", notification.Title);
        Assert.StartsWith("report.pdf: ", notification.Message, StringComparison.Ordinal);
        Assert.Contains("403", notification.Message, StringComparison.Ordinal);

        h.Server.Faults = null;
        Assert.Equal("Try again", Assert.Single(notification.Buttons).Label);
        notification.Buttons[0].Clicked();
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(h.Engine.DownloadDirectory, "report.pdf"), Ct));
        Assert.Equal(["Download failed", "Download finished"], h.Platform.Notifications.Select(n => n.Title));
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task WhenDone_ShutsDownOnce_AfterTheLastDownloadFinishes_AndTheCountdownRunsOut()
    {
        using var h = new AppHarness(TestData.RandomBytes(40_000));
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(2);
        var vm = await h.LoadViewModelAsync();
        Assert.Equal("Do nothing", vm.WhenDoneText);
        Assert.False(vm.IsWhenDoneSet);

        h.AnswerAddDialog("a.bin");
        await vm.AddCommand.ExecuteAsync(null);
        h.AnswerAddDialog("b.bin");
        await vm.AddCommand.ExecuteAsync(null);
        vm.SetWhenDone(WhenDone.ShutDown);
        Assert.Equal("Shut down", vm.WhenDoneText);
        Assert.True(vm.IsWhenDoneSet);

        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 2);

        var countdown = Assert.Single(h.Dialogs.Countdowns);
        Assert.Equal("Shutting down", countdown.Title);
        Assert.Equal("All downloads have finished. The computer will shut down in 60 seconds.", countdown.Message);
        Assert.Equal("Shut down now", countdown.ActionText);
        Assert.Equal(["shut down"], h.Platform.PowerActions);
        Assert.Equal("Do nothing", vm.WhenDoneText); // Only once.
        Assert.Equal(["Do nothing"], vm.WhenDoneChoices.Where(c => c.IsSelected).Select(c => c.Label));

        // Another download finishing later doesn't shut down again.
        h.AnswerAddDialog("c.bin");
        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 3);
        Assert.Single(h.Platform.PowerActions);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task WhenDone_CancellingTheCountdown_LeavesTheComputerOn()
    {
        using var h = new AppHarness(TestData.RandomBytes(20_000));
        h.Dialogs.OnCountdown = _ => false;
        var vm = await h.LoadViewModelAsync();
        vm.SetWhenDone(WhenDone.Sleep);

        h.AnswerAddDialog("a.bin");
        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => h.Dialogs.Countdowns.Count == 1);

        Assert.Equal("Going to sleep", h.Dialogs.Countdowns[0].Title);
        Assert.Equal("Sleep now", h.Dialogs.Countdowns[0].ActionText);
        Assert.Empty(h.Platform.PowerActions);
        Assert.Equal("Do nothing", vm.WhenDoneText);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task WhenDone_SetWhileNothingIsDownloading_WaitsForDownloads()
    {
        using var h = new AppHarness(TestData.RandomBytes(20_000));
        h.AnswerAddDialog("paused.bin", startNow: false);
        var vm = await h.LoadViewModelAsync();
        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CurrentDownloads.Count == 1);

        vm.SetWhenDone(WhenDone.ShutDown);
        h.Ui.RunPending();
        Assert.Empty(h.Dialogs.Countdowns); // A paused download isn't going to finish by itself.

        await vm.ResumeAsync(vm.CurrentDownloads[0]);
        await h.Ui.UntilAsync(() => h.Platform.PowerActions.Count == 1);
        Assert.Single(vm.CompletedDownloads);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task WhenDone_OnlyOffersWhatTheComputerCanDo()
    {
        using var h = new AppHarness([]);
        h.Platform.CanSleep = false;
        var vm = h.CreateViewModel();
        Assert.Equal(["Do nothing", "Shut down"], vm.WhenDoneChoices.Select(c => c.Label));
        Assert.True(vm.CanActWhenDone);

        h.Platform.CanShutDown = false;
        Assert.False(h.CreateViewModel().CanActWhenDone);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task ClosingTheWindowTheFirstTime_SaysTheAppIsStillRunning()
    {
        using var h = new AppHarness([]);
        var vm = await h.LoadViewModelAsync();

        vm.OnHiddenToTray();
        vm.OnHiddenToTray();

        var hint = Assert.Single(h.Platform.Notifications);
        Assert.Equal("FileDownloadr is still running", hint.Title);
        hint.Clicked!();
        Assert.Equal(1, h.Dialogs.MainWindowShown);
        Assert.True(new SettingsStore(h.SettingsPath).Load().TrayHintShown); // Not next time either.
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task TheTrayToolTip_SaysWhatsHappening()
    {
        using var h = new AppHarness(TestData.RandomBytes(400_000));
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(5);
        h.AnswerAddDialog("big.bin");
        var vm = await h.LoadViewModelAsync();
        Assert.Equal("FileDownloadr", vm.TrayToolTip);

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.TrayToolTip.Contains("/s", StringComparison.Ordinal));

        Assert.StartsWith("FileDownloadr\n1 downloading · ", vm.TrayToolTip, StringComparison.Ordinal);
        await vm.ShutdownAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartingWhenTheUserSignsIn_IsChangedInSettings(bool startNow)
    {
        using var h = new AppHarness([]);
        h.Platform.IsEnabled = !startNow;
        bool? shown = null;
        h.Dialogs.OnSettings = settings =>
        {
            shown = settings.StartWithSystem;
            settings.StartWithSystem = startNow;
            return true;
        };
        var vm = await h.LoadViewModelAsync();

        await vm.SettingsCommand.ExecuteAsync(null);

        Assert.Equal(!startNow, shown);
        Assert.Equal(startNow, h.Platform.IsEnabled);
        Assert.Null(vm.Message);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task StartingWhenTheUserSignsIn_ExplainsWhenItCantBeChanged()
    {
        using var h = new AppHarness([]);
        h.Platform.SetEnabledFails = new UnauthorizedAccessException("Access is denied.");
        h.Dialogs.OnSettings = settings =>
        {
            settings.StartWithSystem = true;
            settings.CloseToTray = false;
            return true;
        };
        var vm = await h.LoadViewModelAsync();

        await vm.SettingsCommand.ExecuteAsync(null);

        Assert.Equal("Couldn't change whether FileDownloadr starts when you sign in: Access is denied.", vm.Message);
        Assert.False(vm.Settings.CloseToTray); // The other settings were still saved.
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task ALinkFromASecondCopy_OpensTheAddDialogWithIt()
    {
        using var h = new AppHarness([]);
        string? offered = null;
        h.Dialogs.OnAddDownload = add =>
        {
            offered = add.Url;
            return Task.CompletedTask;
        };
        var vm = await h.LoadViewModelAsync();

        await vm.AddLinkAsync("https://example.com/setup.exe");

        Assert.Equal("https://example.com/setup.exe", offered);
        await vm.ShutdownAsync();
    }
}
