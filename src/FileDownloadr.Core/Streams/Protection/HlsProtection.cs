using FileDownloadr.Core.Streams.Hls;

namespace FileDownloadr.Core.Streams.Protection;

/// <summary>The HLS rules: keys (<c>#EXT-X-KEY</c>, <c>#EXT-X-SESSION-KEY</c>) and DRM-only tags.</summary>
internal static class HlsProtection
{
    private const string Identity = "identity";

    public static ProtectionCheck Check(string playlist)
    {
        string text = playlist.TrimStart('﻿', ' ', '\t', '\r', '\n');
        if (!text.StartsWith("#EXTM3U", StringComparison.Ordinal))
            return ProtectionCheck.Uncertain("This isn't an HLS playlist.");

        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (!line.StartsWith('#'))
                continue;

            // Tags are matched whatever their case, so a lenient player can't be shown a key this check missed.
            int colon = line.IndexOf(':');
            string tag = (colon < 0 ? line : line[..colon]).TrimEnd().ToUpperInvariant();
            string attributes = colon < 0 ? "" : line[(colon + 1)..];
            var result = tag switch
            {
                "#EXT-X-KEY" => CheckKey("#EXT-X-KEY", attributes, isSessionKey: false),
                "#EXT-X-SESSION-KEY" => CheckKey("#EXT-X-SESSION-KEY", attributes, isSessionKey: true),
                "#EXT-X-FAXS-CM" => ProtectionCheck.Protected("The playlist uses Adobe Access DRM (#EXT-X-FAXS-CM)."),
                _ => ProtectionCheck.Clear,
            };
            if (!result.IsAllowed)
                return result with { Reason = $"Line {i + 1}: {result.Reason}" };
        }

        return ProtectionCheck.Clear;
    }

    private static ProtectionCheck CheckKey(string tag, string attributeText, bool isSessionKey)
    {
        if (!HlsAttributes.TryParse(attributeText, out var attributes))
            return ProtectionCheck.Uncertain($"{tag} couldn't be read.");

        // Any key format but identity is a DRM system (FairPlay, Widevine, PlayReady...), whatever the method.
        if (attributes.TryGetValue("KEYFORMAT", out string? keyFormat) && keyFormat != Identity)
            return ProtectionCheck.Protected($"{tag} uses KEYFORMAT \"{keyFormat}\"{DrmSystems.Describe(keyFormat)}.");

        if (!attributes.TryGetValue("METHOD", out string? method))
            return ProtectionCheck.Uncertain($"{tag} has no METHOD.");

        switch (method)
        {
            case "NONE" when !isSessionKey:
                return ProtectionCheck.Clear;
            case "AES-128":
                if (!attributes.TryGetValue("URI", out string? uri) || uri.Length == 0)
                    return ProtectionCheck.Uncertain($"{tag} has METHOD=AES-128 but no key URI.");
                return CheckKeyUri(tag, uri);
            case "SAMPLE-AES" or "SAMPLE-AES-CTR" or "SAMPLE-AES-CENC" or "ISO-23001-7":
                return ProtectionCheck.Protected($"{tag} uses METHOD={method}{DrmSystems.Describe(attributes.GetValueOrDefault("URI"))}.");
            default:
                return ProtectionCheck.Uncertain($"{tag} uses METHOD \"{method}\", which isn't allowed here.");
        }
    }

    /// <summary>An AES-128 key must come from the web (or be inline); other schemes, such as FairPlay's skd://, are DRM.</summary>
    private static ProtectionCheck CheckKeyUri(string tag, string uri)
    {
        int colon = uri.IndexOf(':');
        bool hasScheme = colon > 0 && char.IsAsciiLetter(uri[0])
            && uri.AsSpan(0, colon).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+.-") < 0;
        if (!hasScheme)
            return ProtectionCheck.Clear; // Relative to the playlist.

        string scheme = uri[..colon].ToLowerInvariant();
        if (scheme is "http" or "https" or "data")
            return ProtectionCheck.Clear;
        return scheme == "skd"
            ? ProtectionCheck.Protected($"{tag} gets its key from \"{uri}\" (FairPlay).")
            : ProtectionCheck.Uncertain($"{tag} gets its key from an unexpected place (\"{scheme}:\").");
    }
}
