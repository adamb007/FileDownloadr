using FileDownloadr.Core.Storage;

namespace FileDownloadr.App.Platform;

/// <summary>
/// Tells browsers where FileDownloadr's browser host is (native messaging), so the extension can start it.
/// </summary>
public interface IBrowserHosts
{
    /// <summary>Registers the host for every browser the system has a place for, replacing an earlier registration.</summary>
    /// <exception cref="IOException">It couldn't be registered (also UnauthorizedAccessException).</exception>
    void Register(string hostPath);

    /// <exception cref="IOException">It couldn't be removed (also UnauthorizedAccessException).</exception>
    void Unregister();
}

public static class BrowserHosts
{
    /// <summary>The browser host, installed beside the app.</summary>
    public static string InstalledHostPath => Path.Combine(AppContext.BaseDirectory,
        OperatingSystem.IsWindows() ? "FileDownloadr.BrowserHost.exe" : "FileDownloadr.BrowserHost");

    /// <summary>Null on systems without an implementation yet.</summary>
    public static IBrowserHosts? ForThisComputer()
    {
#if WINDOWS
        return new Windows.WindowsBrowserHosts(Path.Combine(AppFolders.Root, "Browser"));
#else
        return null;
#endif
    }

    /// <summary>
    /// Registers the installed host, done each time the app starts so the registration follows the app if it moves.
    /// Never throws: without it, the extension leaves downloads to the browser.
    /// </summary>
    public static void RegisterInstalledHost()
    {
        string hostPath = InstalledHostPath;
        if (ForThisComputer() is not { } hosts || !File.Exists(hostPath))
            return;

        try
        {
            hosts.Register(hostPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
