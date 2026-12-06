using System.Net;
using System.Net.Http.Headers;
using FileDownloadr.Core.Downloads;

namespace FileDownloadr.Core.Http;

/// <summary>What the server told us about a file before downloading it.</summary>
public sealed record ResourceInfo(
    Uri FinalUrl,
    long? Length,
    bool SupportsRanges,
    string? ETag,
    DateTimeOffset? LastModified,
    string? ContentType,
    string? ContentDispositionFileName);

public static class ResourceProbe
{
    /// <summary>
    /// Requests the first byte of the file. A 206 response with a total length tells us the size and that
    /// ranges work; HEAD requests are avoided because many servers handle them differently from GET.
    /// </summary>
    public static async Task<ResourceInfo> ProbeAsync(
        HttpClient http,
        Uri url,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken cancellationToken = default)
    {
        using var request = HttpRequests.Create(url, headers);
        request.Headers.Range = new RangeHeaderValue(0, 0);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new DownloadException($"Could not connect to the server: {ex.Message}", ex, isTransient: true);
        }

        using (response)
        {
            var content = response.Content.Headers;
            var disposition = content.ContentDisposition;
            ResourceInfo Info(long? length, bool ranges) => new(
                response.RequestMessage?.RequestUri ?? url,
                length,
                ranges,
                response.Headers.ETag?.ToString(),
                content.LastModified,
                content.ContentType?.MediaType,
                disposition?.FileNameStar ?? disposition?.FileName);

            switch (response.StatusCode)
            {
                case HttpStatusCode.PartialContent:
                    return content.ContentRange?.Length is long total ? Info(total, true) : Info(null, false);

                case HttpStatusCode.OK:
                    return Info(content.ContentLength, false);

                case HttpStatusCode.RequestedRangeNotSatisfiable when content.ContentRange?.Length == 0:
                    return Info(0, false); // Empty file.

                default:
                    throw HttpRequests.ToException(response);
            }
        }
    }
}
