namespace FileDownloadr.App.Platform;

/// <summary>A message shown by the system (a toast on Windows), even when the app's window is hidden.</summary>
public sealed record AppNotification(string Title, string Message)
{
    /// <summary>Runs on the UI thread when the notification itself is clicked.</summary>
    public Action? Clicked { get; init; }

    public IReadOnlyList<NotificationButton> Buttons { get; init; } = [];
}

/// <summary>A button on a notification; <paramref name="Clicked"/> runs on the UI thread.</summary>
public sealed record NotificationButton(string Label, Action Clicked);

public interface INotifications
{
    bool IsSupported { get; }

    /// <summary>Shows a notification. Never throws: if the system won't show it, nothing happens.</summary>
    void Show(AppNotification notification);
}

/// <summary>Starting the app (in the notification area) when the user signs in.</summary>
public interface IStartWithSystem
{
    bool IsSupported { get; }

    bool IsEnabled { get; }

    /// <exception cref="IOException">The setting couldn't be changed (also UnauthorizedAccessException).</exception>
    void SetEnabled(bool enabled);
}

public interface IPowerActions
{
    bool CanSleep { get; }

    bool CanShutDown { get; }

    void Sleep();

    void ShutDown();
}

/// <summary>Everything the app needs from the operating system beyond windows and files.</summary>
public sealed record PlatformServices(INotifications Notifications, IStartWithSystem StartWithSystem, IPowerActions Power)
{
    /// <summary>For systems without implementations yet: the features are hidden.</summary>
    public static PlatformServices Unsupported { get; } = new(new NoNotifications(), new NoStartWithSystem(), new NoPowerActions());

    /// <param name="postToUi">Runs an action on the UI thread; notifications are clicked on other threads.</param>
    /// <param name="iconPath">A PNG of the app's icon, for notifications.</param>
    public static PlatformServices ForThisComputer(Action<Action> postToUi, string? iconPath)
    {
#if WINDOWS
        return new(new Windows.WindowsNotifications(postToUi, iconPath), new Windows.WindowsStartWithSystem(), new Windows.WindowsPower());
#else
        _ = postToUi;
        _ = iconPath;
        return Unsupported;
#endif
    }

    private sealed class NoNotifications : INotifications
    {
        public bool IsSupported => false;

        public void Show(AppNotification notification)
        {
        }
    }

    private sealed class NoStartWithSystem : IStartWithSystem
    {
        public bool IsSupported => false;

        public bool IsEnabled => false;

        public void SetEnabled(bool enabled) => throw new PlatformNotSupportedException();
    }

    private sealed class NoPowerActions : IPowerActions
    {
        public bool CanSleep => false;

        public bool CanShutDown => false;

        public void Sleep() => throw new PlatformNotSupportedException();

        public void ShutDown() => throw new PlatformNotSupportedException();
    }
}
