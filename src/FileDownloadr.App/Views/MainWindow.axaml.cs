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
        CurrentList.SelectionChanged += (_, _) => ReportSelection(MainWindowViewModel.CurrentTab, CurrentList);
        CompletedList.SelectionChanged += (_, _) => ReportSelection(MainWindowViewModel.CompletedTab, CompletedList);
        CurrentHeader.ResizeFinished += (_, _) => (DataContext as MainWindowViewModel)?.SaveColumnWidths();
        CompletedHeader.ResizeFinished += (_, _) => (DataContext as MainWindowViewModel)?.SaveColumnWidths();
    }

    private MainWindowViewModel? _viewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
            _viewModel.Reordered -= OnReordered;
        _viewModel = DataContext as MainWindowViewModel;
        if (_viewModel is not null)
            _viewModel.Reordered += OnReordered;
    }

    /// <summary>Tells the view model every selected row, since only the first one is bound.</summary>
    private void ReportSelection(int tab, ListBox list)
    {
        if (DataContext is MainWindowViewModel viewModel)
            viewModel.SetSelection(tab, [.. (list.SelectedItems ?? Array.Empty<object>()).OfType<DownloadViewModel>()]);
    }

    /// <summary>Rows were moved to keep a list sorted, and the list forgot those that were selected: select them again.</summary>
    private void OnReordered(object? sender, int tab)
    {
        var list = tab == MainWindowViewModel.CompletedTab ? CompletedList : CurrentList;
        var rows = _viewModel!.SelectionFor(tab);
        var first = tab == MainWindowViewModel.CompletedTab ? _viewModel.SelectedCompleted : _viewModel.SelectedCurrent;
        var selection = list.Selection;
        selection.BeginBatchUpdate();
        try
        {
            selection.Clear();
            if (first is not null)
                selection.Select(list.Items.IndexOf(first)); // First, so it stays the one bound to the view model.
            foreach (var row in rows.Where(r => r != first))
                selection.Select(list.Items.IndexOf(row));
        }
        finally
        {
            selection.EndBatchUpdate();
        }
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
