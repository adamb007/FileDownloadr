using Avalonia.Controls;
using Avalonia.Interactivity;

namespace FileDownloadr.App.Views;

/// <summary>Asks for a speed limit that isn't one of the presets.</summary>
public partial class CustomSpeedLimitWindow : Window
{
    public CustomSpeedLimitWindow()
    {
        InitializeComponent();
        Opened += (_, _) => AmountBox.Focus();
    }

    private void OnOk(object? sender, RoutedEventArgs e) => Close(true);

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
