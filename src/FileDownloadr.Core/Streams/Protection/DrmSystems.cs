namespace FileDownloadr.Core.Streams.Protection;

/// <summary>Names for well-known DRM system IDs and key formats, so a refusal can say what was found.</summary>
internal static class DrmSystems
{
    private static readonly (string Marker, string Name)[] Known =
    [
        ("edef8ba9-79d6-4ace-a3c8-27dcd51d21ed", "Widevine"),
        ("com.widevine", "Widevine"),
        ("9a04f079-9840-4286-ab92-e65be0885f95", "PlayReady"),
        ("com.microsoft.playready", "PlayReady"),
        ("94ce86fb-07ff-4f43-adb8-93d2fa968ca2", "FairPlay"),
        ("com.apple.streamingkeydelivery", "FairPlay"),
        ("skd://", "FairPlay"),
        ("e2719d58-a985-b3c9-781a-b030af78d30e", "ClearKey"),
        ("1077efec-c0b2-4d02-ace3-3c1e52e2fb4b", "ClearKey"),
        ("urn:mpeg:dash:mp4protection:2011", "Common Encryption"),
    ];

    /// <summary>" (Widevine)" and the like, or "" when the value isn't recognised.</summary>
    public static string Describe(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        foreach (var (marker, name) in Known)
        {
            if (value.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return $" ({name})";
        }

        return "";
    }
}
