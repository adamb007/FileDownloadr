using System.Net;
using System.Net.Http.Headers;
using FileDownloadr.Core.Downloads;

namespace FileDownloadr.Core.Http;

internal static class HttpRequests
{
    public static HttpRequestMessage Create(Uri url, IReadOnlyDictionary<string, string>? headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (headers is not null)
        {
            foreach (var (name, value) in headers)
                request.Headers.TryAddWithoutValidation(name, value);
        }

        // Ranges must refer to the raw bytes of the file.
        request.Headers.Remove("Accept-Encoding");
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        return request;
    }

    /// <summary>Asks the server to ignore the range (and send 200) if the file changed since we started.</summary>
    public static void AddIfRange(HttpRequestMessage request, string? etag, DateTimeOffset? lastModified)
    {
        if (etag is not null && EntityTagHeaderValue.TryParse(etag, out var tag) && !tag.IsWeak)
            request.Headers.IfRange = new RangeConditionHeaderValue(tag);
        else if (lastModified is DateTimeOffset date)
            request.Headers.IfRange = new RangeConditionHeaderValue(date);
    }

    public static DownloadException ToException(HttpResponseMessage response)
    {
        int code = (int)response.StatusCode;
        TimeSpan? retryAfter = response.Headers.RetryAfter switch
        {
            { Delta: TimeSpan delta } => delta,
            { Date: DateTimeOffset date } => date - DateTimeOffset.UtcNow,
            _ => null,
        };

        string message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                $"Access denied by the server ({code}). The link may have expired or require a login.",
            HttpStatusCode.NotFound => "The file was not found on the server (404).",
            HttpStatusCode.Gone => "The file is no longer available on the server (410).",
            _ => $"The server responded {code} {response.ReasonPhrase}.",
        };

        return new DownloadException(message, isTransient: IsTransientStatus(code))
        {
            StatusCode = code,
            RetryAfter = retryAfter,
        };
    }

    public static bool IsTransientStatus(int code) => code is 408 or 425 or 429 or 500 or 502 or 503 or 504;
}
