using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using FileDownloadr.Core.Browser;

namespace FileDownloadr.BrowserHost;

/// <summary>
/// The program a browser starts for the FileDownloadr extension (native messaging): messages come in on standard
/// input and replies go out on standard output, so nothing else may be written there. The work is
/// <see cref="BrowserHostRelay"/>. The browser's arguments (the extension's origin or ID, a window handle) are ignored:
/// the browser only starts the host for the extensions its manifest allows.
/// </summary>
internal static class Program
{
    public static async Task<int> Main()
    {
        string version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0] ?? "0";
        var relay = new BrowserHostRelay(BrowserLinkServer.AppPipe, StartApp, version);

        await using var fromBrowser = Console.OpenStandardInput();
        await using var toBrowser = Console.OpenStandardOutput();
        try
        {
            await relay.RunAsync(fromBrowser, toBrowser, CancellationToken.None);
            return 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            // Browsers show what a host writes here in their logs.
            Console.Error.WriteLine($"FileDownloadr browser host: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Starts the app, installed beside the host, in the notification area.</summary>
    private static bool StartApp()
    {
        string path = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "FileDownloadr.exe" : "FileDownloadr");
        if (!File.Exists(path))
            return false;

        try
        {
            // Through the shell on Windows, so the app doesn't inherit the browser's pipes (the browser would then
            // think the host was still running).
            using var app = Process.Start(new ProcessStartInfo(path, "--tray") { UseShellExecute = OperatingSystem.IsWindows() });
            return app is not null;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }
}
