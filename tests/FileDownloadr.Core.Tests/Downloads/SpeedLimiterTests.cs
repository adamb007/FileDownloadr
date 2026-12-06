using System.Diagnostics;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Downloads;

public class SpeedLimiterTests
{
    private readonly ManualClock _clock = new();

    [Fact]
    public void Unlimited_NeverWaits()
    {
        var limiter = new SpeedLimiter(0, _clock);

        Assert.Equal(TimeSpan.Zero, limiter.Reserve(1_000_000_000).Delay);
        Assert.Equal(TimeSpan.Zero, limiter.Reserve(1_000_000_000).Delay);
    }

    [Fact]
    public void WaitsInProportionToTheBytes_AfterAShortBurst()
    {
        var limiter = new SpeedLimiter(1000, _clock);

        Assert.Equal(TimeSpan.Zero, limiter.Reserve(100).Delay); // The 100 ms burst.
        Assert.Equal(TimeSpan.FromSeconds(1), limiter.Reserve(1000).Delay);
        Assert.Equal(TimeSpan.FromSeconds(1.5), limiter.Reserve(500).Delay);
    }

    [Fact]
    public void ConnectionsSharingALimiter_TakeTurns()
    {
        var limiter = new SpeedLimiter(1000, _clock);

        // Four connections each receive 100 bytes at the same moment.
        var delays = Enumerable.Range(0, 4).Select(_ => limiter.Reserve(100).Delay).ToList();

        Assert.Equal(
            [TimeSpan.Zero, TimeSpan.FromSeconds(0.1), TimeSpan.FromSeconds(0.2), TimeSpan.FromSeconds(0.3)],
            delays);
    }

    [Fact]
    public void IdleTime_DoesNotBuildUpMoreThanTheBurst()
    {
        var limiter = new SpeedLimiter(1000, _clock);
        limiter.Reserve(5000);

        _clock.Advance(TimeSpan.FromSeconds(60));

        Assert.Equal(TimeSpan.FromSeconds(1), limiter.Reserve(1100).Delay);
    }

    [Theory]
    [InlineData(10_000, 64)]
    [InlineData(10_000, 1024)]
    [InlineData(1_000_000, 65_536)]
    public void OverTime_TheAverageSpeedMatchesTheLimit(long limit, int readSize)
    {
        var limiter = new SpeedLimiter(limit, _clock);
        long start = _clock.GetTimestamp();
        long total = limit * 10;

        for (long received = 0; received < total; received += readSize)
        {
            var delay = limiter.Reserve(readSize).Delay;
            // Sleeping a little longer than asked, like real timers, mustn't slow the average down.
            if (delay > TimeSpan.Zero)
                _clock.Advance(delay + TimeSpan.FromMilliseconds(5));
        }

        double seconds = _clock.GetElapsedTime(start).TotalSeconds;
        Assert.InRange(seconds, 9.8, 10.1);
    }

    [Fact]
    public void ChangingTheLimit_AppliesAtOnce_AndWakesWaitingConnections()
    {
        var limiter = new SpeedLimiter(1000, _clock);
        var (delay, changed) = limiter.Reserve(10_100);
        Assert.Equal(TimeSpan.FromSeconds(10), delay);

        limiter.BytesPerSecond = 2000;

        Assert.True(changed.IsCancellationRequested);
        Assert.Equal(TimeSpan.FromSeconds(0.5), limiter.Reserve(1000).Delay);
    }

    [Fact]
    public async Task WaitAsync_ReturnsAsSoonAsTheLimitIsLifted()
    {
        var limiter = new SpeedLimiter(1);
        var wait = limiter.WaitAsync(1_000_000, CancellationToken.None).AsTask();
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);

        var clock = Stopwatch.StartNew();
        limiter.BytesPerSecond = 0;
        await wait.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WaitAsync_StopsWhenCancelled()
    {
        var limiter = new SpeedLimiter(1);
        using var cts = new CancellationTokenSource();
        var wait = limiter.WaitAsync(1_000_000, cts.Token).AsTask();

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(0, 65_536)]          // Unlimited: whole buffers.
    [InlineData(1000, 1024)]         // Never tiny reads.
    [InlineData(160_000, 10_000)]    // About 1/16 s of data per read under a limit.
    [InlineData(100_000_000, 65_536)] // Never more than the buffer.
    public void ReadSize_ShrinksUnderLowLimits(long limit, int expected)
    {
        Assert.Equal(expected, new SpeedLimiter(limit).ReadSize(65_536));
    }

    [Fact]
    public void NegativeLimits_AreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpeedLimiter(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpeedLimiter().BytesPerSecond = -1);
    }
}
