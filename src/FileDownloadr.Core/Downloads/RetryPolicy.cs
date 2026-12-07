namespace FileDownloadr.Core.Downloads;

/// <summary>When to retry a request and how long to wait first, shared by file and stream downloads.</summary>
internal static class RetryPolicy
{
    /// <summary>True when trying again may work: dropped connections, stalls and temporary server errors.</summary>
    public static bool IsTransient(Exception ex, CancellationToken ct) => ex switch
    {
        _ when ct.IsCancellationRequested => false,
        OperationCanceledException => true, // Stall timeout.
        DownloadException download => download.IsTransient,
        HttpRequestException or IOException => true,
        _ => false,
    };

    /// <summary>The server's Retry-After (up to two minutes), or exponential backoff with jitter.</summary>
    public static TimeSpan Delay(DownloadEngineOptions options, int failures, Exception ex)
    {
        if (ex is DownloadException { RetryAfter: TimeSpan retryAfter } && retryAfter > TimeSpan.Zero)
            return retryAfter < TimeSpan.FromMinutes(2) ? retryAfter : TimeSpan.FromMinutes(2);

        double exponential = options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, failures - 1);
        double capped = Math.Min(exponential, options.MaxRetryDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(capped * (0.8 + Random.Shared.NextDouble() * 0.4));
    }

    public static DownloadException GiveUp(DownloadEngineOptions options, Exception ex) =>
        new($"Giving up after {options.MaxRetries} retries. Last error: {ex.Message}", ex);
}
