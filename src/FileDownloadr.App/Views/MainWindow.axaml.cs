using Avalonia.Controls;
using Avalonia.Input;
using FileDownloadr.App.ViewModels;

namespace FileDownloadr.App.Views;

public partial class MainWindow : Window
{
    private bool _closingForExit;

    public MainWindow()
    {
        InitializeComponent();
        CompletedList.DoubleTapped += OnCompletedDoubleTapped;
    }

    /// <summary>Asked when the user closes the window: true to hide it and keep running in the notification area.</summary>
    public Func<bool>? KeepRunningWhenClosed { get; set; }

    /// <summary>The window was hidden and the app carries on in the notification area.</summary>
    public event EventHandler? HiddenToTray;

    /// <summary>
    /// Closing the window should end the app (the user closed it with no notification-area icon to keep, or Windows
    /// is shutting down). The app saves the downloads, then calls <see cref="CloseForExit"/>.
    /// </summary>
    public event EventHandler? ExitRequested;

    /// <summary>Closes the window for good, once the downloads have been saved.</summary>
    public void CloseForExit()
    {
        _closingForExit = true;
        Close();
    }

    private void OnCompletedDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
            viewModel.OpenSelectedCommand.Execute(null);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_closingForExit || e.Cancel || ExitRequested is null)
            return; // ExitRequested is null in tests, which just show the window.

        e.Cancel = true;
        bool closedByUser = e.CloseReason == WindowCloseReason.WindowClosing && !e.IsProgrammatic;
        if (closedByUser && KeepRunningWhenClosed?.Invoke() == true)
        {
            Hide();
            HiddenToTray?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            ExitRequested?.Invoke(this, EventArgs.Empty);
        }
    }
}
