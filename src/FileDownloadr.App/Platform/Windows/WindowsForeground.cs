#if WINDOWS
using System.Runtime.InteropServices;

namespace FileDownloadr.App.Platform.Windows;

internal static class WindowsForeground
{
    private const int AnyProcess = -1;

    /// <summary>
    /// Lets the running copy bring its window to the front. Windows only allows that to a process the user has just
    /// interacted with, which is this second copy, so it passes the permission on before handing over.
    /// </summary>
    public static void AllowOtherCopyToComeForward() => AllowSetForegroundWindow(AnyProcess);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
#endif
