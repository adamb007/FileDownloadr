using Avalonia.Controls;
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
            viewModel.CloseRequested += (_, _) => Close();
    }
}
