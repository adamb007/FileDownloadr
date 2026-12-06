using Avalonia.Controls;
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

    public Task<bool> ConfirmAsync(string title, string message, string confirmText) =>
        new ConfirmWindow(title, message, confirmText).ShowDialog<bool>(owner);

    public Task<SpeedLimitOption?> PickSpeedLimitAsync(string fileName, SpeedLimitOption current) =>
        new SpeedLimitWindow(fileName, current).ShowDialog<SpeedLimitOption?>(owner);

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
}
