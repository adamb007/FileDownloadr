using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileDownloadr.App.Platform;
using FileDownloadr.App.Services;
using FileDownloadr.Core.Downloads;

namespace FileDownloadr.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly IDialogs _dialogs;

    public SettingsViewModel(AppSettings settings, IDialogs dialogs, PlatformServices platform)
    {
        _dialogs = dialogs;
        DownloadFolder = settings.DownloadFolder;
        Connections = settings.Connections;
        MaxConcurrentDownloads = settings.MaxConcurrentDownloads;
        CloseToTray = settings.CloseToTray;
        ShowNotifications = settings.ShowNotifications;
        CanShowNotifications = platform.Notifications.IsSupported;
        CanStartWithSystem = platform.StartWithSystem.IsSupported;
        StartedWithSystem = CanStartWithSystem && IsStartingWithSystem(platform.StartWithSystem);
        StartWithSystem = StartedWithSystem;
    }

    [ObservableProperty]
    public partial string DownloadFolder { get; set; }

    [ObservableProperty]
    public partial int Connections { get; set; }

    [ObservableProperty]
    public partial int MaxConcurrentDownloads { get; set; }

    [ObservableProperty]
    public partial bool CloseToTray { get; set; }

    [ObservableProperty]
    public partial bool ShowNotifications { get; set; }

    [ObservableProperty]
    public partial bool StartWithSystem { get; set; }

    /// <summary>Whether the app started with the system when the dialog opened.</summary>
    public bool StartedWithSystem { get; }

    public bool CanShowNotifications { get; }

    public bool CanStartWithSystem { get; }

    public static int MaxConnections => DownloadRequest.MaxAllowedConnections;

    public static int MaxSimultaneous => SettingsLimits.MaxConcurrentDownloads;

    public AppSettings ToSettings(AppSettings current) => (current with
    {
        DownloadFolder = DownloadFolder.Trim(),
        Connections = Connections,
        MaxConcurrentDownloads = MaxConcurrentDownloads,
        CloseToTray = CloseToTray,
        ShowNotifications = ShowNotifications,
    }).Normalised();

    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (await _dialogs.PickFolderAsync("Default download folder", DownloadFolder) is { } folder)
            DownloadFolder = folder;
    }

    private static bool IsStartingWithSystem(IStartWithSystem startWithSystem)
    {
        try
        {
            return startWithSystem.IsEnabled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }
}
