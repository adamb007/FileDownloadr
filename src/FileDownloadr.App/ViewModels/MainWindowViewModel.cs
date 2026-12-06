using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileDownloadr.App.Services;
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
    private readonly Action<Action> _postToUi;
    private readonly SpeedLimitMenu _overallSpeedLimit;
    private DownloadManager? _manager;

    /// <param name="history">Where finished downloads are kept, for the Completed tab.</param>
    /// <param name="postToUi">Runs an action on the UI thread later; manager events arrive on background threads.</param>
    public MainWindowViewModel(
        DownloadEngine engine,
        IDownloadHistory history,
        SettingsStore settingsStore,
        IDialogs dialogs,
        Action<Action> postToUi)
    {
        _engine = engine;
        _history = history;
        _settingsStore = settingsStore;
        _dialogs = dialogs;
        _postToUi = postToUi;
        Settings = settingsStore.Load();

        _overallSpeedLimit = new SpeedLimitMenu(SetOverallSpeedLimitAsync,
            current => AskForCustomSpeedLimitAsync("all downloads together", current));
        _overallSpeedLimit.Show(Settings.SpeedLimit);
        ConcurrencyChoices = [.. Enumerable.Range(1, SettingsLimits.MaxConcurrentDownloads)
            .Select(n => new MenuChoice(n.ToString(CultureInfo.CurrentCulture), new RelayCommand(() => SetMaxConcurrentDownloads(n))))];
        ShowConcurrency();

        CurrentDownloads.CollectionChanged += (_, _) => RefreshSummary();
        CompletedDownloads.CollectionChanged += (_, _) =>
        {
            RefreshSummary();
            ClearCompletedCommand.NotifyCanExecuteChanged();
        };
    }

    /// <summary>Downloads that haven't finished: running, queued, paused and failed, in queue order.</summary>
    public ObservableCollection<DownloadViewModel> CurrentDownloads { get; } = [];

    /// <summary>Finished downloads, most recent first.</summary>
    public ObservableCollection<DownloadViewModel> CompletedDownloads { get; } = [];

    public IEnumerable<DownloadViewModel> AllDownloads => CurrentDownloads.Concat(CompletedDownloads);

    public AppSettings Settings { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedDownload), nameof(IsCompletedTab), nameof(CanLimitSelected))]
    [NotifyCanExecuteChangedFor(nameof(PauseSelectedCommand), nameof(ResumeSelectedCommand), nameof(RemoveSelectedCommand),
        nameof(OpenSelectedCommand), nameof(OpenSelectedFolderCommand))]
    public partial int SelectedTab { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedDownload), nameof(CanLimitSelected))]
    [NotifyCanExecuteChangedFor(nameof(PauseSelectedCommand), nameof(ResumeSelectedCommand), nameof(RemoveSelectedCommand),
        nameof(OpenSelectedCommand), nameof(OpenSelectedFolderCommand))]
    public partial DownloadViewModel? SelectedCurrent { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedDownload), nameof(CanLimitSelected))]
    [NotifyCanExecuteChangedFor(nameof(PauseSelectedCommand), nameof(ResumeSelectedCommand), nameof(RemoveSelectedCommand),
        nameof(OpenSelectedCommand), nameof(OpenSelectedFolderCommand))]
    public partial DownloadViewModel? SelectedCompleted { get; set; }

    /// <summary>The selected row on the tab being shown; the toolbar acts on it.</summary>
    public DownloadViewModel? SelectedDownload => IsCompletedTab ? SelectedCompleted : SelectedCurrent;

    public bool IsCompletedTab => SelectedTab == CompletedTab;

    /// <summary>The selected download can be given its own speed limit.</summary>
    public bool CanLimitSelected => SelectedDownload is { IsCompleted: false };

    /// <summary>The overall speed limit: the presets and "Custom…", with the current one ticked.</summary>
    public IReadOnlyList<MenuChoice> OverallSpeedLimitChoices => _overallSpeedLimit.Choices;

    public string OverallSpeedLimitText => SpeedLimitOption.For(Settings.SpeedLimit).Label;

    /// <summary>How many downloads may run at once.</summary>
    public IReadOnlyList<MenuChoice> ConcurrencyChoices { get; }

    public string ConcurrencyText => $"{Settings.MaxConcurrentDownloads} at a time";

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
            foreach (var item in items.Where(i => i.Status == DownloadStatus.Completed).OrderByDescending(i => i.CompletedAt))
                CompletedDownloads.Add(new DownloadViewModel(item, this));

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
        if (_manager is null)
            return;

        string? url = AddDownloadViewModel.AsDownloadLink(await _dialogs.GetClipboardTextAsync());
        var add = new AddDownloadViewModel(_manager, _dialogs, Settings, url);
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
    private Task PauseSelectedAsync() => SelectedDownload is { } d ? PauseAsync(d) : Task.CompletedTask;

    private bool CanPauseSelected() => SelectedDownload?.CanPause == true;

    [RelayCommand(CanExecute = nameof(CanResumeSelected))]
    private Task ResumeSelectedAsync() => SelectedDownload is { } d ? ResumeAsync(d) : Task.CompletedTask;

    private bool CanResumeSelected() => SelectedDownload?.CanResume == true;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task RemoveSelectedAsync() => SelectedDownload is { } d ? RemoveAsync(d) : Task.CompletedTask;

    private bool HasSelection() => SelectedDownload is not null;

    /// <summary>Double-click or Enter: opens a finished file.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenSelected))]
    private Task OpenSelectedAsync() => SelectedDownload is { IsCompleted: true } d ? OpenFileAsync(d) : Task.CompletedTask;

    private bool CanOpenSelected() => SelectedDownload?.IsCompleted == true;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task OpenSelectedFolderAsync() => SelectedDownload is { } d ? OpenFolderAsync(d) : Task.CompletedTask;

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
        var settings = new SettingsViewModel(Settings, _dialogs);
        if (!await _dialogs.ShowSettingsAsync(settings))
            return;

        SaveSettings(settings.ToSettings(Settings));
        if (_manager is { } manager)
            manager.MaxConcurrentDownloads = Settings.MaxConcurrentDownloads;
        ShowConcurrency();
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

    // ---- Actions on one download -----------------------------------------------------------

    public Task PauseAsync(DownloadViewModel download) => RunAsync(m => m.PauseAsync(download.Id));

    public Task ResumeAsync(DownloadViewModel download) => RunAsync(m => m.ResumeAsync(download.Id));

    public async Task RemoveAsync(DownloadViewModel download)
    {
        // A finished file is kept, so only unfinished downloads lose anything.
        if (!download.IsCompleted)
        {
            string message = download.Item.DownloadedBytes > 0
                ? $"Remove “{download.Name}”? The {Format.Bytes(download.Item.DownloadedBytes)} downloaded so far will be deleted."
                : $"Remove “{download.Name}”?";
            if (!await _dialogs.ConfirmAsync("Remove download", message, "Remove"))
                return;
        }

        await RunAsync(m => m.RemoveAsync(download.Id), "Couldn't remove the download");
    }

    /// <summary>Sets one download's own speed limit, in bytes per second (0 for unlimited).</summary>
    public Task SetSpeedLimitAsync(DownloadViewModel download, long bytesPerSecond) =>
        RunAsync(m => m.SetSpeedLimitAsync(download.Id, bytesPerSecond));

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

    public async Task OpenFolderAsync(DownloadViewModel download)
    {
        string folder = download.Item.FinalPath is { } path ? Path.GetDirectoryName(path)! : download.Item.DestinationDirectory;
        if (!Directory.Exists(folder))
            Message = $"The folder {folder} doesn't exist yet.";
        else if (!await _dialogs.OpenFolderAsync(folder))
            Message = $"Couldn't open {folder}.";
    }

    public Task CopyLinkAsync(DownloadViewModel download) => _dialogs.SetClipboardTextAsync(download.Item.Url.ToString());

    // ---- Updates from the manager ----------------------------------------------------------

    /// <summary>Adds or updates a row. A download that has just finished moves to the top of the Completed tab.</summary>
    internal void OnAddedOrChanged(DownloadItem item)
    {
        if (Find(item.Id) is { } row)
        {
            bool wasCompleted = row.IsCompleted;
            row.Update(item);
            if (!wasCompleted && row.IsCompleted)
            {
                if (SelectedCurrent == row)
                    SelectedCurrent = null;
                CurrentDownloads.Remove(row);
                CompletedDownloads.Insert(0, row);
            }

            if (row == SelectedDownload)
            {
                PauseSelectedCommand.NotifyCanExecuteChanged();
                ResumeSelectedCommand.NotifyCanExecuteChanged();
                OpenSelectedCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(CanLimitSelected));
            }
        }
        else
        {
            row = new DownloadViewModel(item, this);
            if (row.IsCompleted)
                CompletedDownloads.Insert(0, row);
            else
                CurrentDownloads.Add(row);
        }

        RefreshSummary();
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
