#if WINDOWS
using FileDownloadr.App.Services;
using Microsoft.Win32;

namespace FileDownloadr.App.Platform.Windows;

/// <summary>
/// Starts the app when the user signs in to Windows, through a value in the current user's <c>Run</c> key (no admin
/// rights needed). The app starts in the notification area.
/// </summary>
/// <param name="keyPath">Under HKEY_CURRENT_USER; tests use a key of their own.</param>
internal sealed class WindowsStartWithSystem(
    string keyPath = @"Software\Microsoft\Windows\CurrentVersion\Run",
    string valueName = "FileDownloadr") : IStartWithSystem
{
    public bool IsSupported => Environment.ProcessPath is not null;

    public bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath);
            return key?.GetValue(valueName) is string;
        }
    }

    /// <summary>What Windows runs at sign-in.</summary>
    public static string Command => $"\"{Environment.ProcessPath}\" {AppArguments.StartInTrayFlag}";

    public void SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true);
            if (enabled)
                key.SetValue(valueName, Command, RegistryValueKind.String);
            else
                key.DeleteValue(valueName, throwOnMissingValue: false);
        }
        catch (System.Security.SecurityException ex)
        {
            throw new UnauthorizedAccessException(ex.Message, ex);
        }
    }
}
#endif
