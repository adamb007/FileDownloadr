using System.Text.Json;
using System.Text.Json.Nodes;

namespace FileDownloadr.Core.Browser;

/// <summary>
/// The manifests that tell browsers where the browser host is and which extensions may start it. Chromium browsers
/// and Firefox each take their own (<c>allowed_origins</c> or <c>allowed_extensions</c>); where each browser looks for
/// its manifest depends on the system.
/// </summary>
public static class NativeHostManifest
{
    /// <summary>The name the extension asks for (<c>connectNative</c>).</summary>
    public const string HostName = "filedownloadr";

    /// <summary>
    /// The extension in Chromium browsers: the development build (its fixed ID comes from <c>browser/dev-key.txt</c>).
    /// The Chrome Web Store and Edge Add-ons give theirs when it's first uploaded, and they're added here.
    /// </summary>
    public static IReadOnlyList<string> ChromiumExtensionIds { get; } = ["inocbgmnjnfnedkeefmhhpneeijhlccl"];

    /// <summary>The extension in Firefox: the ID it gives itself (<c>browser_specific_settings.gecko.id</c>).</summary>
    public static IReadOnlyList<string> FirefoxExtensionIds { get; } = ["{b261e3aa-0478-4829-89c6-f0041215979f}"];

    private const string Description = "Hands downloads from the browser to FileDownloadr";

    public static string ForChromium(string hostPath) => Write(hostPath, "allowed_origins",
        ChromiumExtensionIds.Select(id => $"chrome-extension://{id}/"));

    public static string ForFirefox(string hostPath) => Write(hostPath, "allowed_extensions", FirefoxExtensionIds);

    private static string Write(string hostPath, string allowedName, IEnumerable<string> allowed)
    {
        var manifest = new JsonObject
        {
            ["name"] = HostName,
            ["description"] = Description,
            ["path"] = hostPath,
            ["type"] = "stdio",
            [allowedName] = new JsonArray([.. allowed.Select(a => (JsonNode)a)]),
        };
        return manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
