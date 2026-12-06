using System.Diagnostics;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Downloads;

/// <summary>Speed limits applied to real (fake-server) downloads. Timings use generous margins.</summary>
public class SpeedLimitTests
{
    [Fact]
    public async Task EngineLimit_CapsTheCombinedSpeedOfAllConnections()
    {
        var content = TestData.RandomBytes(300_000);
        using var h = new EngineHarness(content);
        h.Engine.SpeedLimiter.BytesPerSecond = 200_000;
        var state = await h.CreateAsync(connections: 4);

        var clock = Stopwatch.StartNew();
        var result = await h.Engine.RunAsync(state);

        // 300 KB at 200 KB/s, less the 0.1 s burst, takes at least 1.4 s; unlimited it takes milliseconds.
        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.True(clock.Elapsed > TimeSpan.FromSeconds(1.2), $"Took only {clock.Elapsed}.");
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
    }

    [Fact]
    public async Task DownloadLimit_AppliesToThatDownloadOnly()
    {
        var content = TestData.RandomBytes(150_000);
        using var h = new EngineHarness(content);
        var limited = await h.CreateAsync("limited.bin");
        var unlimited = await h.CreateAsync("unlimited.bin");

        var clock = Stopwatch.StartNew();
        var limitedRun = h.Engine.RunAsync(limited, speedLimiter: new SpeedLimiter(100_000));
        var unlimitedResult = await h.Engine.RunAsync(unlimited);
        Assert.False(limitedRun.IsCompleted);
        var limitedResult = await limitedRun;

        Assert.True(clock.Elapsed > TimeSpan.FromSeconds(1.1), $"Took only {clock.Elapsed}.");
        Assert.Equal(content, await File.ReadAllBytesAsync(limitedResult.FinalPath!));
        Assert.Equal(content, await File.ReadAllBytesAsync(unlimitedResult.FinalPath!));
    }

    [Fact]
    public async Task LiftingTheLimit_SpeedsUpARunningDownload()
    {
        var content = TestData.RandomBytes(1_000_000);
        using var h = new EngineHarness(content);
        var limiter = new SpeedLimiter(20_000); // Would take 50 s.
        var state = await h.CreateAsync();

        var run = h.Engine.RunAsync(state, speedLimiter: limiter);
        await Wait.UntilAsync(() => h.Server.BytesServed >= 20_000);
        limiter.BytesPerSecond = 0;
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
    }

    [Fact]
    public async Task WaitingForTheLimit_IsNotMistakenForAStall()
    {
        var content = TestData.RandomBytes(4096);
        // Each 1 KB read waits about 0.5 s for the limit, longer than the stall timeout.
        using var h = new EngineHarness(content, EngineHarness.FastOptions with { StallTimeout = TimeSpan.FromMilliseconds(300) });
        h.Engine.SpeedLimiter.BytesPerSecond = 2000;
        var state = await h.CreateAsync(connections: 1);

        var result = await h.Engine.RunAsync(state);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Single(h.Server.DownloadRequests); // No retries.
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
    }

    [Fact]
    public async Task PausingWhileWaitingForTheLimit_PausesPromptly()
    {
        var content = TestData.RandomBytes(500_000);
        using var h = new EngineHarness(content);
        h.Engine.SpeedLimiter.BytesPerSecond = 1000;
        var state = await h.CreateAsync();
        using var cts = new CancellationTokenSource();

        var run = h.Engine.RunAsync(state, cancellationToken: cts.Token);
        await Wait.UntilAsync(() => h.Server.BytesServed > 0);
        await Task.Delay(200);
        await cts.CancelAsync();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(DownloadStatus.Paused, result.Status);
    }
}
