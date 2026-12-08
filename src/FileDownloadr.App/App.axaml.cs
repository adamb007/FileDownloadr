using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using FileDownloadr.App.Platform;
using FileDownloadr.App.Services;
using FileDownloadr.App.ViewModels;
using FileDownloadr.App.Views;
using FileDownloadr.Core.Browser;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Http;
using FileDownloadr.Core.Storage;

namespace FileDownloadr.App;

public partial class App : Application
{
    /// <summary>Names the single-instance lock and the pipe a second copy uses to reach the first.</summary>
    public const string InstanceName = "App";

    // Exiting waits this long at most for downloads to stop and save their progress.
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(10);

    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private MainWindow? _window;
    private MainWindowViewModel? _viewModel;
    private WindowDialogs? _dialogs;
    private TrayIcon? _tray;
    private Task _started = Task.CompletedTask;
    private bool _exiting;

    /// <summary>Set by <see cref="Program"/> when this is the copy that runs; null in tests and the designer.</summary>
    internal static SingleInstance? Instance { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            Start(desktop);

        base.OnFrameworkInitializationCompleted();
    }

    private void Start(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var arguments = AppArguments.Parse(desktop.Args ?? []);
        _desktop = desktop;
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown; // Hiding the window to the tray doesn't end the app.

        string iconPath = Path.Combine(AppFolders.Root, "app-icon.png");
        TrySaveIcon(iconPath);
        var icon = new WindowIcon(AppIcon.Render(64));

        var http = DownloadHttpClient.Create();
        var database = AppFolders.OpenDatabase();
        var engine = new DownloadEngine(http, database.States, AppFolders.Temp);
        var window = new MainWindow { Icon = icon };
        var dialogs = new WindowDialogs(window);
        void PostToUi(Action action) => Dispatcher.UIThread.Post(action);
        var platform = PlatformServices.ForThisComputer(PostToUi, iconPath);
        _ = Task.Run(BrowserHosts.RegisterInstalledHost);
        var viewModel = new MainWindowViewModel(engine, database.History, SettingsStore.Default, dialogs, platform, PostToUi);

        window.DataContext = viewModel;
        window.KeepRunningWhenClosed = () => viewModel.Settings.CloseToTray;
        window.HiddenToTray += (_, _) => viewModel.OnHiddenToTray();
        window.ExitRequested += (_, _) => _ = ExitAsync();
        desktop.Exit += (_, _) => http.Dispose();
        (_window, _viewModel, _dialogs) = (window, viewModel, dialogs);

        _tray = CreateTray(viewModel, icon);
        TrayIcon.SetIcons(this, [_tray]);

        // Starting with Windows, the window stays in the notification area until it's wanted.
        if (!arguments.StartInTray)
            window.Show();

        Dispatcher.UIThread.Post(() => _started = StartAsync(viewModel, arguments.Link));
        Instance?.Listen(args => Dispatcher.UIThread.Post(() => _ = OnSecondCopyAsync(args)));

        // Downloads from the browser extension, passed on by the browser host; only the copy that runs takes them.
        if (Instance is not null)
        {
            var browser = BrowserLinkServer.Start(BrowserLinkServer.AppPipe,
                (message, _) => Dispatcher.UIThread.InvokeAsync(() => FromBrowserAsync(message)));
            desktop.Exit += (_, _) => browser.Dispose();
        }
    }

    private async Task<BrowserReply> FromBrowserAsync(byte[] message)
    {
        await _started;
        return _exiting
            ? BrowserReply.Result(BrowserMessages.Peek(message).Id, BrowserReplyStatus.Failed, "FileDownloadr is closing.")
            : _viewModel!.TakeFromBrowser(message);
    }

    private async Task StartAsync(MainWindowViewModel viewModel, string? link)
    {
        await viewModel.LoadAsync();
        if (link is not null)
        {
            _dialogs!.ShowMainWindow();
            await viewModel.AddLinkAsync(link);
        }
    }

    /// <summary>Someone started the app again: bring the window forward, and offer to download any link it was given.</summary>
    private async Task OnSecondCopyAsync(string[] args)
    {
        if (_exiting)
            return;

        _dialogs!.ShowMainWindow();
        await _started;
        if (AppArguments.Parse(args).Link is { } link)
            await _viewModel!.AddLinkAsync(link);
    }

    private TrayIcon CreateTray(MainWindowViewModel viewModel, WindowIcon icon)
    {
        var whenDone = new NativeMenu();
        foreach (var choice in viewModel.WhenDoneChoices)
        {
            var item = new NativeMenuItem(choice.Label) { Command = choice.Command, ToggleType = MenuItemToggleType.Radio };
            item.Bind(NativeMenuItem.IsCheckedProperty, new Avalonia.Data.Binding(nameof(MenuChoice.IsSelected)) { Source = choice });
            whenDone.Add(item);
        }

        var menu = new NativeMenu
        {
            new NativeMenuItem("Open FileDownloadr") { Command = new RelayCommand(() => _dialogs!.ShowMainWindow()) },
            new NativeMenuItem("Add download…") { Command = new AsyncRelayCommand(AddFromTrayAsync) },
            new NativeMenuItemSeparator(),
            new NativeMenuItem("Pause all") { Command = viewModel.PauseAllCommand },
            new NativeMenuItem("Resume all") { Command = viewModel.ResumeAllCommand },
        };
        if (viewModel.CanActWhenDone)
            menu.Add(new NativeMenuItem("When downloads finish") { Menu = whenDone });
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(new NativeMenuItem("Exit") { Command = new AsyncRelayCommand(ExitAsync) });

        var tray = new TrayIcon { Icon = icon, ToolTipText = viewModel.TrayToolTip, Menu = menu };
        tray.Clicked += (_, _) => _dialogs!.ShowMainWindow();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainWindowViewModel.TrayToolTip))
                tray.ToolTipText = viewModel.TrayToolTip;
        };
        return tray;
    }

    private async Task AddFromTrayAsync()
    {
        _dialogs!.ShowMainWindow();
        if (_viewModel!.AddCommand.CanExecute(null))
            await _viewModel.AddCommand.ExecuteAsync(null);
    }

    /// <summary>Pauses and saves every download (they carry on next time), then ends the app.</summary>
    private async Task ExitAsync()
    {
        if (_exiting || _window is null || _viewModel is null)
            return;
        _exiting = true;

        _window.IsEnabled = false;
        _window.Title = "FileDownloadr – saving downloads…";
        try
        {
            await _viewModel.ShutdownAsync().WaitAsync(ShutdownTimeout);
        }
        catch (TimeoutException)
        {
            // Exit anyway: progress saved every couple of seconds is still there.
        }

        if (_tray is not null)
            _tray.IsVisible = false;
        _window.CloseForExit();
        _desktop?.Shutdown();
    }

    private static void TrySaveIcon(string path)
    {
        try
        {
            AppIcon.SavePng(path, 256);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            // Notifications just go without the icon.
        }
    }
}
