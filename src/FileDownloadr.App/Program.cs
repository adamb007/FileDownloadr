using Avalonia;
using FileDownloadr.App.Services;

namespace FileDownloadr.App;

internal static class Program
{
    // Don't use Avalonia, third-party APIs or anything that needs a SynchronizationContext before AppMain is
    // called: things aren't initialised yet.
    [STAThread]
    public static int Main(string[] args)
    {
        // Two copies would run the same downloads at once. A second copy brings the first one's window to the
        // front, passing on any link it was given, and exits.
        using var instance = SingleInstance.Claim(App.InstanceName);
        if (instance is null)
        {
#if WINDOWS
            Platform.Windows.WindowsForeground.AllowOtherCopyToComeForward();
#endif
            SingleInstance.SendAsync(App.InstanceName, args, TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            return 0;
        }

        App.Instance = instance;
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the visual designer.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .LogToTrace();
}
