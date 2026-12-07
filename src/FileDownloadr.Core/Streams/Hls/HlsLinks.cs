namespace FileDownloadr.Core.Streams.Hls;

/// <summary>Recognises links to HLS streams, so they are downloaded as streams rather than saved as playlist files.</summary>
public static class HlsLinks
{
    // audio/mpegurl and audio/x-mpegurl are left out: they are also used for plain M3U lists (such as radio stations),
    // which are files to save. A link ending in .m3u8 is a stream whatever the server calls it.
    private static readonly string[] PlaylistTypes = ["application/vnd.apple.mpegurl", "application/x-mpegurl", "application/mpegurl"];

    /// <summary>The link's path ends in <c>.m3u8</c>, the HLS playlist extension (a query string doesn't matter).</summary>
    public static bool IsPlaylistLink(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return url.IsAbsoluteUri && url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The server's content type (media type only) is an HLS playlist's.</summary>
    public static bool IsPlaylistType(string? contentType) =>
        contentType is not null && PlaylistTypes.Contains(contentType.Trim(), StringComparer.OrdinalIgnoreCase);
}
