using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Headless;
using FileDownloadr.App.Services;
using FileDownloadr.App.ViewModels;
using FileDownloadr.Core.Tests.Infrastructure;

[assembly: AvaloniaTestApplication(typeof(FileDownloadr.App.Tests.Infrastructure.TestAppBuilder))]

namespace FileDownloadr.App.Tests.Infrastructure;

/// <summary>Runs the real app (styles and all) headless, drawing with Skia so windows can be captured as images.</summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>
/// Stands in for the UI thread in view-model tests: manager events queue up here and run on the test's own
/// flow when <see cref="RunPending"/> is called, as they would one at a time on the real UI thread.
/// </summary>
internal sealed class UiQueue
{
    private readonly ConcurrentQueue<Action> _pending = new();

    public void Post(Action action) => _pending.Enqueue(action);

    public void RunPending()
    {
        while (_pending.TryDequeue(out var action))
            action();
    }

    public Task UntilAsync(Func<bool> condition) => Wait.UntilAsync(() =>
    {
        RunPending();
        return condition();
    });
}

/// <summary>Scripted answers for every dialog, and a record of what was asked.</summary>
internal sealed class FakeDialogs : IDialogs
{
    public string? Clipboard { get; set; }

    /// <summary>What the user does in the Add Download dialog. By default they cancel.</summary>
    public Func<AddDownloadViewModel, Task>? OnAddDownload { get; set; }

    public Func<SettingsViewModel, bool>? OnSettings { get; set; }

    public bool ConfirmAnswer { get; set; } = true;

    /// <summary>What the user does in the Custom speed limit dialog. By default they cancel.</summary>
    public Func<CustomSpeedLimitViewModel, bool>? OnCustomSpeedLimit { get; set; }

    public string? FolderAnswer { get; set; }

    public List<string> Confirmations { get; } = [];

    public List<string> OpenedFiles { get; } = [];

    public List<string> OpenedFolders { get; } = [];

    public Task ShowAddDownloadAsync(AddDownloadViewModel viewModel) =>
        OnAddDownload?.Invoke(viewModel) ?? Task.CompletedTask;

    public Task<bool> ShowSettingsAsync(SettingsViewModel viewModel) =>
        Task.FromResult(OnSettings?.Invoke(viewModel) ?? false);

    public Task<bool> ConfirmAsync(string title, string message, string confirmText)
    {
        Confirmations.Add(message);
        return Task.FromResult(ConfirmAnswer);
    }

    public Task<bool> ShowCustomSpeedLimitAsync(CustomSpeedLimitViewModel viewModel) =>
        Task.FromResult(OnCustomSpeedLimit?.Invoke(viewModel) ?? false);

    public Task<string?> PickFolderAsync(string title, string? startFolder) => Task.FromResult(FolderAnswer);

    public Task<string?> GetClipboardTextAsync() => Task.FromResult(Clipboard);

    public Task SetClipboardTextAsync(string text)
    {
        Clipboard = text;
        return Task.CompletedTask;
    }

    public Task<bool> OpenFileAsync(string path)
    {
        OpenedFiles.Add(path);
        return Task.FromResult(true);
    }

    public Task<bool> OpenFolderAsync(string path)
    {
        OpenedFolders.Add(path);
        return Task.FromResult(true);
    }
}

/// <summary>A main window view model over a fake server, with its own settings file and download folder.</summary>
internal sealed class AppHarness : IDisposable
{
    public AppHarness(byte[] content)
    {
        Engine = new EngineHarness(content);
        SettingsPath = Path.Combine(Path.GetDirectoryName(Engine.TempDirectory)!, "settings.json");
        new SettingsStore(SettingsPath).Save(new AppSettings { DownloadFolder = Engine.DownloadDirectory });
    }

    public EngineHarness Engine { get; }

    public FakeFileServer Server => Engine.Server;

    public string SettingsPath { get; }

    public FakeDialogs Dialogs { get; } = new();

    public UiQueue Ui { get; } = new();

    public MainWindowViewModel CreateViewModel(Action<Action>? postToUi = null) =>
        new(Engine.Engine, Engine.OpenHistory(), new SettingsStore(SettingsPath), Dialogs, postToUi ?? Ui.Post);

    public async Task<MainWindowViewModel> LoadViewModelAsync()
    {
        var viewModel = CreateViewModel();
        await viewModel.LoadAsync();
        return viewModel;
    }

    /// <summary>Makes the Add Download dialog add this link with the given options.</summary>
    public void AnswerAddDialog(string path, bool startNow = true) => Dialogs.OnAddDownload = async add =>
    {
        add.Url = EngineHarness.BaseUrl + path;
        add.StartNow = startNow;
        await add.AddCommand.ExecuteAsync(null);
    };

    public void Dispose() => Engine.Dispose();
}
