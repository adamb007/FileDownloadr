using CommunityToolkit.Mvvm.ComponentModel;

namespace FileDownloadr.App.ViewModels;

/// <summary>A warning that counts down before something drastic happens, such as shutting the computer down.</summary>
public sealed partial class CountdownViewModel : ObservableObject
{
    private readonly Func<string, string> _message;

    /// <param name="message">The message, given the time left (such as "45 seconds").</param>
    public CountdownViewModel(string title, Func<string, string> message, string actionText, int seconds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(seconds, 1);
        Title = title;
        _message = message;
        ActionText = actionText;
        TotalSeconds = seconds;
        SecondsLeft = seconds;
    }

    public string Title { get; }

    /// <summary>The button that goes ahead straight away.</summary>
    public string ActionText { get; }

    public int TotalSeconds { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Message))]
    public partial int SecondsLeft { get; private set; }

    public string Message => _message(SecondsLeft == 1 ? "1 second" : $"{SecondsLeft} seconds");

    /// <summary>Called once a second. Returns true when the time is up.</summary>
    public bool Tick()
    {
        if (SecondsLeft > 0)
            SecondsLeft--;
        return SecondsLeft == 0;
    }
}
