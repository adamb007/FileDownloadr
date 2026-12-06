using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using FileDownloadr.App.Services;
using FileDownloadr.App.ViewModels;
using FileDownloadr.App.Views;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Http;
using FileDownloadr.Core.Storage;

namespace FileDownloadr.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var http = DownloadHttpClient.Create();
            var database = AppFolders.OpenDatabase();
            var engine = new DownloadEngine(http, database.States, AppFolders.Temp);
            var window = new MainWindow();
            var viewModel = new MainWindowViewModel(
                engine, database.History, SettingsStore.Default, new WindowDialogs(window), action => Dispatcher.UIThread.Post(action));

            window.DataContext = viewModel;
            window.Opened += async (_, _) => await viewModel.LoadAsync();
            desktop.MainWindow = window;
            desktop.Exit += (_, _) => http.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
