using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileDownloadr.App.Services;
using FileDownloadr.Core.Downloads;

namespace FileDownloadr.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly IDialogs _dialogs;

    public SettingsViewModel(AppSettings settings, IDialogs dialogs)
    {
        _dialogs = dialogs;
        DownloadFolder = settings.DownloadFolder;
        Connections = settings.Connections;
        MaxConcurrentDownloads = settings.MaxConcurrentDownloads;
    }

    [ObservableProperty]
    public partial string DownloadFolder { get; set; }

    [ObservableProperty]
    public partial int Connections { get; set; }

    [ObservableProperty]
    public partial int MaxConcurrentDownloads { get; set; }

    public static int MaxConnections => DownloadRequest.MaxAllowedConnections;

    public static int MaxSimultaneous => SettingsLimits.MaxConcurrentDownloads;

    public AppSettings ToSettings(AppSettings current) => (current with
    {
        DownloadFolder = DownloadFolder.Trim(),
        Connections = Connections,
        MaxConcurrentDownloads = MaxConcurrentDownloads,
    }).Normalised();

    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (await _dialogs.PickFolderAsync("Default download folder", DownloadFolder) is { } folder)
            DownloadFolder = folder;
    }
}
