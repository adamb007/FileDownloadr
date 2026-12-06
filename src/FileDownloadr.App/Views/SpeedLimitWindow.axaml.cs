using Avalonia.Controls;
using Avalonia.Interactivity;
using FileDownloadr.App.ViewModels;

namespace FileDownloadr.App.Views;

/// <summary>Picks a speed limit for one download.</summary>
public partial class SpeedLimitWindow : Window
{
    public SpeedLimitWindow() => InitializeComponent();

    public SpeedLimitWindow(string fileName, SpeedLimitOption current)
        : this()
    {
        MessageText.Text = $"Limit the speed of “{fileName}” to:";
        var options = SpeedLimitOption.Presets.Contains(current) ? SpeedLimitOption.Presets : [.. SpeedLimitOption.Presets, current];
        Options.ItemsSource = options;
        Options.SelectedItem = current;
    }

    private void OnOk(object? sender, RoutedEventArgs e) => Close(Options.SelectedItem as SpeedLimitOption);

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);
}
