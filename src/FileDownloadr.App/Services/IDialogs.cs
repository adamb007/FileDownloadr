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

    /// <summary>
    /// Asks a question with a few answers (the first is the main one) and Cancel. Returns the index of the answer, or
    /// -1 if the user cancelled.
    /// </summary>
    Task<int> ChooseAsync(string title, string message, IReadOnlyList<string> answers);

    /// <summary>Asks for a speed limit of the user's choosing. Returns true if they chose one.</summary>
    Task<bool> ShowCustomSpeedLimitAsync(CustomSpeedLimitViewModel viewModel);

    /// <summary>Lets the user pick a folder; null if they cancelled.</summary>
    Task<string?> PickFolderAsync(string title, string? startFolder);

    Task<string?> GetClipboardTextAsync();

    Task SetClipboardTextAsync(string text);

    /// <summary>Opens a file with its default app. Returns false if that wasn't possible.</summary>
    Task<bool> OpenFileAsync(string path);

    /// <summary>Opens a folder in the file manager. Returns false if that wasn't possible.</summary>
    Task<bool> OpenFolderAsync(string path);

    /// <summary>The main window is showing and is the active window, so the user can see what's happening.</summary>
    bool IsAppInFront { get; }

    /// <summary>Shows the main window (from the notification area, or minimised) and brings it to the front.</summary>
    void ShowMainWindow();

    /// <summary>
    /// Counts down before doing something drastic (shutting down), on top of other windows even when the main
    /// window is hidden. Returns true if the time ran out or the user said go ahead; false if they cancelled.
    /// </summary>
    Task<bool> ShowCountdownAsync(CountdownViewModel viewModel);
}
