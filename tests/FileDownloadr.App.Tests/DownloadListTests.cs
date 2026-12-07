using FileDownloadr.App.Services;
using FileDownloadr.App.Tests.Infrastructure;
using FileDownloadr.App.ViewModels;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Queue;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.App.Tests;

/// <summary>Sorting the lists and acting on several selected downloads at once.</summary>
public class DownloadListTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SortingByAColumn_ReordersTheList_AndIsRemembered()
    {
        using var h = new AppHarness([]);
        var vm = await h.LoadViewModelAsync();
        var start = new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
        foreach (var (name, size, minutes) in new[] { ("file10.zip", 300L, 0), ("File2.zip", 100L, 1), ("archive.iso", 200L, 2) })
            vm.OnAddedOrChanged(Item(name, DownloadStatus.Paused, start.AddMinutes(minutes)) with { TotalBytes = size });
        Assert.Equal(["file10.zip", "File2.zip", "archive.iso"], Names(vm.CurrentDownloads)); // The order added.

        vm.CurrentColumns["name"].SortCommand.Execute(null);
        Assert.Equal(["archive.iso", "File2.zip", "file10.zip"], Names(vm.CurrentDownloads)); // Numbers in order, any case.

        vm.CurrentColumns["size"].SortCommand.Execute(null);
        vm.CurrentColumns["size"].SortCommand.Execute(null);
        Assert.Equal(["file10.zip", "archive.iso", "File2.zip"], Names(vm.CurrentDownloads)); // Largest first.

        // A new download goes where the sort puts it.
        vm.OnAddedOrChanged(Item("big.bin", DownloadStatus.Queued, start.AddMinutes(3)) with { TotalBytes = 250 });
        Assert.Equal(["file10.zip", "big.bin", "archive.iso", "File2.zip"], Names(vm.CurrentDownloads));
        Assert.Equal("size descending", new SettingsStore(h.SettingsPath).Load().CurrentSort);

        // After a restart.
        var again = await h.LoadViewModelAsync();
        Assert.Equal((again.CurrentColumns["size"], System.ComponentModel.ListSortDirection.Descending),
            (again.CurrentColumns.SortColumn, again.CurrentColumns.SortDirection));

        vm.CurrentColumns["size"].SortCommand.Execute(null);
        Assert.Equal(["file10.zip", "File2.zip", "archive.iso", "big.bin"], Names(vm.CurrentDownloads)); // Queue order again.
        Assert.Null(new SettingsStore(h.SettingsPath).Load().CurrentSort);
        await vm.ShutdownAsync();
        await again.ShutdownAsync();
    }

    [Fact]
    public async Task SortingByStatus_MovesRowsWhenTheyStartOrStop()
    {
        using var h = new AppHarness([]);
        var vm = await h.LoadViewModelAsync();
        var start = DateTimeOffset.UtcNow;
        var a = Item("a", DownloadStatus.Paused, start);
        var b = Item("b", DownloadStatus.Paused, start.AddSeconds(1));
        vm.OnAddedOrChanged(a);
        vm.OnAddedOrChanged(b);
        vm.CurrentColumns["status"].SortCommand.Execute(null);
        var rowB = vm.CurrentDownloads[1];
        vm.SelectedCurrent = rowB;

        vm.OnAddedOrChanged(b with { Status = DownloadStatus.Downloading });

        Assert.Equal(["b", "a"], Names(vm.CurrentDownloads)); // Downloading comes first.
        Assert.Same(rowB, vm.SelectedCurrent);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task SortingBySpeed_DoesntReorderOnEveryProgressReport()
    {
        using var h = new AppHarness([]);
        var vm = await h.LoadViewModelAsync();
        var start = DateTimeOffset.UtcNow;
        var a = Item("a", DownloadStatus.Downloading, start) with { BytesPerSecond = 100 };
        var b = Item("b", DownloadStatus.Downloading, start.AddSeconds(1)) with { BytesPerSecond = 200 };
        vm.OnAddedOrChanged(a);
        vm.OnAddedOrChanged(b);
        vm.CurrentColumns["speed"].SortCommand.Execute(null);
        Assert.Equal(["a", "b"], Names(vm.CurrentDownloads));

        vm.OnAddedOrChanged(a with { BytesPerSecond = 500 });
        Assert.Equal(["a", "b"], Names(vm.CurrentDownloads)); // Stays put until something starts or stops...

        vm.OnAddedOrChanged(Item("c", DownloadStatus.Queued, start.AddSeconds(2)));
        Assert.Equal(["c", "b", "a"], Names(vm.CurrentDownloads)); // ...then catches up.
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task SeveralSelectedDownloads_ArePausedResumedAndRemovedTogether()
    {
        var content = TestData.RandomBytes(60_000);
        using var h = new AppHarness(content);
        var vm = await h.LoadViewModelAsync();
        foreach (string name in new[] { "a.bin", "b.bin", "c.bin" })
        {
            h.AnswerAddDialog(name, startNow: false);
            await vm.AddCommand.ExecuteAsync(null);
        }

        var (a, b, c) = (vm.CurrentDownloads[0], vm.CurrentDownloads[1], vm.CurrentDownloads[2]);
        vm.SelectedCurrent = a;
        vm.SetSelection(MainWindowViewModel.CurrentTab, [a, c]);
        Assert.Equal([a, c], vm.SelectedDownloads);
        Assert.Equal("2 selected", vm.SelectionText);
        Assert.True(vm.ResumeSelectedCommand.CanExecute(null));
        Assert.False(vm.PauseSelectedCommand.CanExecute(null));

        await vm.ResumeSelectedCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 2);
        Assert.Equal(["a.bin", "c.bin"], Names(vm.CompletedDownloads).Order());
        Assert.Equal([b], vm.CurrentDownloads);
        Assert.Empty(vm.SelectedDownloads); // Both moved to the other tab.

        // Both finished files: open them together, then remove them from the list without asking.
        vm.SelectedTab = MainWindowViewModel.CompletedTab;
        vm.SelectedCompleted = vm.CompletedDownloads[0];
        vm.SetSelection(MainWindowViewModel.CompletedTab, [.. vm.CompletedDownloads]);
        await vm.OpenSelectedCommand.ExecuteAsync(null);
        Assert.Equal(2, h.Dialogs.OpenedFiles.Count);
        await vm.OpenSelectedFolderCommand.ExecuteAsync(null);
        Assert.Equal([h.Engine.DownloadDirectory], h.Dialogs.OpenedFolders); // The same folder, opened once.

        await vm.RemoveSelectedCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 0);
        Assert.Empty(h.Dialogs.Confirmations);
        Assert.Equal(2, Directory.GetFiles(h.Engine.DownloadDirectory).Length); // The files are kept.
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task RemovingSeveralUnfinishedDownloads_AsksOnce()
    {
        using var h = new AppHarness(TestData.RandomBytes(10_000));
        var vm = await h.LoadViewModelAsync();
        foreach (string name in new[] { "a.bin", "b.bin" })
        {
            h.AnswerAddDialog(name, startNow: false);
            await vm.AddCommand.ExecuteAsync(null);
        }

        vm.SelectedCurrent = vm.CurrentDownloads[0];
        vm.SetSelection(MainWindowViewModel.CurrentTab, [.. vm.CurrentDownloads]);
        h.Dialogs.ConfirmAnswer = false;
        await vm.RemoveSelectedCommand.ExecuteAsync(null);
        Assert.Equal(["Remove 2 downloads?"], h.Dialogs.Confirmations);
        Assert.Equal(2, vm.CurrentDownloads.Count);

        h.Dialogs.ConfirmAnswer = true;
        await vm.RemoveSelectedCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CurrentDownloads.Count == 0);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task ARowsMenu_ActsOnTheSelectionItsPartOf_OrJustThatRow()
    {
        using var h = new AppHarness(TestData.RandomBytes(10_000));
        var vm = await h.LoadViewModelAsync();
        foreach (string name in new[] { "a.bin", "b.bin", "c.bin" })
        {
            h.AnswerAddDialog(name, startNow: false);
            await vm.AddCommand.ExecuteAsync(null);
        }

        var (a, b, c) = (vm.CurrentDownloads[0], vm.CurrentDownloads[1], vm.CurrentDownloads[2]);
        vm.SelectedCurrent = a;
        vm.SetSelection(MainWindowViewModel.CurrentTab, [a, b]);

        await b.CopyLinkCommand.ExecuteAsync(null); // Part of the selection.
        Assert.Equal(EngineHarness.BaseUrl + "a.bin" + Environment.NewLine + EngineHarness.BaseUrl + "b.bin", h.Dialogs.Clipboard);
        await c.CopyLinkCommand.ExecuteAsync(null); // Not selected: just itself.
        Assert.Equal(EngineHarness.BaseUrl + "c.bin", h.Dialogs.Clipboard);

        // A speed limit from one selected row's menu applies to both; "Custom…" says so.
        string? asked = null;
        h.Dialogs.OnCustomSpeedLimit = custom =>
        {
            asked = custom.Message;
            custom.Amount = 300;
            custom.Unit = "KB/s";
            return true;
        };
        await b.SpeedLimitChoices.Single(m => m.Label == "Custom…").Command.ExecuteAsync();
        Assert.Equal("Limit the speed of the 2 selected downloads to:", asked);
        await h.Ui.UntilAsync(() => a.Item.SpeedLimit == 300 * 1024 && b.Item.SpeedLimit == 300 * 1024);
        Assert.Equal(0, c.Item.SpeedLimit);
        await vm.ShutdownAsync();
    }

    private static List<string> Names(IEnumerable<DownloadViewModel> rows) => [.. rows.Select(r => r.Name)];

    private static DownloadItem Item(string name, DownloadStatus status, DateTimeOffset created) => new()
    {
        Id = Guid.NewGuid(),
        Url = new Uri("https://example.com/" + name),
        FileName = name,
        DestinationDirectory = Path.GetTempPath(),
        Status = status,
        SupportsResume = true,
        CreatedAt = created,
    };
}

internal static class CommandExtensions
{
    public static Task ExecuteAsync(this System.Windows.Input.ICommand command) =>
        command is CommunityToolkit.Mvvm.Input.IAsyncRelayCommand async ? async.ExecuteAsync(null) : Run(command);

    private static Task Run(System.Windows.Input.ICommand command)
    {
        command.Execute(null);
        return Task.CompletedTask;
    }
}
