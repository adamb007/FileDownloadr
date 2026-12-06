using System.Net;

namespace FileDownloadr.Core.Http;

public static class DownloadHttpClient
{
    public const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) FileDownloadr/0.1";

    /// <summary>
    /// Creates an HttpClient suitable for segmented downloads. Create one and share it for the app's lifetime.
    /// </summary>
    public static HttpClient Create(string? userAgent = null)
    {
        var handler = new SocketsHttpHandler
        {
            // Byte ranges refer to the encoded body, so transparent decompression would corrupt segmented downloads.
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 64,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            // Cookies are passed explicitly per download (e.g. from the browser), not shared between downloads.
            UseCookies = false,
        };

        // Large downloads take as long as they take; stalls are detected per read instead.
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent ?? DefaultUserAgent);
        return client;
    }
}
