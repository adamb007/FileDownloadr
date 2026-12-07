using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Headless;
using FileDownloadr.App.Platform;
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

    /// <summary>The answer given to questions with several answers: its text, or null to cancel.</summary>
    public string? ChooseAnswer { get; set; }

    public List<(string Message, IReadOnlyList<string> Answers)> Questions { get; } = [];

    /// <summary>Set by tests on a real UI thread: says whether a question was asked on it.</summary>
    public Func<bool>? IsOnUiThread { get; set; }

    public int AskedOffTheUiThread { get; private set; }

    public Task<int> ChooseAsync(string title, string message, IReadOnlyList<string> answers)
    {
        if (IsOnUiThread?.Invoke() == false)
            AskedOffTheUiThread++;
        Questions.Add((message, answers));
        return Task.FromResult(ChooseAnswer is null ? -1 : answers.ToList().IndexOf(ChooseAnswer));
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

    /// <summary>Whether the main window is showing and active; notifications are only for when it isn't.</summary>
    public bool IsAppInFront { get; set; }

    public int MainWindowShown { get; private set; }

    public void ShowMainWindow() => MainWindowShown++;

    /// <summary>What the user does when the countdown shows. By default they let it run out.</summary>
    public Func<CountdownViewModel, bool> OnCountdown { get; set; } = _ => true;

    public List<CountdownViewModel> Countdowns { get; } = [];

    public Task<bool> ShowCountdownAsync(CountdownViewModel viewModel)
    {
        Countdowns.Add(viewModel);
        return Task.FromResult(OnCountdown(viewModel));
    }
}

/// <summary>A main window view model over a fake server, with its own settings file and download folder.</summary>
internal sealed class AppHarness : IDisposable
{
    public AppHarness(byte[] content)
    {
        Engine = new EngineHarness(content);
        SettingsPath = Path.Combine(Path.GetDirectoryName(Engine.TempDirectory)!, "settings.json");
        // Files are saved straight into the download folder unless a test sorts them into subfolders.
        new SettingsStore(SettingsPath).Save(new AppSettings { DownloadFolder = Engine.DownloadDirectory, SortIntoFolders = false });
    }

    public EngineHarness Engine { get; }

    public FakeFileServer Server => Engine.Server;

    public string SettingsPath { get; }

    public FakeDialogs Dialogs { get; } = new();

    public UiQueue Ui { get; } = new();

    public FakePlatform Platform { get; } = new();

    public MainWindowViewModel CreateViewModel(Action<Action>? postToUi = null) =>
        new(Engine.Engine, Engine.OpenHistory(), new SettingsStore(SettingsPath), Dialogs, Platform.Services, postToUi ?? Ui.Post);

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

/// <summary>Records notifications, starting with the system, and sleep or shut down, instead of doing them.</summary>
internal sealed class FakePlatform : INotifications, IStartWithSystem, IPowerActions
{
    public FakePlatform() => Services = new PlatformServices(this, this, this);

    public PlatformServices Services { get; }

    public List<AppNotification> Notifications { get; } = [];

    public bool IsSupported { get; set; } = true;

    public bool IsEnabled { get; set; }

    /// <summary>Thrown by <see cref="SetEnabled"/>, as when the setting can't be written.</summary>
    public Exception? SetEnabledFails { get; set; }

    public bool CanSleep { get; set; } = true;

    public bool CanShutDown { get; set; } = true;

    public List<string> PowerActions { get; } = [];

    public void Show(AppNotification notification) => Notifications.Add(notification);

    public void SetEnabled(bool enabled)
    {
        if (SetEnabledFails is { } failure)
            throw failure;
        IsEnabled = enabled;
    }

    public void Sleep() => PowerActions.Add("sleep");

    public void ShutDown() => PowerActions.Add("shut down");
}
