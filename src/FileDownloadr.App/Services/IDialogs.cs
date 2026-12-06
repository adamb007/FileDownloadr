using FileDownloadr.App.ViewModels;

namespace FileDownloadr.App.Services;

/// <summary>Everything the view models need from windows and the desktop, so they can be tested without a UI.</summary>
public interface IDialogs
{
    /// <summary>Shows the Add Download dialog; it adds the download itself.</summary>
    Task ShowAddDownloadAsync(AddDownloadViewModel viewModel);

    /// <summary>Returns true if the user saved the settings.</summary>
    Task<bool> ShowSettingsAsync(SettingsViewModel viewModel);

    Task<bool> ConfirmAsync(string title, string message, string confirmText);

    /// <summary>Asks for a speed limit for one download; null if the user cancelled.</summary>
    Task<SpeedLimitOption?> PickSpeedLimitAsync(string fileName, SpeedLimitOption current);

    /// <summary>Lets the user pick a folder; null if they cancelled.</summary>
    Task<string?> PickFolderAsync(string title, string? startFolder);

    Task<string?> GetClipboardTextAsync();

    Task SetClipboardTextAsync(string text);

    /// <summary>Opens a file with its default app. Returns false if that wasn't possible.</summary>
    Task<bool> OpenFileAsync(string path);

    /// <summary>Opens a folder in the file manager. Returns false if that wasn't possible.</summary>
    Task<bool> OpenFolderAsync(string path);
}
