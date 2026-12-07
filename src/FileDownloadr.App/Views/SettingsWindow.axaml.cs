using Avalonia.Controls;
using Avalonia.Interactivity;
using FileDownloadr.App.ViewModels;

namespace FileDownloadr.App.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow() => InitializeComponent();

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel settings && !settings.Validate())
            return; // The problem is shown beside the buttons.
        Close(true);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
