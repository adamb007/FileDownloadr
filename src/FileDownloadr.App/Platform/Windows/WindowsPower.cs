#if WINDOWS
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FileDownloadr.App.Platform.Windows;

/// <summary>Puts the computer to sleep or shuts it down. Not covered by tests, for obvious reasons.</summary>
internal sealed class WindowsPower : IPowerActions
{
    public bool CanSleep => true;

    public bool CanShutDown => true;

    public void Sleep()
    {
        if (!SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false))
            throw new Win32Exception();
    }

    /// <summary>An ordinary shutdown: apps are asked to close, as when the user picks Shut down.</summary>
    public void ShutDown()
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/s /t 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(start);
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.U1)] bool hibernate,
        [MarshalAs(UnmanagedType.U1)] bool forceCritical,
        [MarshalAs(UnmanagedType.U1)] bool disableWakeEvent);
}
#endif
