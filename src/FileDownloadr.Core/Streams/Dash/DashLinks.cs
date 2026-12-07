namespace FileDownloadr.Core.Streams.Dash;

/// <summary>Recognises links to DASH streams, so they are downloaded as streams rather than saved as manifest files.</summary>
public static class DashLinks
{
    /// <summary>The link's path ends in <c>.mpd</c>, the DASH manifest extension (a query string doesn't matter).</summary>
    public static bool IsManifestLink(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return url.IsAbsoluteUri && url.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The server's content type (media type only) is a DASH manifest's.</summary>
    public static bool IsManifestType(string? contentType) =>
        contentType is not null && string.Equals(contentType.Trim(), "application/dash+xml", StringComparison.OrdinalIgnoreCase);
}
