using System.Diagnostics;
using System.Net;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Downloads;

public class FaultToleranceTests
{
    private const int Length = 512 * 1024;

    [Fact]
    public async Task RecoversFromDroppedConnections_WithoutDownloadingBytesTwice()
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content);
        h.Server.FailDownloads(6, new Fault.DropAfter(10_000));

        var state = await h.CreateAsync(connections: 4);
        var result = await h.Engine.RunAsync(state);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
        // Each retry continues where the dropped connection stopped.
        Assert.InRange(h.Server.BytesServed, Length, Length + (long)state.Segments.Count * h.Options.BufferSize);
    }

    [Fact]
    public async Task ConnectionsThatKeepDroppingButMakeProgress_NeverGiveUp()
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content, EngineHarness.FastOptions with { MaxRetries = 1 });
        h.Server.FailAllDownloads(new Fault.DropAfter(20_000));

        var result = await h.Engine.RunAsync(await h.CreateAsync(connections: 1));

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
        Assert.True(h.Server.DownloadRequests.Count >= Length / 20_000);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task RecoversFromTransientServerErrors(HttpStatusCode status)
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content);
        h.Server.FailDownloads(5, new Fault.Status(status));

        var result = await h.Engine.RunAsync(await h.CreateAsync(connections: 4));

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
    }

    [Fact]
    public async Task ServerLimitingConnections_DownloadCarriesOnWithFewer()
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content);
        h.Server.MaxOpenDownloads = 2;
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(2); // Keep connections open long enough to overlap.

        var result = await h.Engine.RunAsync(await h.CreateAsync(connections: 8));

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
        Assert.True(h.Server.TooManyRequestsRefusals > 0, "The server never had to refuse a connection.");
        Assert.True(h.Server.PeakOpenDownloads <= 2);
    }

    [Fact]
    public async Task ServerRefusingEveryConnection_LastConnectionStillRetriesThenGivesUp()
    {
        using var h = new EngineHarness(TestData.RandomBytes(Length), EngineHarness.FastOptions with { MaxRetries = 2 });
        h.Server.FailAllDownloads(new Fault.Status(HttpStatusCode.TooManyRequests));

        var result = await h.Engine.RunAsync(await h.CreateAsync(connections: 4));

        Assert.Equal(DownloadStatus.Failed, result.Status);
        Assert.Contains("429", result.Error);
        // Three connections step aside after one refusal each; the last tries 1 + MaxRetries times.
        Assert.Equal(3 + 3, h.Server.DownloadRequests.Count);
    }

    [Fact]
    public async Task ConnectionsThatRunOutOfRetries_StepAsideInsteadOfFailingTheDownload()
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content, EngineHarness.FastOptions with { MaxRetries = 1 });
        // All four first attempts fail, then two retries fail: those two connections are out of retries.
        h.Server.FailDownloads(6, new Fault.Status(HttpStatusCode.ServiceUnavailable));

        var result = await h.Engine.RunAsync(await h.CreateAsync(connections: 4));

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
    }

    [Fact]
    public async Task HonoursRetryAfter()
    {
        var content = TestData.RandomBytes(100_000);
        using var h = new EngineHarness(content);
        h.Server.FailDownloads(1, new Fault.Status(HttpStatusCode.ServiceUnavailable, TimeSpan.FromSeconds(1)));
        var state = await h.CreateAsync(connections: 1);

        var clock = Stopwatch.StartNew();
        var result = await h.Engine.RunAsync(state);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(900), $"Retried after {clock.Elapsed.TotalMilliseconds:N0} ms.");
    }

    [Fact]
    public async Task RecoversFromAStalledConnection()
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content, EngineHarness.FastOptions with { StallTimeout = TimeSpan.FromMilliseconds(300) });
        h.Server.FailDownloads(2, new Fault.Stall());

        var result = await h.Engine.RunAsync(await h.CreateAsync(connections: 2));

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
    }

    [Fact]
    public async Task AddingADownload_WhenTheServerNeverAnswers_FailsWithAClearError()
    {
        var options = EngineHarness.FastOptions with { StallTimeout = TimeSpan.FromMilliseconds(300) };
        using var h = new EngineHarness(TestData.RandomBytes(1000), options);
        h.Server.FailProbes(1, new Fault.NoResponse());

        var ex = await Assert.ThrowsAsync<DownloadException>(() => h.CreateAsync());

        Assert.True(ex.IsTransient);
        Assert.Contains("did not respond", ex.Message);
    }

    [Fact]
    public async Task GivesUpAfterMaxRetries_AndSavesTheFailure()
    {
        using var h = new EngineHarness(TestData.RandomBytes(100_000), EngineHarness.FastOptions with { MaxRetries = 2 });
        h.Server.FailAllDownloads(new Fault.Status(HttpStatusCode.ServiceUnavailable));
        var state = await h.CreateAsync(connections: 1);

        var result = await h.Engine.RunAsync(state);

        Assert.Equal(DownloadStatus.Failed, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Contains("Giving up after 2 retries", result.Error);
        Assert.Contains("503", result.Error);
        Assert.Equal(3, h.Server.DownloadRequests.Count); // The first attempt plus two retries.
        Assert.Empty(h.DownloadedFiles());

        var saved = await h.OpenStore().LoadAsync(state.Id);
        Assert.NotNull(saved);
        Assert.Equal(DownloadStatus.Failed, saved.Status);
        Assert.Equal(result.Error, saved.Error);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "404")]
    [InlineData(HttpStatusCode.Forbidden, "403")]
    [InlineData(HttpStatusCode.Gone, "410")]
    public async Task PermanentErrors_FailWithoutRetrying(HttpStatusCode status, string expectedInMessage)
    {
        using var h = new EngineHarness(TestData.RandomBytes(100_000));
        h.Server.FailAllDownloads(new Fault.Status(status));
        var state = await h.CreateAsync(connections: 1);

        var result = await h.Engine.RunAsync(state);

        Assert.Equal(DownloadStatus.Failed, result.Status);
        Assert.Contains(expectedInMessage, result.Error);
        Assert.Single(h.Server.DownloadRequests);
        Assert.Equal(DownloadStatus.Failed, (await h.OpenStore().LoadAsync(state.Id))!.Status);
    }

    [Fact]
    public async Task OneFatalErrorStopsEveryConnection()
    {
        using var h = new EngineHarness(TestData.RandomBytes(Length));
        h.Server.FailAllDownloads(new Fault.Status(HttpStatusCode.NotFound));

        var result = await h.Engine.RunAsync(await h.CreateAsync(connections: 8));

        Assert.Equal(DownloadStatus.Failed, result.Status);
        Assert.InRange(h.Server.DownloadRequests.Count, 1, 8);
    }

    [Fact]
    public async Task FailedDownload_CanBeRunAgainOnceTheServerRecovers()
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content, EngineHarness.FastOptions with { MaxRetries = 1 });
        h.Server.FailAllDownloads(new Fault.Status(HttpStatusCode.ServiceUnavailable));
        var state = await h.CreateAsync(connections: 4);
        Assert.Equal(DownloadStatus.Failed, (await h.Engine.RunAsync(state)).Status);

        h.Server.Faults = null;
        var saved = await h.OpenStore().LoadAsync(state.Id);
        var result = await h.CreateEngine().RunAsync(saved!);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Null(result.Error);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
    }

    [Fact]
    public async Task SingleConnectionDownload_RestartsFromTheBeginningAfterADrop()
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content);
        h.Server.SupportsRanges = false;
        h.Server.FailDownloads(1, new Fault.DropAfter(100_000));

        var result = await h.Engine.RunAsync(await h.CreateAsync());

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
        Assert.Equal(Length + 100_000, h.Server.BytesServed);
    }

    [Fact]
    public async Task SingleConnectionDownload_GivesUpAfterMaxRetries()
    {
        using var h = new EngineHarness(TestData.RandomBytes(Length), EngineHarness.FastOptions with { MaxRetries = 2 });
        h.Server.SupportsRanges = false;
        h.Server.FailAllDownloads(new Fault.DropAfter(1000));

        var result = await h.Engine.RunAsync(await h.CreateAsync());

        Assert.Equal(DownloadStatus.Failed, result.Status);
        Assert.Contains("Giving up", result.Error);
        Assert.Equal(3, h.Server.DownloadRequests.Count);
    }
}
