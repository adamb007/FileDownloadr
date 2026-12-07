using System.Net;
using FileDownloadr.App.Services;
using FileDownloadr.App.Tests.Infrastructure;
using FileDownloadr.App.ViewModels;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.App.Tests;

public class MainWindowViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AddingALinkFromTheClipboard_DownloadsItAndSelectsIt()
    {
        var content = TestData.RandomBytes(100_000);
        using var h = new AppHarness(content);
        h.Server.ContentDisposition = "attachment; filename=\"report.pdf\"";
        h.Dialogs.Clipboard = "  " + EngineHarness.BaseUrl + "get?id=1 \n";
        string? offered = null;
        h.Dialogs.OnAddDownload = async add =>
        {
            offered = add.Url;
            await add.AddCommand.ExecuteAsync(null);
        };
        var vm = await h.LoadViewModelAsync();
        Assert.True(vm.IsCurrentEmpty);
        Assert.Equal("No downloads yet", vm.CurrentEmptyTitle);
        vm.SelectedTab = MainWindowViewModel.CompletedTab;

        await vm.AddCommand.ExecuteAsync(null);

        Assert.Equal(EngineHarness.BaseUrl + "get?id=1", offered);
        Assert.Equal(MainWindowViewModel.CurrentTab, vm.SelectedTab); // Shows the new download.
        Assert.Same(Assert.Single(vm.CurrentDownloads), vm.SelectedDownload);
        Assert.False(vm.IsCurrentEmpty);

        // Once finished, it moves to the Completed tab.
        await h.Ui.UntilAsync(() => vm.AllDownloads.SingleOrDefault()?.IsCompleted == true);
        var row = Assert.Single(vm.CompletedDownloads);
        Assert.Empty(vm.CurrentDownloads);
        Assert.Null(vm.SelectedDownload);
        Assert.True(vm.IsCurrentEmpty);
        Assert.Equal("Nothing downloading", vm.CurrentEmptyTitle);
        Assert.False(vm.IsCompletedEmpty);
        Assert.Equal("1", vm.CompletedCountText);
        Assert.Equal("", vm.CurrentCountText);
        Assert.StartsWith("Today, ", row.FinishedText, StringComparison.Ordinal);
        Assert.Equal(h.Engine.DownloadDirectory, row.Detail);
        Assert.Equal("report.pdf", row.Name);
        Assert.Equal("Done", row.StatusText);
        Assert.Equal(100, row.Progress);
        Assert.Equal(Format.Bytes(100_000), row.SizeText);
        Assert.Equal("", row.SpeedText);
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(h.Engine.DownloadDirectory, "report.pdf"), Ct));
        await vm.ShutdownAsync();
    }

    [Theory]
    [InlineData("hello world")]
    [InlineData("ftp://example.com/file.zip")]
    [InlineData("https://example.com/a.zip https://example.com/b.zip")]
    [InlineData(null)]
    public async Task ClipboardTextThatIsNotASingleLink_IsNotOffered(string? clipboard)
    {
        using var h = new AppHarness([]);
        h.Dialogs.Clipboard = clipboard;
        string? offered = null;
        h.Dialogs.OnAddDownload = add =>
        {
            offered = add.Url;
            return Task.CompletedTask;
        };
        var vm = await h.LoadViewModelAsync();

        await vm.AddCommand.ExecuteAsync(null);

        Assert.Equal("", offered);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task ALinkTheServerRefuses_ShowsTheErrorInTheDialog_AndAddsNothing()
    {
        using var h = new AppHarness(TestData.RandomBytes(1000));
        h.Server.FailProbes(1, new Fault.Status(HttpStatusCode.NotFound));
        AddDownloadViewModel? dialog = null;
        bool closed = false;
        h.Dialogs.OnAddDownload = async add =>
        {
            dialog = add;
            add.CloseRequested += (_, _) => closed = true;
            add.Url = EngineHarness.BaseUrl + "missing.zip";
            await add.AddCommand.ExecuteAsync(null);
        };
        var vm = await h.LoadViewModelAsync();

        await vm.AddCommand.ExecuteAsync(null);
        h.Ui.RunPending();

        Assert.Contains("404", dialog!.Error, StringComparison.Ordinal);
        Assert.False(closed); // The user can correct the link and try again.
        Assert.False(dialog.IsChecking);
        Assert.Empty(vm.AllDownloads);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task ALinkThatIsNotHttp_IsRejectedWithoutContactingTheServer()
    {
        using var h = new AppHarness([]);
        AddDownloadViewModel? dialog = null;
        h.Dialogs.OnAddDownload = async add =>
        {
            dialog = add;
            add.Url = "ftp://example.com/file.zip";
            await add.AddCommand.ExecuteAsync(null);
        };
        var vm = await h.LoadViewModelAsync();

        await vm.AddCommand.ExecuteAsync(null);

        Assert.StartsWith("Enter a link", dialog!.Error, StringComparison.Ordinal);
        Assert.Empty(h.Server.Requests);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task TheAddDialog_UsesTheSettings()
    {
        using var h = new AppHarness([]);
        new SettingsStore(h.SettingsPath).Save(new AppSettings { DownloadFolder = h.Engine.DownloadDirectory, Connections = 3 });
        AddDownloadViewModel? dialog = null;
        h.Dialogs.OnAddDownload = add =>
        {
            dialog = add;
            return Task.CompletedTask;
        };
        var vm = await h.LoadViewModelAsync();

        await vm.AddCommand.ExecuteAsync(null);

        Assert.Equal(h.Engine.DownloadDirectory, dialog!.Folder);
        Assert.Equal(3, dialog.Connections);
        Assert.True(dialog.StartNow);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task SavedDownloads_AreListed_AndOnesInterruptedByACrashSaySo()
    {
        using var h = new AppHarness(TestData.RandomBytes(100_000));
        var state = await h.Engine.CreateAsync("big.iso");
        state.Status = DownloadStatus.Downloading; // Left behind by a crash.
        await h.Engine.OpenStore().SaveAsync(state, Ct);

        var vm = await h.LoadViewModelAsync();

        var row = Assert.Single(vm.AllDownloads);
        Assert.Equal("big.iso", row.Name);
        Assert.Equal("Interrupted", row.StatusText);
        Assert.Contains("Resume to carry on", row.Detail, StringComparison.Ordinal);
        Assert.True(row.ResumeCommand.CanExecute(null));
        Assert.False(row.PauseCommand.CanExecute(null));

        await row.ResumeCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => row.IsCompleted);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task PauseAndResumeButtons_FollowTheSelectedDownload()
    {
        using var h = new AppHarness(TestData.RandomBytes(500_000));
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(5);
        h.AnswerAddDialog("file.bin", startNow: false);
        var vm = await h.LoadViewModelAsync();
        Assert.False(vm.PauseSelectedCommand.CanExecute(null));
        Assert.False(vm.RemoveSelectedCommand.CanExecute(null));

        await vm.AddCommand.ExecuteAsync(null);
        var row = vm.SelectedDownload!;
        Assert.Equal("Paused", row.StatusText);
        Assert.True(vm.ResumeSelectedCommand.CanExecute(null));
        Assert.False(vm.PauseSelectedCommand.CanExecute(null));

        await vm.ResumeSelectedCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => row.IsDownloading && row.Item.DownloadedBytes > 0);
        Assert.True(vm.PauseSelectedCommand.CanExecute(null));
        Assert.False(vm.ResumeSelectedCommand.CanExecute(null));
        Assert.Equal("1 downloading", vm.SummaryText);
        Assert.NotEqual("", vm.TotalSpeedText);

        await vm.PauseSelectedCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => row.StatusText == "Paused");
        Assert.True(vm.ResumeSelectedCommand.CanExecute(null));
        Assert.Equal("Nothing downloading", vm.SummaryText);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task RemovingAnUnfinishedDownload_AsksFirst_AndDeletesThePartialFile()
    {
        using var h = new AppHarness(TestData.RandomBytes(100_000));
        h.AnswerAddDialog("file.bin", startNow: false);
        var vm = await h.LoadViewModelAsync();
        await vm.AddCommand.ExecuteAsync(null);
        var row = vm.SelectedDownload!;

        h.Dialogs.ConfirmAnswer = false;
        await vm.RemoveSelectedCommand.ExecuteAsync(null);
        h.Ui.RunPending();
        Assert.Single(vm.AllDownloads);
        Assert.Single(h.Dialogs.Confirmations);

        h.Dialogs.ConfirmAnswer = true;
        await vm.RemoveSelectedCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => !vm.AllDownloads.Any());

        Assert.Null(await h.Engine.OpenStore().LoadAsync(row.Id, Ct));
        Assert.True(vm.IsCurrentEmpty);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task RemovingAFinishedDownload_DoesNotAsk_AndKeepsTheFile()
    {
        using var h = new AppHarness(TestData.RandomBytes(10_000));
        h.AnswerAddDialog("file.bin");
        var vm = await h.LoadViewModelAsync();
        await vm.AddCommand.ExecuteAsync(null);
        var row = vm.SelectedDownload!;
        await h.Ui.UntilAsync(() => row.IsCompleted);

        await row.RemoveCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => !vm.AllDownloads.Any());

        Assert.Empty(h.Dialogs.Confirmations);
        Assert.True(File.Exists(row.Item.FinalPath));
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task OpeningAFinishedFile_OrOneThatWasDeleted()
    {
        using var h = new AppHarness(TestData.RandomBytes(10_000));
        h.AnswerAddDialog("file.bin");
        var vm = await h.LoadViewModelAsync();
        await vm.AddCommand.ExecuteAsync(null);
        var row = vm.SelectedDownload!;
        await h.Ui.UntilAsync(() => row.IsCompleted);
        Assert.False(vm.OpenSelectedCommand.CanExecute(null));
        vm.SelectedTab = MainWindowViewModel.CompletedTab;
        vm.SelectedCompleted = row;
        Assert.True(vm.OpenSelectedCommand.CanExecute(null));

        await vm.OpenSelectedCommand.ExecuteAsync(null);
        await row.OpenFolderCommand.ExecuteAsync(null);
        Assert.Equal([row.Item.FinalPath!], h.Dialogs.OpenedFiles);
        Assert.Equal([h.Engine.DownloadDirectory], h.Dialogs.OpenedFolders);
        Assert.Null(vm.Message);

        File.Delete(row.Item.FinalPath!);
        await vm.OpenSelectedCommand.ExecuteAsync(null);
        Assert.Contains("no longer there", vm.Message, StringComparison.Ordinal);
        vm.DismissMessageCommand.Execute(null);
        Assert.Null(vm.Message);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task CopyLink_PutsTheLinkOnTheClipboard()
    {
        using var h = new AppHarness(TestData.RandomBytes(1000));
        h.AnswerAddDialog("some/file.bin", startNow: false);
        var vm = await h.LoadViewModelAsync();
        await vm.AddCommand.ExecuteAsync(null);

        await vm.SelectedDownload!.CopyLinkCommand.ExecuteAsync(null);

        Assert.Equal(EngineHarness.BaseUrl + "some/file.bin", h.Dialogs.Clipboard);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task TheOverallSpeedLimit_IsAppliedAndRemembered()
    {
        using var h = new AppHarness([]);
        var vm = await h.LoadViewModelAsync();
        Assert.Equal("Unlimited", vm.OverallSpeedLimitText);
        Assert.Equal(["Unlimited"], Ticked(vm.OverallSpeedLimitChoices));

        Choose(vm.OverallSpeedLimitChoices, "1 MB/s");

        Assert.Equal(1024 * 1024, h.Engine.Engine.SpeedLimiter.BytesPerSecond);
        Assert.Equal(1024 * 1024, new SettingsStore(h.SettingsPath).Load().SpeedLimit);
        Assert.Equal("1 MB/s", vm.OverallSpeedLimitText);
        Assert.Equal(["1 MB/s"], Ticked(vm.OverallSpeedLimitChoices));
        await vm.ShutdownAsync();

        var restarted = h.CreateViewModel();
        Assert.Equal("1 MB/s", restarted.OverallSpeedLimitText);
        Assert.Equal(["1 MB/s"], Ticked(restarted.OverallSpeedLimitChoices));
    }

    [Fact]
    public async Task TheOverallSpeedLimit_CanBeAnyValue()
    {
        using var h = new AppHarness([]);
        var vm = await h.LoadViewModelAsync();
        CustomSpeedLimitViewModel? asked = null;
        h.Dialogs.OnCustomSpeedLimit = custom =>
        {
            asked = custom;
            custom.Amount = 750;
            custom.Unit = CustomSpeedLimitViewModel.KilobytesPerSecond;
            return true;
        };

        Choose(vm.OverallSpeedLimitChoices, "Custom…");

        Assert.Equal("Limit the speed of all downloads together to:", asked!.Message);
        Assert.Equal(750 * 1024, h.Engine.Engine.SpeedLimiter.BytesPerSecond);
        Assert.Equal(750 * 1024, new SettingsStore(h.SettingsPath).Load().SpeedLimit);
        string label = Format.Speed(750 * 1024);
        Assert.Equal(label, vm.OverallSpeedLimitText);
        Assert.Equal([$"Custom ({label})…"], Ticked(vm.OverallSpeedLimitChoices));

        // Cancelling the dialog keeps the limit, and the dialog starts from it.
        h.Dialogs.OnCustomSpeedLimit = custom =>
        {
            asked = custom;
            custom.Amount = 5;
            return false;
        };
        Choose(vm.OverallSpeedLimitChoices, $"Custom ({label})…");
        Assert.Equal(750 * 1024, h.Engine.Engine.SpeedLimiter.BytesPerSecond);
        Assert.Equal(label, vm.OverallSpeedLimitText);
        await vm.ShutdownAsync();

        Assert.Equal([$"Custom ({label})…"], Ticked(h.CreateViewModel().OverallSpeedLimitChoices));
    }

    [Fact]
    public async Task ADownloadsOwnSpeedLimit_CanBeAPresetOrAnyValue()
    {
        using var h = new AppHarness(TestData.RandomBytes(1000));
        h.AnswerAddDialog("file.bin", startNow: false);
        var vm = await h.LoadViewModelAsync();
        await vm.AddCommand.ExecuteAsync(null);
        var row = vm.SelectedDownload!;
        Assert.True(vm.CanLimitSelected);
        Assert.Equal("", row.LimitText);
        Assert.Equal(["Unlimited"], Ticked(row.SpeedLimitChoices));

        Choose(row.SpeedLimitChoices, "512 KB/s");
        await h.Ui.UntilAsync(() => row.Item.SpeedLimit == 512 * 1024);
        Assert.Equal("Limit " + Format.Speed(512 * 1024), row.LimitText);
        Assert.Equal(["512 KB/s"], Ticked(row.SpeedLimitChoices));

        string? message = null;
        decimal? startedFrom = null;
        h.Dialogs.OnCustomSpeedLimit = custom =>
        {
            message = custom.Message;
            startedFrom = custom.Amount;
            custom.Amount = 2.5m;
            custom.Unit = CustomSpeedLimitViewModel.MegabytesPerSecond;
            return true;
        };
        Choose(row.SpeedLimitChoices, "Custom…");
        await h.Ui.UntilAsync(() => row.Item.SpeedLimit == 2_621_440);
        Assert.Equal("Limit the speed of “file.bin” to:", message);
        Assert.Equal(512m, startedFrom); // Starts from the current limit, in KB/s.
        Assert.Equal([$"Custom ({Format.Speed(2_621_440)})…"], Ticked(row.SpeedLimitChoices));

        Choose(row.SpeedLimitChoices, "Unlimited");
        await h.Ui.UntilAsync(() => row.Item.SpeedLimit == 0);
        Assert.Equal("", row.LimitText);
        Assert.Equal(0, h.Engine.Engine.SpeedLimiter.BytesPerSecond); // The overall limit is separate.
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task HowManyDownloadsRunAtOnce_CanBeChangedFromTheStatusBar()
    {
        var content = TestData.RandomBytes(2_000_000);
        using var h = new AppHarness(content);
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(5);
        var vm = await h.LoadViewModelAsync();
        Assert.Equal("3 at a time", vm.ConcurrencyText);
        Assert.Equal(Enumerable.Range(1, 10).Select(n => n.ToString(System.Globalization.CultureInfo.CurrentCulture)),
            vm.ConcurrencyChoices.Select(c => c.Label));
        Assert.Equal(["3"], Ticked(vm.ConcurrencyChoices));

        Choose(vm.ConcurrencyChoices, "1");
        Assert.Equal("1 at a time", vm.ConcurrencyText);
        Assert.Equal(["1"], Ticked(vm.ConcurrencyChoices));
        Assert.Equal(1, new SettingsStore(h.SettingsPath).Load().MaxConcurrentDownloads);

        foreach (string name in new[] { "a.bin", "b.bin" })
        {
            h.AnswerAddDialog(name);
            await vm.AddCommand.ExecuteAsync(null);
        }

        await h.Ui.UntilAsync(() => vm.SummaryText == "1 downloading · 1 queued");
        Choose(vm.ConcurrencyChoices, "2");
        await h.Ui.UntilAsync(() => vm.SummaryText == "2 downloading");
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task FinishedDownloads_StayOnTheCompletedTabAfterARestart_UntilRemoved()
    {
        using var h = new AppHarness(TestData.RandomBytes(10_000));
        var vm = await h.LoadViewModelAsync();
        foreach (string name in new[] { "a.bin", "b.bin", "c.bin" })
        {
            h.AnswerAddDialog(name);
            await vm.AddCommand.ExecuteAsync(null);
            await h.Ui.UntilAsync(() => vm.CompletedDownloads.Any(d => d.Name == name));
        }

        h.AnswerAddDialog("d.bin", startNow: false);
        await vm.AddCommand.ExecuteAsync(null);
        await vm.ShutdownAsync();

        var restarted = await h.LoadViewModelAsync();
        Assert.Equal(["c.bin", "b.bin", "a.bin"], restarted.CompletedDownloads.Select(d => d.Name)); // Newest first.
        Assert.Equal(["d.bin"], restarted.CurrentDownloads.Select(d => d.Name));
        Assert.Equal("3", restarted.CompletedCountText);
        Assert.Equal("1", restarted.CurrentCountText);

        // Removing one from the list keeps its file, and doesn't ask.
        restarted.SelectedTab = MainWindowViewModel.CompletedTab;
        restarted.SelectedCompleted = restarted.CompletedDownloads[1];
        string bFile = restarted.SelectedCompleted.Item.FinalPath!;
        Assert.False(restarted.CanLimitSelected);
        Assert.False(restarted.PauseSelectedCommand.CanExecute(null));
        await restarted.RemoveSelectedCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => restarted.CompletedDownloads.Count == 2);
        Assert.Empty(h.Dialogs.Confirmations);
        Assert.True(File.Exists(bFile));

        // Clearing the list asks first, and keeps the files too.
        h.Dialogs.ConfirmAnswer = false;
        await restarted.ClearCompletedCommand.ExecuteAsync(null);
        h.Ui.RunPending();
        Assert.Equal(2, restarted.CompletedDownloads.Count);
        Assert.Equal("Remove all 2 finished downloads from the list? The files stay where they are.", Assert.Single(h.Dialogs.Confirmations));

        h.Dialogs.ConfirmAnswer = true;
        await restarted.ClearCompletedCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => restarted.CompletedDownloads.Count == 0);
        Assert.True(restarted.IsCompletedEmpty);
        Assert.False(restarted.ClearCompletedCommand.CanExecute(null));
        Assert.Equal(3, Directory.GetFiles(h.Engine.DownloadDirectory).Length);
        await restarted.ShutdownAsync();

        var again = await h.LoadViewModelAsync();
        Assert.Empty(again.CompletedDownloads);
        Assert.Single(again.CurrentDownloads);
        await again.ShutdownAsync();
    }

    private static void Choose(IEnumerable<MenuChoice> choices, string label) =>
        choices.Single(c => c.Label == label).Command.Execute(null);

    private static List<string> Ticked(IEnumerable<MenuChoice> choices) =>
        [.. choices.Where(c => c.IsSelected).Select(c => c.Label)];

    [Fact]
    public async Task SavingSettings_AppliesAndRemembersThem()
    {
        using var h = new AppHarness([]);
        h.Dialogs.OnSettings = settings =>
        {
            settings.MaxConcurrentDownloads = 5;
            settings.Connections = 2;
            return true;
        };
        var vm = await h.LoadViewModelAsync();

        await vm.SettingsCommand.ExecuteAsync(null);

        Assert.Equal(5, vm.Settings.MaxConcurrentDownloads);
        var saved = new SettingsStore(h.SettingsPath).Load();
        Assert.Equal(5, saved.MaxConcurrentDownloads);
        Assert.Equal(2, saved.Connections);
        Assert.Equal(h.Engine.DownloadDirectory, saved.DownloadFolder);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task CancellingSettings_ChangesNothing()
    {
        using var h = new AppHarness([]);
        h.Dialogs.OnSettings = settings =>
        {
            settings.MaxConcurrentDownloads = 9;
            return false;
        };
        var vm = await h.LoadViewModelAsync();
        string before = File.ReadAllText(h.SettingsPath);

        await vm.SettingsCommand.ExecuteAsync(null);

        Assert.Equal(before, File.ReadAllText(h.SettingsPath));
        Assert.NotEqual(9, vm.Settings.MaxConcurrentDownloads);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task ClosingTheApp_SavesRunningDownloadsSoTheyCarryOn()
    {
        using var h = new AppHarness(TestData.RandomBytes(500_000));
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(5);
        h.AnswerAddDialog("file.bin");
        var vm = await h.LoadViewModelAsync();
        await vm.AddCommand.ExecuteAsync(null);
        var row = vm.SelectedDownload!;
        await h.Ui.UntilAsync(() => row.Item.DownloadedBytes > 0);

        await vm.ShutdownAsync();

        Assert.Equal(DownloadStatus.Queued, (await h.Engine.OpenStore().LoadAsync(row.Id, Ct))!.Status);
    }
}
