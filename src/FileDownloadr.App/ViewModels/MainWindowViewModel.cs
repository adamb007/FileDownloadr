using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileDownloadr.App.Platform;
using FileDownloadr.App.Services;
using FileDownloadr.Core.Browser;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Queue;
using FileDownloadr.Core.Storage;

namespace FileDownloadr.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    public const int CurrentTab = 0;
    public const int CompletedTab = 1;

    private readonly DownloadEngine _engine;
    private readonly IDownloadHistory _history;
    private readonly SettingsStore _settingsStore;
    private readonly IDialogs _dialogs;
    private readonly PlatformServices _platform;
    private readonly Action<Action> _postToUi;
    private readonly SpeedLimitMenu _overallSpeedLimit;
    private DownloadManager? _manager;
    private WhenDone _whenDone;
    private bool _sawDownloadsSinceWhenDoneSet;

    /// <param name="history">Where finished downloads are kept, for the Completed tab.</param>
    /// <param name="platform">Notifications, starting with the system, and sleep or shut down.</param>
    /// <param name="postToUi">Runs an action on the UI thread later; manager events arrive on background threads.</param>
    public MainWindowViewModel(
        DownloadEngine engine,
        IDownloadHistory history,
        SettingsStore settingsStore,
        IDialogs dialogs,
        PlatformServices platform,
        Action<Action> postToUi)
    {
        _engine = engine;
        _history = history;
        _settingsStore = settingsStore;
        _dialogs = dialogs;
        _platform = platform;
        _postToUi = postToUi;
        Settings = settingsStore.Load();

        _overallSpeedLimit = new SpeedLimitMenu(SetOverallSpeedLimitAsync,
            current => AskForCustomSpeedLimitAsync("all downloads together", current));
        _overallSpeedLimit.Show(Settings.SpeedLimit);
        ConcurrencyChoices = [.. Enumerable.Range(1, SettingsLimits.MaxConcurrentDownloads)
            .Select(n => new MenuChoice(n.ToString(CultureInfo.CurrentCulture), new RelayCommand(() => SetMaxConcurrentDownloads(n))))];
        ShowConcurrency();
        WhenDoneChoices = [.. new[] { WhenDone.Nothing, WhenDone.Sleep, WhenDone.ShutDown }
            .Where(w => w switch { WhenDone.Sleep => platform.Power.CanSleep, WhenDone.ShutDown => platform.Power.CanShutDown, _ => true })
            .Select(w => new MenuChoice(Describe(w), new RelayCommand(() => SetWhenDone(w))))];
        ShowWhenDone();

        CurrentColumns.Restore(Settings.CurrentSort, Settings.CurrentColumnWidths);
        CompletedColumns.Restore(Settings.CompletedSort, Settings.CompletedColumnWidths);
        CurrentColumns.SortChanged += (_, _) => OnSortChanged(CurrentDownloads, CurrentColumns);
        CompletedColumns.SortChanged += (_, _) => OnSortChanged(CompletedDownloads, CompletedColumns);

        CurrentDownloads.CollectionChanged += (_, _) => RefreshSummary();
        CompletedDownloads.CollectionChanged += (_, _) =>
        {
            RefreshSummary();
            ClearCompletedCommand.NotifyCanExecuteChanged();
        };
    }

    /// <summary>Downloads that haven't finished: running, queued, paused and failed; in queue order unless sorted.</summary>
    public ObservableCollection<DownloadViewModel> CurrentDownloads { get; } = [];

    /// <summary>Finished downloads, most recent first unless sorted.</summary>
    public ObservableCollection<DownloadViewModel> CompletedDownloads { get; } = [];

    /// <summary>The Current tab's columns: their widths, and the one the list is sorted by.</summary>
    public DownloadColumns CurrentColumns { get; } = DownloadColumns.ForCurrent();

    public DownloadColumns CompletedColumns { get; } = DownloadColumns.ForCompleted();

    public IEnumerable<DownloadViewModel> AllDownloads => CurrentDownloads.Concat(CompletedDownloads);

    public AppSettings Settings { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCompletedTab))]
    public partial int SelectedTab { get; set; }

    /// <summary>The Current tab's selected row (with several selected, the one the user clicked first).</summary>
    [ObservableProperty]
    public partial DownloadViewModel? SelectedCurrent { get; set; }

    [ObservableProperty]
    public partial DownloadViewModel? SelectedCompleted { get; set; }

    /// <summary>The selected row on the tab being shown (the first, when there are several).</summary>
    public DownloadViewModel? SelectedDownload => IsCompletedTab ? SelectedCompleted : SelectedCurrent;

    /// <summary>Every selected row on the tab being shown, in list order; the toolbar acts on all of them.</summary>
    public IReadOnlyList<DownloadViewModel> SelectedDownloads => SelectionFor(IsCompletedTab ? CompletedTab : CurrentTab);

    /// <summary>"3 selected" in the status bar when more than one row is selected.</summary>
    public string SelectionText => SelectedDownloads.Count > 1 ? $"{SelectedDownloads.Count} selected" : "";

    public bool IsCompletedTab => SelectedTab == CompletedTab;

    /// <summary>The selected download can be given its own speed limit.</summary>
    public bool CanLimitSelected => SelectedDownload is { IsCompleted: false };

    /// <summary>A live stream being recorded is selected: the toolbar offers to stop recording it.</summary>
    public bool CanStopRecordingSelected => SelectedDownloads.Any(d => d.CanStopRecording);

    private IReadOnlyList<DownloadViewModel> _currentSelection = [];
    private IReadOnlyList<DownloadViewModel> _completedSelection = [];
    private bool _reordering;

    /// <summary>The overall speed limit: the presets and "Custom…", with the current one ticked.</summary>
    public IReadOnlyList<MenuChoice> OverallSpeedLimitChoices => _overallSpeedLimit.Choices;

    public string OverallSpeedLimitText => SpeedLimitOption.For(Settings.SpeedLimit).Label;

    /// <summary>How many downloads may run at once.</summary>
    public IReadOnlyList<MenuChoice> ConcurrencyChoices { get; }

    public string ConcurrencyText => $"{Settings.MaxConcurrentDownloads} at a time";

    /// <summary>What happens once every download has finished: nothing, sleep or shut down.</summary>
    public IReadOnlyList<MenuChoice> WhenDoneChoices { get; }

    public string WhenDoneText => Describe(_whenDone);

    /// <summary>Sleep or shut down is set, so the status bar draws attention to it.</summary>
    public bool IsWhenDoneSet => _whenDone != WhenDone.Nothing;

    /// <summary>This computer can sleep or shut down, so the choice is offered.</summary>
    public bool CanActWhenDone => WhenDoneChoices.Count > 1;

    /// <summary>The notification-area icon's tooltip: what's happening, in short.</summary>
    [ObservableProperty]
    public partial string TrayToolTip { get; private set; } = "FileDownloadr";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommand), nameof(PauseAllCommand),
        nameof(ResumeAllCommand), nameof(SettingsCommand), nameof(ClearCompletedCommand))]
    public partial bool IsLoaded { get; private set; }

    /// <summary>A problem to tell the user about, shown above the status bar until dismissed.</summary>
    [ObservableProperty]
    public partial string? Message { get; set; }

    [ObservableProperty]
    public partial string SummaryText { get; private set; } = "";

    [ObservableProperty]
    public partial string TotalSpeedText { get; private set; } = "";

    /// <summary>The number on the Current downloads tab, or empty when there are none.</summary>
    [ObservableProperty]
    public partial string CurrentCountText { get; private set; } = "";

    [ObservableProperty]
    public partial string CompletedCountText { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsCurrentEmpty { get; private set; }

    [ObservableProperty]
    public partial bool IsCompletedEmpty { get; private set; }

    /// <summary>What the empty Current downloads tab says.</summary>
    [ObservableProperty]
    public partial string CurrentEmptyTitle { get; private set; } = "";

    /// <summary>Loads saved downloads and starts the queue.</summary>
    public async Task LoadAsync()
    {
        try
        {
            var manager = await DownloadManager.LoadAsync(_engine, _history);
            manager.MaxConcurrentDownloads = Settings.MaxConcurrentDownloads;
            manager.SpeedLimit = Settings.SpeedLimit;

            var items = manager.Downloads;
            foreach (var item in items.Where(i => i.Status != DownloadStatus.Completed))
                CurrentDownloads.Add(new DownloadViewModel(item, this));
            foreach (var item in items.Where(i => i.Status == DownloadStatus.Completed))
                CompletedDownloads.Add(new DownloadViewModel(item, this));
            Sort(CurrentDownloads, CurrentColumns);
            Sort(CompletedDownloads, CompletedColumns);

            manager.DownloadAdded += (_, item) => _postToUi(() => OnAddedOrChanged(item));
            manager.DownloadChanged += (_, item) => _postToUi(() => OnAddedOrChanged(item));
            manager.DownloadRemoved += (_, id) => _postToUi(() => OnRemoved(id));
            _manager = manager;
            manager.Start();
            IsLoaded = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = $"Couldn't load your downloads: {ex.Message}";
        }

        RefreshSummary();
    }

    /// <summary>Pauses everything and saves it, so running and queued downloads carry on next time.</summary>
    public async Task ShutdownAsync()
    {
        if (_manager is { } manager)
        {
            _manager = null;
            await manager.DisposeAsync();
        }
    }

    // ---- Toolbar ---------------------------------------------------------------------------

    /// <summary>Opens the Add Download dialog, filled in with the link on the clipboard if there is one.</summary>
    [RelayCommand(CanExecute = nameof(IsLoaded))]
    private async Task AddAsync()
    {
        if (_manager is not null)
            await AddLinkAsync(AddDownloadViewModel.AsDownloadLink(await _dialogs.GetClipboardTextAsync()));
    }

    /// <summary>Opens the Add Download dialog filled in with a link, such as one passed to a second copy of the app.</summary>
    public async Task AddLinkAsync(string? url)
    {
        if (_manager is null)
            return;

        await ShowAddDownloadAsync(new AddDownloadViewModel(_manager, _dialogs, Settings, url));
    }

    /// <summary>
    /// Answers a message from the browser extension (passed on by the browser host); on the UI thread. A download the
    /// rules let through is accepted at once and added (<see cref="AddFromBrowserAsync"/>) while the browser carries
    /// on; one they don't is declined, so the browser downloads it itself.
    /// </summary>
    public BrowserReply TakeFromBrowser(byte[] message)
    {
        var (type, id) = BrowserMessages.Peek(message);
        if (type != BrowserMessages.DownloadType)
            return BrowserReply.Result(id, BrowserReplyStatus.Failed, "This version of FileDownloadr doesn't understand that message.");
        if (_manager is null)
            return BrowserReply.Result(id, BrowserReplyStatus.Failed, "FileDownloadr isn't ready yet.");

        BrowserDownload download;
        try
        {
            download = BrowserDownload.Parse(message);
        }
        catch (InvalidDataException ex)
        {
            return BrowserReply.Result(id, BrowserReplyStatus.Failed, ex.Message);
        }

        if (Settings.ToBrowserRules().Check(download) is { } reason)
            return BrowserReply.Result(id, BrowserReplyStatus.Declined, reason);

        _ = AddFromBrowserAsync(download);
        return BrowserReply.Result(id, BrowserReplyStatus.Accepted);
    }

    /// <summary>
    /// Adds a download from the browser: in the Add Download dialog, filled in, or straight away if the settings say
    /// so (then the dialog only shows if it can't be added as it is, saying why).
    /// </summary>
    public async Task AddFromBrowserAsync(BrowserDownload download)
    {
        if (_manager is null)
            return;

        var add = AddDownloadViewModel.FromBrowser(_manager, _dialogs, Settings, download);
        if (!Settings.ConfirmBrowserDownloads)
        {
            add.ChooseBestQuality = true;
            await add.AddCommand.ExecuteAsync(null);
            if (add.Added is { } added)
            {
                // Its "added" event may still be on its way to the UI thread.
                if (Find(added.Id) is null)
                    OnAddedOrChanged(added);
                return;
            }

            add.ChooseBestQuality = false;
        }

        _dialogs.ShowMainWindow();
        await ShowAddDownloadAsync(add);
    }

    /// <summary>Shows the Add Download dialog, then selects the download if one was added.</summary>
    private async Task ShowAddDownloadAsync(AddDownloadViewModel add)
    {
        await _dialogs.ShowAddDownloadAsync(add);
        if (add.Added is { } item)
        {
            // Its "added" event may still be on its way to the UI thread.
            if (Find(item.Id) is null)
                OnAddedOrChanged(item);
            SelectedTab = CurrentTab;
            if (CurrentDownloads.FirstOrDefault(d => d.Id == item.Id) is { } row)
                SelectedCurrent = row;
        }
    }

    [RelayCommand(CanExecute = nameof(CanPauseSelected))]
    private Task PauseSelectedAsync() => PauseAsync(SelectedDownloads);

    private bool CanPauseSelected() => SelectedDownloads.Any(d => d.CanPause);

    [RelayCommand(CanExecute = nameof(CanResumeSelected))]
    private Task ResumeSelectedAsync() => ResumeAsync(SelectedDownloads);

    private bool CanResumeSelected() => SelectedDownloads.Any(d => d.CanResume);

    [RelayCommand(CanExecute = nameof(CanStopRecordingSelected))]
    private Task StopRecordingSelectedAsync() => StopRecordingAsync(SelectedDownloads);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task RemoveSelectedAsync() => RemoveAsync(SelectedDownloads);

    private bool HasSelection() => SelectedDownloads.Count > 0;

    /// <summary>Double-click or Enter: opens the selected finished files.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenSelected))]
    private async Task OpenSelectedAsync()
    {
        foreach (var download in SelectedDownloads.Where(d => d.IsCompleted))
            await OpenFileAsync(download);
    }

    private bool CanOpenSelected() => SelectedDownloads.Any(d => d.IsCompleted);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task OpenSelectedFolderAsync() => OpenFoldersAsync(SelectedDownloads);

    [RelayCommand(CanExecute = nameof(IsLoaded))]
    private Task PauseAllAsync() => RunAsync(m => m.PauseAllAsync());

    [RelayCommand(CanExecute = nameof(IsLoaded))]
    private Task ResumeAllAsync() => RunAsync(m => m.ResumeAllAsync());

    /// <summary>Removes every finished download from the list, keeping the files.</summary>
    [RelayCommand(CanExecute = nameof(CanClearCompleted))]
    private async Task ClearCompletedAsync()
    {
        int count = CompletedDownloads.Count;
        string message = count == 1
            ? "Remove the finished download from the list? The file stays where it is."
            : $"Remove all {count} finished downloads from the list? The files stay where they are.";
        if (await _dialogs.ConfirmAsync("Clear the list", message, "Clear list"))
            await RunAsync(m => m.ClearCompletedAsync(), "Couldn't clear the list");
    }

    private bool CanClearCompleted() => IsLoaded && CompletedDownloads.Count > 0;

    [RelayCommand(CanExecute = nameof(IsLoaded))]
    private async Task SettingsAsync()
    {
        var settings = new SettingsViewModel(Settings, _dialogs, _platform);
        if (!await _dialogs.ShowSettingsAsync(settings))
            return;

        SaveSettings(settings.ToSettings(Settings));
        if (_manager is { } manager)
            manager.MaxConcurrentDownloads = Settings.MaxConcurrentDownloads;
        ShowConcurrency();

        if (settings.CanStartWithSystem && settings.StartWithSystem != settings.StartedWithSystem)
        {
            try
            {
                _platform.StartWithSystem.SetEnabled(settings.StartWithSystem);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Message = $"Couldn't change whether FileDownloadr starts when you sign in: {ex.Message}";
            }
        }
    }

    [RelayCommand]
    private void DismissMessage() => Message = null;

    // ---- Status bar ------------------------------------------------------------------------

    /// <summary>Sets the overall speed limit, in bytes per second (0 for unlimited), and remembers it.</summary>
    public Task SetOverallSpeedLimitAsync(long bytesPerSecond)
    {
        if (_manager is { } manager)
            manager.SpeedLimit = bytesPerSecond;
        if (bytesPerSecond != Settings.SpeedLimit)
            SaveSettings(Settings with { SpeedLimit = bytesPerSecond });
        _overallSpeedLimit.Show(Settings.SpeedLimit);
        OnPropertyChanged(nameof(OverallSpeedLimitText));
        return Task.CompletedTask;
    }

    /// <summary>Sets how many downloads may run at once, and remembers it.</summary>
    public void SetMaxConcurrentDownloads(int count)
    {
        SaveSettings(Settings with { MaxConcurrentDownloads = count });
        if (_manager is { } manager)
            manager.MaxConcurrentDownloads = Settings.MaxConcurrentDownloads;
        ShowConcurrency();
    }

    private void ShowConcurrency()
    {
        for (int i = 0; i < ConcurrencyChoices.Count; i++)
            ConcurrencyChoices[i].IsSelected = i + 1 == Settings.MaxConcurrentDownloads;
        OnPropertyChanged(nameof(ConcurrencyText));
    }

    /// <summary>
    /// Sets what happens once every download has finished. It happens once, after the downloads running or queued
    /// at the time (or started later) have all stopped, then goes back to doing nothing. It isn't remembered.
    /// </summary>
    public void SetWhenDone(WhenDone whenDone)
    {
        _whenDone = whenDone;
        _sawDownloadsSinceWhenDoneSet = false;
        ShowWhenDone();
        CheckWhenDone();
    }

    private void ShowWhenDone()
    {
        foreach (var choice in WhenDoneChoices)
            choice.IsSelected = choice.Label == Describe(_whenDone);
        OnPropertyChanged(nameof(WhenDoneText));
        OnPropertyChanged(nameof(IsWhenDoneSet));
    }

    private static string Describe(WhenDone whenDone) => whenDone switch
    {
        WhenDone.Sleep => "Sleep",
        WhenDone.ShutDown => "Shut down",
        _ => "Do nothing",
    };

    /// <summary>Once downloads have run and none is running or queued any more, sleeps or shuts down.</summary>
    private void CheckWhenDone()
    {
        if (_whenDone == WhenDone.Nothing)
            return;

        if (CurrentDownloads.Any(d => d.Status is DownloadStatus.Downloading or DownloadStatus.Queued))
        {
            _sawDownloadsSinceWhenDoneSet = true;
        }
        else if (_sawDownloadsSinceWhenDoneSet)
        {
            var whenDone = _whenDone;
            SetWhenDone(WhenDone.Nothing);
            _ = CarryOutAsync(whenDone);
        }
    }

    private async Task CarryOutAsync(WhenDone whenDone)
    {
        bool sleep = whenDone == WhenDone.Sleep;
        string action = sleep ? "go to sleep" : "shut down";
        var countdown = new CountdownViewModel(
            sleep ? "Going to sleep" : "Shutting down",
            left => $"All downloads have finished. The computer will {action} in {left}.",
            sleep ? "Sleep now" : "Shut down now",
            seconds: 60);
        if (!await _dialogs.ShowCountdownAsync(countdown))
            return;

        try
        {
            if (sleep)
                _platform.Power.Sleep();
            else
                _platform.Power.ShutDown();
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or PlatformNotSupportedException)
        {
            Message = $"Couldn't {action}: {ex.Message}";
        }
    }

    // ---- Notification area -----------------------------------------------------------------

    /// <summary>The window was closed and the app carries on in the notification area; says so, the first time.</summary>
    public void OnHiddenToTray()
    {
        if (Settings.TrayHintShown)
            return;

        SaveSettings(Settings with { TrayHintShown = true });
        _platform.Notifications.Show(new AppNotification(
            "FileDownloadr is still running",
            "Downloads carry on in the background. Click the icon in the notification area to open the window, or right-click it to exit.")
        {
            Clicked = _dialogs.ShowMainWindow,
        });
    }

    private void NotifyIfFinishedOrFailed(DownloadViewModel row, DownloadStatus? before)
    {
        if (row.Status == before || !Settings.ShowNotifications || _dialogs.IsAppInFront)
            return;

        if (row.IsCompleted)
        {
            _platform.Notifications.Show(new AppNotification("Download finished", row.Name)
            {
                Clicked = () => ShowDownload(row),
                Buttons =
                [
                    new NotificationButton("Open", () => _ = OpenFileAsync(row)),
                    new NotificationButton("Show in folder", () => _ = OpenFolderAsync(row)),
                ],
            });
        }
        else if (row.IsFailed)
        {
            string message = row.Item.Error is { } error ? $"{row.Name}: {error}" : row.Name;
            _platform.Notifications.Show(new AppNotification("Download failed", message)
            {
                Clicked = () => ShowDownload(row),
                Buttons = [new NotificationButton("Try again", () => _ = ResumeAsync(row))],
            });
        }
    }

    /// <summary>Brings the window forward with this download selected, if it's still in the list.</summary>
    private void ShowDownload(DownloadViewModel row)
    {
        _dialogs.ShowMainWindow();
        if (CompletedDownloads.Contains(row))
        {
            SelectedTab = CompletedTab;
            SelectedCompleted = row;
        }
        else if (CurrentDownloads.Contains(row))
        {
            SelectedTab = CurrentTab;
            SelectedCurrent = row;
        }
    }

    // ---- Actions on one download -----------------------------------------------------------

    // A row's right-click menu acts on the whole selection when the row is part of it, as in a file manager.

    public Task PauseAsync(DownloadViewModel download) => PauseAsync(RowsFor(download));

    public Task ResumeAsync(DownloadViewModel download) => ResumeAsync(RowsFor(download));

    public Task StopRecordingAsync(DownloadViewModel download) => StopRecordingAsync(RowsFor(download));

    public Task RemoveAsync(DownloadViewModel download) => RemoveAsync(RowsFor(download));

    public Task OpenFolderAsync(DownloadViewModel download) => OpenFoldersAsync(RowsFor(download));

    /// <summary>Copies the links of the download, or of every selected download (one per line).</summary>
    public Task CopyLinkAsync(DownloadViewModel download) =>
        _dialogs.SetClipboardTextAsync(string.Join(Environment.NewLine, RowsFor(download).Select(d => d.Item.Url.ToString())));

    /// <summary>Sets the own speed limit, in bytes per second (0 for unlimited), of the download or the selection.</summary>
    public async Task SetSpeedLimitAsync(DownloadViewModel download, long bytesPerSecond)
    {
        foreach (var each in RowsFor(download).Where(d => !d.IsCompleted))
            await RunAsync(m => m.SetSpeedLimitAsync(each.Id, bytesPerSecond));
    }

    /// <summary>Asks for a speed limit for the download (or the selection) that isn't a preset; null if cancelled.</summary>
    public Task<long?> AskForCustomSpeedLimitAsync(DownloadViewModel download, long current)
    {
        int count = RowsFor(download).Count(d => !d.IsCompleted);
        return AskForCustomSpeedLimitAsync(count > 1 ? $"the {count} selected downloads" : $"“{download.Name}”", current);
    }

    /// <summary>Asks the user for a speed limit that isn't a preset; null if they cancel.</summary>
    public async Task<long?> AskForCustomSpeedLimitAsync(string what, long current)
    {
        var custom = new CustomSpeedLimitViewModel(what, current);
        return await _dialogs.ShowCustomSpeedLimitAsync(custom) ? custom.BytesPerSecond : null;
    }

    public async Task OpenFileAsync(DownloadViewModel download)
    {
        if (download.Item.FinalPath is not { } path)
            return;
        if (!File.Exists(path))
            Message = $"“{Path.GetFileName(path)}” is no longer there. It may have been moved or deleted.";
        else if (!await _dialogs.OpenFileAsync(path))
            Message = $"Couldn't open “{Path.GetFileName(path)}”.";
    }

    private async Task PauseAsync(IReadOnlyList<DownloadViewModel> downloads)
    {
        foreach (var download in downloads.Where(d => d.CanPause))
            await RunAsync(m => m.PauseAsync(download.Id));
    }

    private async Task ResumeAsync(IReadOnlyList<DownloadViewModel> downloads)
    {
        foreach (var download in downloads.Where(d => d.CanResume))
            await RunAsync(m => m.ResumeAsync(download.Id));
    }

    private async Task StopRecordingAsync(IReadOnlyList<DownloadViewModel> downloads)
    {
        foreach (var download in downloads.Where(d => d.CanStopRecording))
            await RunAsync(m => m.StopRecordingAsync(download.Id));
    }

    /// <summary>Removes downloads, asking first if any is unfinished (its partial file is deleted; finished files are kept).</summary>
    private async Task RemoveAsync(IReadOnlyList<DownloadViewModel> downloads)
    {
        if (downloads.Count == 0)
            return;

        var unfinished = downloads.Where(d => !d.IsCompleted).ToList();
        if (unfinished.Count > 0)
        {
            long downloaded = unfinished.Sum(d => d.Item.DownloadedBytes);
            string what = downloads.Count == 1 ? $"“{downloads[0].Name}”" : $"{downloads.Count} downloads";
            string message = downloaded > 0
                ? $"Remove {what}? The {Format.Bytes(downloaded)} downloaded so far will be deleted."
                : $"Remove {what}?";
            if (!await _dialogs.ConfirmAsync(downloads.Count == 1 ? "Remove download" : "Remove downloads", message, "Remove"))
                return;
        }

        foreach (var download in downloads)
            await RunAsync(m => m.RemoveAsync(download.Id), "Couldn't remove the download");
    }

    private async Task OpenFoldersAsync(IReadOnlyList<DownloadViewModel> downloads)
    {
        var folders = downloads
            .Select(d => d.Item.FinalPath is { } path ? Path.GetDirectoryName(path)! : d.Item.DestinationDirectory)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (string folder in folders)
        {
            if (!Directory.Exists(folder))
                Message = $"The folder {folder} doesn't exist yet.";
            else if (!await _dialogs.OpenFolderAsync(folder))
                Message = $"Couldn't open {folder}.";
        }
    }

    // ---- Selection and sorting -------------------------------------------------------------

    /// <summary>
    /// The view reports every selected row on a tab (several can be picked with Ctrl or Shift). The first-clicked one
    /// stays <see cref="SelectedCurrent"/> or <see cref="SelectedCompleted"/>.
    /// </summary>
    public void SetSelection(int tab, IReadOnlyList<DownloadViewModel> rows)
    {
        if (_reordering)
            return;
        if (tab == CompletedTab)
            _completedSelection = [.. rows];
        else
            _currentSelection = [.. rows];
        OnSelectionChanged();
    }

    /// <summary>The rows a right-click on this one acts on: the whole selection if it's part of it, otherwise just it.</summary>
    private IReadOnlyList<DownloadViewModel> RowsFor(DownloadViewModel row)
    {
        var selection = SelectionFor(CompletedDownloads.Contains(row) ? CompletedTab : CurrentTab);
        return selection.Contains(row) ? selection : [row];
    }

    private static List<DownloadViewModel> SelectionOn(
        IEnumerable<DownloadViewModel> list, IReadOnlyList<DownloadViewModel> selection, DownloadViewModel? first) =>
        [.. list.Where(row => row == first || selection.Contains(row))];

    partial void OnSelectedTabChanged(int value) => OnSelectionChanged();

    partial void OnSelectedCurrentChanged(DownloadViewModel? value)
    {
        if (_reordering)
            return; // Put back once the rows have moved.

        // Picking one row on its own (as a plain click does) replaces the selection.
        if (value is null || !_currentSelection.Contains(value))
            _currentSelection = [];
        OnSelectionChanged();
    }

    partial void OnSelectedCompletedChanged(DownloadViewModel? value)
    {
        if (_reordering)
            return;
        if (value is null || !_completedSelection.Contains(value))
            _completedSelection = [];
        OnSelectionChanged();
    }

    private void OnSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedDownload));
        OnPropertyChanged(nameof(SelectedDownloads));
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(CanLimitSelected));
        OnPropertyChanged(nameof(CanStopRecordingSelected));
        StopRecordingSelectedCommand.NotifyCanExecuteChanged();
        PauseSelectedCommand.NotifyCanExecuteChanged();
        ResumeSelectedCommand.NotifyCanExecuteChanged();
        RemoveSelectedCommand.NotifyCanExecuteChanged();
        OpenSelectedCommand.NotifyCanExecuteChanged();
        OpenSelectedFolderCommand.NotifyCanExecuteChanged();
    }

    private void OnSortChanged(ObservableCollection<DownloadViewModel> list, DownloadColumns columns)
    {
        Sort(list, columns);
        SaveSettings(list == CurrentDownloads
            ? Settings with { CurrentSort = columns.SortSetting }
            : Settings with { CompletedSort = columns.SortSetting });
    }

    /// <summary>Remembers the column widths, once the user has finished dragging a boundary.</summary>
    public void SaveColumnWidths() => SaveSettings(Settings with
    {
        CurrentColumnWidths = CurrentColumns.WidthSetting,
        CompletedColumnWidths = CompletedColumns.WidthSetting,
    });

    /// <summary>
    /// Rows of a tab's list (<see cref="CurrentTab"/> or <see cref="CompletedTab"/>) were moved to keep it sorted. A
    /// list forgets the selected rows that move, so the window selects <see cref="SelectionFor"/> that tab again.
    /// </summary>
    public event EventHandler<int>? Reordered;

    /// <summary>Every selected row on a tab, in list order.</summary>
    public IReadOnlyList<DownloadViewModel> SelectionFor(int tab) => tab == CompletedTab
        ? SelectionOn(CompletedDownloads, _completedSelection, SelectedCompleted)
        : SelectionOn(CurrentDownloads, _currentSelection, SelectedCurrent);

    /// <summary>
    /// Puts the rows in order, moving only the ones out of place. The selection is kept: while rows move, the list
    /// reports them deselected, which is ignored.
    /// </summary>
    private void Sort(ObservableCollection<DownloadViewModel> list, DownloadColumns columns)
    {
        var sorted = list.Order(Comparer<DownloadViewModel>.Create(columns.Compare)).ToList();
        if (sorted.SequenceEqual(list))
            return;

        bool completed = list == CompletedDownloads;
        var (first, selection) = completed ? (SelectedCompleted, _completedSelection) : (SelectedCurrent, _currentSelection);
        _reordering = true;
        try
        {
            for (int i = 0; i < sorted.Count; i++)
            {
                if (!ReferenceEquals(list[i], sorted[i]))
                    list.Move(list.IndexOf(sorted[i]), i);
            }
        }
        finally
        {
            _reordering = false;
        }

        if (completed)
        {
            SelectedCompleted = first;
            _completedSelection = selection;
        }
        else
        {
            SelectedCurrent = first;
            _currentSelection = selection;
        }

        OnSelectionChanged();
        Reordered?.Invoke(this, completed ? CompletedTab : CurrentTab);
    }

    // ---- Updates from the manager ----------------------------------------------------------

    /// <summary>Adds or updates a row. A download that has just finished moves to the Completed tab.</summary>
    internal void OnAddedOrChanged(DownloadItem item)
    {
        if (Find(item.Id) is { } row)
        {
            bool wasCompleted = row.IsCompleted;
            var before = row.Status;
            row.Update(item);
            NotifyIfFinishedOrFailed(row, before);
            if (!wasCompleted && row.IsCompleted)
            {
                _currentSelection = [.. _currentSelection.Where(r => r != row)];
                if (SelectedCurrent == row)
                    SelectedCurrent = null;
                CurrentDownloads.Remove(row);
                CompletedDownloads.Insert(0, row);
                Sort(CompletedDownloads, CompletedColumns);
            }
            else if (row.IsCompleted)
            {
                ResortAfterChange(CompletedDownloads, CompletedColumns, statusChanged: false);
            }
            else
            {
                ResortAfterChange(CurrentDownloads, CurrentColumns, statusChanged: row.Status != before);
            }

            if (SelectedDownloads.Contains(row))
                OnSelectionChanged();
        }
        else
        {
            row = new DownloadViewModel(item, this);
            if (row.IsCompleted)
            {
                CompletedDownloads.Insert(0, row);
                Sort(CompletedDownloads, CompletedColumns);
            }
            else
            {
                CurrentDownloads.Add(row);
                Sort(CurrentDownloads, CurrentColumns);
            }

            NotifyIfFinishedOrFailed(row, before: null); // A small file may finish before we hear it was added.
        }

        RefreshSummary();
    }

    /// <summary>
    /// Re-sorts after a row changed, unless the list is sorted by something that changes with every progress report
    /// and the download didn't start, stop or finish: rows jumping about every second would be hard to follow.
    /// </summary>
    private void ResortAfterChange(ObservableCollection<DownloadViewModel> list, DownloadColumns columns, bool statusChanged)
    {
        if (statusChanged || columns.SortColumn is { ChangesOften: false })
            Sort(list, columns);
    }

    private void OnRemoved(Guid id)
    {
        if (CurrentDownloads.FirstOrDefault(d => d.Id == id) is { } current)
            CurrentDownloads.Remove(current);
        else if (CompletedDownloads.FirstOrDefault(d => d.Id == id) is { } completed)
            CompletedDownloads.Remove(completed);
    }

    private DownloadViewModel? Find(Guid id) => AllDownloads.FirstOrDefault(d => d.Id == id);

    private void RefreshSummary()
    {
        IsCurrentEmpty = IsLoaded && CurrentDownloads.Count == 0;
        IsCompletedEmpty = IsLoaded && CompletedDownloads.Count == 0;
        CurrentEmptyTitle = CompletedDownloads.Count == 0 ? "No downloads yet" : "Nothing downloading";
        CurrentCountText = CurrentDownloads.Count > 0 ? CurrentDownloads.Count.ToString(CultureInfo.CurrentCulture) : "";
        CompletedCountText = CompletedDownloads.Count > 0 ? CompletedDownloads.Count.ToString(CultureInfo.CurrentCulture) : "";

        int downloading = CurrentDownloads.Count(d => d.Status == DownloadStatus.Downloading);
        int queued = CurrentDownloads.Count(d => d.Status == DownloadStatus.Queued);
        int failed = CurrentDownloads.Count(d => d.Status == DownloadStatus.Failed);
        var parts = new List<string>();
        if (downloading > 0)
            parts.Add($"{downloading} downloading");
        if (queued > 0)
            parts.Add($"{queued} queued");
        if (failed > 0)
            parts.Add($"{failed} failed");
        SummaryText = parts.Count > 0 ? string.Join(" · ", parts) : CurrentDownloads.Count == 0 ? "" : "Nothing downloading";

        double speed = CurrentDownloads.Where(d => d.IsDownloading).Sum(d => d.Item.BytesPerSecond);
        TotalSpeedText = downloading > 0 ? Format.Speed(speed) : "";
        TrayToolTip = parts.Count == 0 ? "FileDownloadr"
            : TotalSpeedText.Length > 0 ? $"FileDownloadr\n{SummaryText} · {TotalSpeedText}"
            : $"FileDownloadr\n{SummaryText}";

        CheckWhenDone();
    }

    private void SaveSettings(AppSettings settings)
    {
        Settings = settings.Normalised();
        try
        {
            _settingsStore.Save(Settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = $"Couldn't save your settings: {ex.Message}";
        }
    }

    private async Task RunAsync(Func<DownloadManager, Task> action, string failure = "Something went wrong")
    {
        if (_manager is not { } manager)
            return;
        try
        {
            await action(manager);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = $"{failure}: {ex.Message}";
        }
    }
}

/// <summary>What happens once every download has finished.</summary>
public enum WhenDone
{
    Nothing,
    Sleep,
    ShutDown,
}
