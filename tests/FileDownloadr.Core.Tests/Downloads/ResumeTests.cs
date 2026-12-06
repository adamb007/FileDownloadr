using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Downloads;

public class ResumeTests
{
    private const int Length = 1024 * 1024;

    [Fact]
    public async Task PauseThenResumeWithAFreshEngine_DoesNotDownloadFinishedBytesAgain()
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content);
        var state = await h.CreateAsync(connections: 4);

        var paused = await h.RunAndPauseAsync(state, afterBytes: Length / 4);
        long servedBeforePause = h.Server.BytesServed;
        long missing = Length - paused.DownloadedBytes;
        long slack = (long)paused.Segments.Count * h.Options.BufferSize * 2;

        Assert.InRange(paused.DownloadedBytes, 1, Length - 1);
        Assert.True(File.Exists(paused.TempFilePath));
        Assert.Equal(Length, new FileInfo(paused.TempFilePath).Length);
        Assert.Empty(h.DownloadedFiles());

        // A new engine and store, as after restarting the app.
        var result = await h.CreateEngine().RunAsync(paused);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));

        // The resumed run mutates the state it was given, so compare with the values captured at the pause.
        long servedAfterResume = h.Server.BytesServed - servedBeforePause;
        Assert.True(
            servedAfterResume <= missing + slack,
            $"Resume downloaded {servedAfterResume:N0} bytes but only {missing:N0} were missing.");
    }

    [Fact]
    public async Task SavedProgressNeverClaimsBytesThatAreNotInTheFile()
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content);
        var state = await h.CreateAsync(connections: 4);

        var paused = await h.RunAndPauseAsync(state, afterBytes: Length / 3);

        var partial = await File.ReadAllBytesAsync(paused.TempFilePath);
        foreach (var segment in paused.Segments.Where(s => s.Downloaded > 0))
        {
            var expected = content.AsSpan((int)segment.Start, (int)segment.Downloaded);
            var actual = partial.AsSpan((int)segment.Start, (int)segment.Downloaded);
            Assert.True(expected.SequenceEqual(actual), $"Segment at {segment.Start} doesn't match the server's bytes.");
        }
    }

    [Fact]
    public async Task PauseAndResumeSeveralTimes_StillProducesTheExactFile()
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content);
        var state = await h.CreateAsync(connections: 6);

        state = await h.RunAndPauseAsync(state, afterBytes: Length / 5);
        state = await h.RunAndPauseAsync(state, afterBytes: 2 * Length / 5);
        state = await h.RunAndPauseAsync(state, afterBytes: 3 * Length / 5);
        var result = await h.CreateEngine().RunAsync(state);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
    }

    [Fact]
    public async Task FileChangedOnServerBetweenSessions_RestartsAndGetsTheNewContent()
    {
        var original = TestData.RandomBytes(Length, seed: 1);
        var updated = TestData.RandomBytes(Length + 12_345, seed: 2);
        using var h = new EngineHarness(original);
        var paused = await h.RunAndPauseAsync(await h.CreateAsync(), afterBytes: Length / 4);

        h.Server.Replace(updated, "\"v2\"");
        var result = await h.CreateEngine().RunAsync(paused);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(updated, await File.ReadAllBytesAsync(result.FinalPath!));
        Assert.Single(h.DownloadedFiles());
    }

    [Fact]
    public async Task FileChangedWithTheSameSizeAndNoETag_IsDetectedFromLastModified()
    {
        var original = TestData.RandomBytes(Length, seed: 1);
        var updated = TestData.RandomBytes(Length, seed: 2);
        using var h = new EngineHarness(original);
        h.Server.Replace(original, etag: null);
        var paused = await h.RunAndPauseAsync(await h.CreateAsync(), afterBytes: Length / 4);
        Assert.Null(paused.ETag);

        h.Server.Replace(updated, etag: null, FakeFileServer.DefaultLastModified.AddHours(1));
        var result = await h.CreateEngine().RunAsync(paused);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(updated, await File.ReadAllBytesAsync(result.FinalPath!));
    }

    [Fact]
    public async Task FileChangedDuringADownload_IfRangeMismatchRestartsOnce()
    {
        var original = TestData.RandomBytes(Length, seed: 1);
        var updated = TestData.RandomBytes(Length, seed: 2); // Same size, so only the ETag differs.
        using var h = new EngineHarness(original);
        var state = await h.CreateAsync(connections: 4);
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(5);

        var run = h.Engine.RunAsync(state);
        await Wait.UntilAsync(() => h.Server.BytesServed >= Length / 4);
        h.Server.Replace(updated, "\"v2\""); // Open connections drop; retries send If-Range: "v1".
        h.Server.ReadDelay = TimeSpan.Zero;
        var result = await run;

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(updated, await File.ReadAllBytesAsync(result.FinalPath!));
        Assert.Equal("\"v2\"", state.ETag);
    }

    [Fact]
    public async Task ServerStoppedSupportingRangesBetweenSessions_RestartsWithOneConnection()
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content);
        var paused = await h.RunAndPauseAsync(await h.CreateAsync(), afterBytes: Length / 4);

        h.Server.SupportsRanges = false;
        var result = await h.CreateEngine().RunAsync(paused);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
        Assert.False(paused.SupportsRanges);
    }

    [Fact]
    public async Task TemporaryFileDeletedBetweenSessions_DownloadsEverythingAgain()
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content);
        var paused = await h.RunAndPauseAsync(await h.CreateAsync(), afterBytes: Length / 4);
        long servedBeforePause = h.Server.BytesServed;

        File.Delete(paused.TempFilePath);
        var result = await h.CreateEngine().RunAsync(paused);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
        Assert.True(h.Server.BytesServed - servedBeforePause >= Length);
    }

    [Fact]
    public async Task PausingASingleConnectionDownload_StartsAgainFromZeroOnResume()
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content);
        h.Server.SupportsRanges = false;
        var paused = await h.RunAndPauseAsync(await h.CreateAsync(), afterBytes: Length / 4);

        var result = await h.CreateEngine().RunAsync(paused);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
    }
}
