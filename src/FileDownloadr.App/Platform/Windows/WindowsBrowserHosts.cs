#if WINDOWS
using FileDownloadr.Core.Browser;
using Microsoft.Win32;

namespace FileDownloadr.App.Platform.Windows;

/// <summary>
/// Registers the browser host for the current user (no admin rights needed): a manifest file each for Chromium
/// browsers and Firefox, and a key per browser whose default value is the manifest's path. Brave, Opera and Vivaldi
/// read Chrome's key; Edge reads its own, then Chromium's and Chrome's.
/// </summary>
/// <param name="manifestFolder">Where the manifests are written.</param>
/// <param name="keyRoot">Under HKEY_CURRENT_USER; tests use a key of their own.</param>
internal sealed class WindowsBrowserHosts(string manifestFolder, string keyRoot = "Software") : IBrowserHosts
{
    private static readonly string[] ChromiumBrowsers = [@"Google\Chrome", @"Microsoft\Edge", "Chromium"];
    private const string Firefox = "Mozilla";

    public string ChromiumManifest => Path.Combine(manifestFolder, NativeHostManifest.HostName + ".chromium.json");

    public string FirefoxManifest => Path.Combine(manifestFolder, NativeHostManifest.HostName + ".firefox.json");

    /// <summary>The key a browser (such as <c>Google\Chrome</c> or <c>Mozilla</c>) reads, under HKEY_CURRENT_USER.</summary>
    public string KeyPath(string browser) => $@"{keyRoot}\{browser}\NativeMessagingHosts\{NativeHostManifest.HostName}";

    public void Register(string hostPath)
    {
        Directory.CreateDirectory(manifestFolder);
        File.WriteAllText(ChromiumManifest, NativeHostManifest.ForChromium(hostPath));
        File.WriteAllText(FirefoxManifest, NativeHostManifest.ForFirefox(hostPath));

        Change(() =>
        {
            foreach (string browser in ChromiumBrowsers)
                SetManifest(browser, ChromiumManifest);
            SetManifest(Firefox, FirefoxManifest);
        });
    }

    public void Unregister()
    {
        Change(() =>
        {
            foreach (string browser in ChromiumBrowsers.Append(Firefox))
                Registry.CurrentUser.DeleteSubKeyTree(KeyPath(browser), throwOnMissingSubKey: false);
        });
        File.Delete(ChromiumManifest);
        File.Delete(FirefoxManifest);
    }

    private void SetManifest(string browser, string manifestPath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath(browser), writable: true);
        key.SetValue("", manifestPath, RegistryValueKind.String);
    }

    private static void Change(Action change)
    {
        try
        {
            change();
        }
        catch (System.Security.SecurityException ex)
        {
            throw new UnauthorizedAccessException(ex.Message, ex);
        }
    }
}
#endif
