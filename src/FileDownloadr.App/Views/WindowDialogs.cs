using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using FileDownloadr.App.Services;
using FileDownloadr.App.ViewModels;

namespace FileDownloadr.App.Views;

/// <summary>Dialogs, clipboard and file opening for the view models, using Avalonia's portable APIs.</summary>
internal sealed class WindowDialogs(Window owner) : IDialogs
{
    public Task ShowAddDownloadAsync(AddDownloadViewModel viewModel) =>
        new AddDownloadWindow { DataContext = viewModel }.ShowDialog(owner);

    public Task<bool> ShowSettingsAsync(SettingsViewModel viewModel) =>
        new SettingsWindow { DataContext = viewModel }.ShowDialog<bool>(owner);

    public async Task<bool> ConfirmAsync(string title, string message, string confirmText) =>
        await ChooseAsync(title, message, [confirmText]) == 0;

    public async Task<int> ChooseAsync(string title, string message, IReadOnlyList<string> answers) =>
        await new ConfirmWindow(title, message, answers).ShowDialog<int?>(InFront()) ?? -1;

    /// <summary>The window in front, such as Add Download while it's open, so a question asked from it shows above it.</summary>
    private Window InFront() =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows
            .LastOrDefault(w => w.IsVisible && w.IsActive) ?? owner;

    public Task<bool> ShowCustomSpeedLimitAsync(CustomSpeedLimitViewModel viewModel) =>
        new CustomSpeedLimitWindow { DataContext = viewModel }.ShowDialog<bool>(owner);

    public async Task<string?> PickFolderAsync(string title, string? startFolder)
    {
        var storage = owner.StorageProvider;
        var options = new FolderPickerOpenOptions { Title = title, AllowMultiple = false };
        if (!string.IsNullOrWhiteSpace(startFolder) && Directory.Exists(startFolder))
            options.SuggestedStartLocation = await storage.TryGetFolderFromPathAsync(startFolder);

        var folders = await storage.OpenFolderPickerAsync(options);
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public async Task<string?> GetClipboardTextAsync() =>
        owner.Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;

    public Task SetClipboardTextAsync(string text) => owner.Clipboard?.SetTextAsync(text) ?? Task.CompletedTask;

    public Task<bool> OpenFileAsync(string path) => owner.Launcher.LaunchFileInfoAsync(new FileInfo(path));

    public Task<bool> OpenFolderAsync(string path) => owner.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path));

    public bool IsAppInFront => owner.IsVisible && owner.IsActive && owner.WindowState != WindowState.Minimized;

    public void ShowMainWindow()
    {
        owner.Show();
        if (owner.WindowState == WindowState.Minimized)
            owner.WindowState = WindowState.Normal;
        owner.Activate();
    }

    /// <summary>Not owned by the main window, which may be hidden: on its own, on top of everything.</summary>
    public Task<bool> ShowCountdownAsync(CountdownViewModel viewModel)
    {
        var done = new TaskCompletionSource<bool>();
        var window = new CountdownWindow { DataContext = viewModel };
        window.Closed += (_, _) => done.TrySetResult(window.GoAhead);
        window.Show();
        window.Activate();
        return done.Task;
    }
}
