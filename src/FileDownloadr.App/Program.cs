using Avalonia;

namespace FileDownloadr.App;

internal static class Program
{
    // Don't use Avalonia, third-party APIs or anything that needs a SynchronizationContext before AppMain is
    // called: things aren't initialised yet.
    [STAThread]
    public static int Main(string[] args)
    {
        // Two copies would run the same downloads at once, so only the first one starts.
        using var instance = new Mutex(initiallyOwned: true, "FileDownloadr.App.SingleInstance", out bool isFirst);
        if (!isFirst)
            return 0;

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the visual designer.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .LogToTrace();
}
