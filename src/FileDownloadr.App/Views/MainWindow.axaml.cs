using Avalonia.Controls;
using Avalonia.Input;
using FileDownloadr.App.ViewModels;

namespace FileDownloadr.App.Views;

public partial class MainWindow : Window
{
    // Closing waits this long at most for downloads to stop and save their progress.
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(10);

    private bool _stopped;

    public MainWindow()
    {
        InitializeComponent();
        CompletedList.DoubleTapped += OnCompletedDoubleTapped;
    }

    private void OnCompletedDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
            viewModel.OpenSelectedCommand.Execute(null);
    }

    /// <summary>Pauses and saves every download before the window actually closes.</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_stopped || e.Cancel || DataContext is not MainWindowViewModel viewModel)
            return;

        e.Cancel = true;
        IsEnabled = false;
        Title = "FileDownloadr – saving downloads…";
        _ = StopThenCloseAsync(viewModel);
    }

    private async Task StopThenCloseAsync(MainWindowViewModel viewModel)
    {
        try
        {
            await viewModel.ShutdownAsync().WaitAsync(ShutdownTimeout);
        }
        catch (TimeoutException)
        {
            // Close anyway: progress saved every couple of seconds is still there.
        }
        finally
        {
            _stopped = true;
            Close();
        }
    }
}
