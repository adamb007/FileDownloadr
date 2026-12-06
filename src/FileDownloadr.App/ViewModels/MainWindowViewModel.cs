using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileDownloadr.App.Services;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Queue;

namespace FileDownloadr.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly DownloadEngine _engine;
    private readonly SettingsStore _settingsStore;
    private readonly IDialogs _dialogs;
    private readonly Action<Action> _postToUi;
    private DownloadManager? _manager;

    /// <param name="postToUi">Runs an action on the UI thread later; manager events arrive on background threads.</param>
    public MainWindowViewModel(DownloadEngine engine, SettingsStore settingsStore, IDialogs dialogs, Action<Action> postToUi)
    {
        _engine = engine;
        _settingsStore = settingsStore;
        _dialogs = dialogs;
        _postToUi = postToUi;
        Settings = settingsStore.Load();
        SelectedSpeedLimit = SpeedLimitOption.For(Settings.SpeedLimit);
        Downloads.CollectionChanged += (_, _) => RefreshSummary();
    }

    public ObservableCollection<DownloadViewModel> Downloads { get; } = [];

    public AppSettings Settings { get; private set; }

    public static IReadOnlyList<SpeedLimitOption> SpeedLimitOptions => SpeedLimitOption.Presets;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PauseSelectedCommand), nameof(ResumeSelectedCommand), nameof(RemoveSelectedCommand))]
    public partial DownloadViewModel? SelectedDownload { get; set; }

    /// <summary>The overall speed limit.</summary>
    [ObservableProperty]
    public partial SpeedLimitOption SelectedSpeedLimit { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommand), nameof(PauseAllCommand),
        nameof(ResumeAllCommand), nameof(SettingsCommand))]
    public partial bool IsLoaded { get; private set; }

    /// <summary>A problem to tell the user about, shown above the status bar until dismissed.</summary>
    [ObservableProperty]
    public partial string? Message { get; set; }

    [ObservableProperty]
    public partial string SummaryText { get; private set; } = "";

    [ObservableProperty]
    public partial string TotalSpeedText { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsEmpty { get; private set; }

    /// <summary>Loads saved downloads and starts the queue.</summary>
    public async Task LoadAsync()
    {
        try
        {
            var manager = await DownloadManager.LoadAsync(_engine);
            manager.MaxConcurrentDownloads = Settings.MaxConcurrentDownloads;
            manager.SpeedLimit = Settings.SpeedLimit;

            foreach (var item in manager.Downloads)
                Downloads.Add(new DownloadViewModel(item, this));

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
            SelectedDownload = Find(item.Id);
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
    [RelayCommand]
    private Task OpenSelectedAsync() =>
        SelectedDownload is { IsCompleted: true } d ? OpenFileAsync(d) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(IsLoaded))]
    private Task PauseAllAsync() => RunAsync(m => m.PauseAllAsync());

    [RelayCommand(CanExecute = nameof(IsLoaded))]
    private Task ResumeAllAsync() => RunAsync(m => m.ResumeAllAsync());

    [RelayCommand(CanExecute = nameof(IsLoaded))]
    private async Task SettingsAsync()
    {
        var settings = new SettingsViewModel(Settings, _dialogs);
        if (!await _dialogs.ShowSettingsAsync(settings))
            return;

        SaveSettings(settings.ToSettings(Settings));
        if (_manager is { } manager)
            manager.MaxConcurrentDownloads = Settings.MaxConcurrentDownloads;
    }

    [RelayCommand]
    private void DismissMessage() => Message = null;

    partial void OnSelectedSpeedLimitChanged(SpeedLimitOption value)
    {
        if (_manager is { } manager)
            manager.SpeedLimit = value.BytesPerSecond;
        if (value.BytesPerSecond != Settings.SpeedLimit)
            SaveSettings(Settings with { SpeedLimit = value.BytesPerSecond });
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

    public async Task ChangeSpeedLimitAsync(DownloadViewModel download)
    {
        var current = SpeedLimitOption.For(download.Item.SpeedLimit);
        if (await _dialogs.PickSpeedLimitAsync(download.Name, current) is { } chosen && chosen != current)
            await RunAsync(m => m.SetSpeedLimitAsync(download.Id, chosen.BytesPerSecond));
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

    private void OnAddedOrChanged(DownloadItem item)
    {
        if (Find(item.Id) is { } existing)
        {
            existing.Update(item);
            if (existing == SelectedDownload)
            {
                PauseSelectedCommand.NotifyCanExecuteChanged();
                ResumeSelectedCommand.NotifyCanExecuteChanged();
            }
        }
        else
        {
            Downloads.Add(new DownloadViewModel(item, this));
        }

        RefreshSummary();
    }

    private void OnRemoved(Guid id)
    {
        if (Find(id) is { } existing)
            Downloads.Remove(existing);
    }

    private DownloadViewModel? Find(Guid id) => Downloads.FirstOrDefault(d => d.Id == id);

    private void RefreshSummary()
    {
        IsEmpty = IsLoaded && Downloads.Count == 0;

        int downloading = Downloads.Count(d => d.Status == DownloadStatus.Downloading);
        int queued = Downloads.Count(d => d.Status == DownloadStatus.Queued);
        int failed = Downloads.Count(d => d.Status == DownloadStatus.Failed);
        var parts = new List<string>();
        if (downloading > 0)
            parts.Add($"{downloading} downloading");
        if (queued > 0)
            parts.Add($"{queued} queued");
        if (failed > 0)
            parts.Add($"{failed} failed");
        SummaryText = parts.Count > 0 ? string.Join(" · ", parts) : Downloads.Count == 0 ? "" : "Nothing downloading";

        double speed = Downloads.Where(d => d.IsDownloading).Sum(d => d.Item.BytesPerSecond);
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
