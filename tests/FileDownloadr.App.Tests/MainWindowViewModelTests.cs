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
        Assert.True(vm.IsEmpty);

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.Downloads.SingleOrDefault()?.IsCompleted == true);

        Assert.Equal(EngineHarness.BaseUrl + "get?id=1", offered);
        var row = Assert.Single(vm.Downloads);
        Assert.Same(row, vm.SelectedDownload);
        Assert.False(vm.IsEmpty);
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
        Assert.Empty(vm.Downloads);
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

        var row = Assert.Single(vm.Downloads);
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
        Assert.Single(vm.Downloads);
        Assert.Single(h.Dialogs.Confirmations);

        h.Dialogs.ConfirmAnswer = true;
        await vm.RemoveSelectedCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.Downloads.Count == 0);

        Assert.Null(await h.Engine.OpenStore().LoadAsync(row.Id, Ct));
        Assert.True(vm.IsEmpty);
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
        await h.Ui.UntilAsync(() => vm.Downloads.Count == 0);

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
        var oneMegabyte = SpeedLimitOption.Presets.Single(o => o.Label == "1 MB/s");

        vm.SelectedSpeedLimit = oneMegabyte;

        Assert.Equal(1024 * 1024, h.Engine.Engine.SpeedLimiter.BytesPerSecond);
        Assert.Equal(1024 * 1024, new SettingsStore(h.SettingsPath).Load().SpeedLimit);
        await vm.ShutdownAsync();

        var restarted = h.CreateViewModel();
        Assert.Equal(oneMegabyte, restarted.SelectedSpeedLimit);
    }

    [Fact]
    public async Task ADownloadsOwnSpeedLimit_CanBeChanged()
    {
        using var h = new AppHarness(TestData.RandomBytes(1000));
        h.AnswerAddDialog("file.bin", startNow: false);
        var vm = await h.LoadViewModelAsync();
        await vm.AddCommand.ExecuteAsync(null);
        var row = vm.SelectedDownload!;
        Assert.Equal("", row.LimitText);

        h.Dialogs.SpeedLimitAnswer = SpeedLimitOption.Presets.Single(o => o.Label == "512 KB/s");
        await row.ChangeSpeedLimitCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => row.Item.SpeedLimit == 512 * 1024);

        Assert.Equal("Limit " + Format.Speed(512 * 1024), row.LimitText);
        await vm.ShutdownAsync();
    }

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

        await vm.SettingsCommand.ExecuteAsync(null);

        Assert.Equal(new SettingsStore(h.SettingsPath).Load(), vm.Settings);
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
