namespace FileDownloadr.Core.Downloads;

/// <summary>
/// Caps the combined speed of every connection reading through it. Any number of connections and downloads
/// can share one limiter; they take turns in the order they read. The limit can be changed at any time,
/// including while downloads are running, and takes effect straight away.
/// </summary>
public sealed class SpeedLimiter
{
    // Up to this much unused time carries over, so timer granularity (often ~15 ms on Windows) and short
    // pauses don't leave downloads running below the limit. It also allows a burst of this length at the start.
    private static readonly TimeSpan Burst = TimeSpan.FromMilliseconds(100);

    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private long _bytesPerSecond;

    // The time at which everything reserved so far will have been "sent" at the limit (a virtual clock,
    // as in the generic cell rate algorithm).
    private long _sentBy;

    // Cancelled whenever the limit changes, waking connections that are waiting under the old limit.
    private CancellationTokenSource _changed = new();

    public SpeedLimiter(long bytesPerSecond = 0, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytesPerSecond);
        _bytesPerSecond = bytesPerSecond;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The limit in bytes per second; 0 means unlimited.</summary>
    public long BytesPerSecond
    {
        get => Volatile.Read(ref _bytesPerSecond);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            CancellationTokenSource previous;
            lock (_lock)
            {
                if (value == _bytesPerSecond)
                    return;
                _bytesPerSecond = value;
                _sentBy = _time.GetTimestamp(); // Waits worked out under the old limit no longer apply.
                previous = _changed;
                _changed = new CancellationTokenSource();
            }

            // Not disposed: a connection may be about to link to its token. It holds no timer, so that's fine.
            previous.Cancel();
        }
    }

    /// <summary>
    /// How much to read at a time. Smaller reads under a low limit keep the speed smooth instead of
    /// arriving in bursts with long gaps.
    /// </summary>
    internal int ReadSize(int bufferSize)
    {
        long limit = BytesPerSecond;
        return limit == 0 ? bufferSize : (int)Math.Clamp(limit / 16, Math.Min(1024, bufferSize), bufferSize);
    }

    /// <summary>Accounts for bytes just received, waiting as long as the limit requires.</summary>
    internal async ValueTask WaitAsync(int bytes, CancellationToken cancellationToken)
    {
        var (delay, changed) = Reserve(bytes);
        if (delay <= TimeSpan.Zero)
            return;

        using var wake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, changed);
        try
        {
            await Task.Delay(delay, _time, wake.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The limit changed; carry on under the new one.
        }
    }

    /// <summary>Books <paramref name="bytes"/> against the limit and returns how long the caller must wait.</summary>
    internal (TimeSpan Delay, CancellationToken Changed) Reserve(long bytes)
    {
        lock (_lock)
        {
            if (_bytesPerSecond == 0)
                return (TimeSpan.Zero, CancellationToken.None);

            long now = _time.GetTimestamp();
            long frequency = _time.TimestampFrequency;
            long burst = (long)(Burst.TotalSeconds * frequency);
            long start = Math.Max(_sentBy, now - burst);
            _sentBy = start + (long)((double)bytes * frequency / _bytesPerSecond);
            return (_time.GetElapsedTime(now, _sentBy), _changed.Token);
        }
    }
}
