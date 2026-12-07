using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using FileDownloadr.App.ViewModels;

namespace FileDownloadr.App.Views;

public partial class AddDownloadWindow : Window
{
    public AddDownloadWindow()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            UrlBox.Focus();
            UrlBox.SelectAll();
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is AddDownloadViewModel viewModel)
        {
            viewModel.CloseRequested += (_, _) => Close();
            viewModel.PropertyChanged += OnViewModelChanged;
        }
    }

    /// <summary>When a stream's qualities appear, the list of them takes the keyboard focus.</summary>
    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AddDownloadViewModel.IsChoosingQuality) && sender is AddDownloadViewModel { IsChoosingQuality: true })
            Dispatcher.UIThread.Post(() => QualityBox.Focus(), DispatcherPriority.Input); // Once it's visible.
    }
}
