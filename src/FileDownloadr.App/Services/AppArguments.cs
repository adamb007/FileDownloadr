using FileDownloadr.App.ViewModels;

namespace FileDownloadr.App.Services;

/// <summary>
/// What the app was started with: <c>--tray</c> to start hidden in the notification area (as it does when it starts
/// with Windows), and optionally a link to download. Anything else is ignored.
/// </summary>
public sealed record AppArguments(bool StartInTray, string? Link)
{
    public const string StartInTrayFlag = "--tray";

    public static AppArguments Parse(IEnumerable<string> args)
    {
        bool startInTray = false;
        string? link = null;
        foreach (string arg in args)
        {
            if (string.Equals(arg, StartInTrayFlag, StringComparison.OrdinalIgnoreCase))
                startInTray = true;
            else
                link ??= AddDownloadViewModel.AsDownloadLink(arg);
        }

        return new AppArguments(startInTray, link);
    }
}
