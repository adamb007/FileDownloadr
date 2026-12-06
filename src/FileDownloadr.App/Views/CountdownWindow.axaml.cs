using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FileDownloadr.App.ViewModels;

namespace FileDownloadr.App.Views;

/// <summary>
/// Counts down before sleeping or shutting down. Cancel is the default button; when the time runs out the window
/// closes and the action goes ahead.
/// </summary>
public partial class CountdownWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public CountdownWindow()
    {
        InitializeComponent();
        _timer.Tick += OnTick;
        Opened += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    /// <summary>True if the time ran out or the user chose to go ahead; false if they cancelled or closed it.</summary>
    public bool GoAhead { get; private set; }

    private void OnTick(object? sender, EventArgs e)
    {
        if (DataContext is CountdownViewModel countdown && countdown.Tick())
            Finish(goAhead: true);
    }

    private void OnGoAhead(object? sender, RoutedEventArgs e) => Finish(goAhead: true);

    private void OnCancel(object? sender, RoutedEventArgs e) => Finish(goAhead: false);

    private void Finish(bool goAhead)
    {
        _timer.Stop();
        GoAhead = goAhead;
        Close();
    }
}
