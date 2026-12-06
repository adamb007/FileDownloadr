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

        // The result reports this run's bytes only, not the earlier session's.
        Assert.Equal(missing, result.BytesDownloaded);
        Assert.True(result.Elapsed > TimeSpan.Zero);
        Assert.NotNull(result.AverageBytesPerSecond);
    }

    [Fact]
    public async Task Remove_DeletesThePartialFileAndTheSavedProgress()
    {
        using var h = new EngineHarness(TestData.RandomBytes(Length));
        var paused = await h.RunAndPauseAsync(await h.CreateAsync(), afterBytes: Length / 4);
        Assert.True(File.Exists(paused.TempFilePath));

        await h.CreateEngine().RemoveAsync(paused);

        Assert.False(File.Exists(paused.TempFilePath));
        Assert.Null(await h.OpenStore().LoadAsync(paused.Id));
        Assert.Empty(await h.OpenStore().LoadAllAsync());
        Assert.Empty(h.DownloadedFiles());
    }

    [Fact]
    public async Task Remove_WorksWhenThePartialFileIsAlreadyGone()
    {
        using var h = new EngineHarness(TestData.RandomBytes(Length));
        var paused = await h.RunAndPauseAsync(await h.CreateAsync(), afterBytes: Length / 4);
        File.Delete(paused.TempFilePath);

        await h.CreateEngine().RemoveAsync(paused);

        Assert.Null(await h.OpenStore().LoadAsync(paused.Id));
    }

    [Fact]
    public async Task Remove_WhileStillDownloading_FailsAndLeavesEverythingIntact()
    {
        // Only Windows refuses to delete a file that's open; elsewhere the delete succeeds by design.
        if (!OperatingSystem.IsWindows())
            return;

        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content);
        var state = await h.CreateAsync();
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(5);
        using var cts = new CancellationTokenSource();
        var run = h.Engine.RunAsync(state, cancellationToken: cts.Token);
        await Wait.UntilAsync(() => h.Server.BytesServed > 0);

        var saved = await h.OpenStore().LoadAsync(state.Id);
        await Assert.ThrowsAnyAsync<IOException>(() => h.CreateEngine().RemoveAsync(saved!));

        await cts.CancelAsync();
        Assert.Equal(DownloadStatus.Paused, (await run).Status);
        Assert.True(File.Exists(state.TempFilePath));
        Assert.NotNull(await h.OpenStore().LoadAsync(state.Id));

        h.Server.ReadDelay = TimeSpan.Zero;
        var result = await h.CreateEngine().RunAsync((await h.OpenStore().LoadAsync(state.Id))!);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
    }

    [Theory]
    [InlineData("victim.txt")]
    [InlineData("victim.part")]
    public async Task Remove_NeverDeletesFilesOutsideItsOwnTempFolder(string victimName)
    {
        using var h = new EngineHarness(TestData.RandomBytes(1000));
        var state = await h.CreateAsync();
        Directory.CreateDirectory(h.DownloadDirectory);
        string victim = Path.Combine(h.DownloadDirectory, victimName);
        await File.WriteAllTextAsync(victim, "important");
        state.TempFilePath = victim; // As if the saved progress file had been edited or corrupted.

        await h.Engine.RemoveAsync(state);

        Assert.True(File.Exists(victim));
        Assert.Null(await h.OpenStore().LoadAsync(state.Id));
    }

    [Fact]
    public async Task Resume_RetriesTemporaryServerErrorsWhileRecheckingTheFile()
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content);
        var paused = await h.RunAndPauseAsync(await h.CreateAsync(), afterBytes: Length / 4);
        long servedBeforePause = h.Server.BytesServed;
        long missing = Length - paused.DownloadedBytes;
        long slack = (long)paused.Segments.Count * h.Options.BufferSize * 2;
        int probesBefore = h.Server.Requests.Count(r => r.IsProbe);

        h.Server.FailProbes(2, new Fault.Status(System.Net.HttpStatusCode.ServiceUnavailable));
        var result = await h.CreateEngine().RunAsync(paused);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
        Assert.Equal(probesBefore + 3, h.Server.Requests.Count(r => r.IsProbe));
        Assert.True(h.Server.BytesServed - servedBeforePause <= missing + slack, "Finished bytes were downloaded again.");
    }

    [Fact]
    public async Task Resume_ServerThatNeverAnswersTheRecheck_TimesOutAndRetries()
    {
        var content = TestData.RandomBytes(Length);
        var options = EngineHarness.FastOptions with { StallTimeout = TimeSpan.FromMilliseconds(300) };
        using var h = new EngineHarness(content, options);
        var paused = await h.RunAndPauseAsync(await h.CreateAsync(), afterBytes: Length / 4);

        h.Server.FailProbes(1, new Fault.NoResponse());
        var result = await h.CreateEngine().RunAsync(paused);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
    }

    [Fact]
    public async Task Resume_WhenTheServerStaysDown_FailsButKeepsTheProgressForLater()
    {
        var content = TestData.RandomBytes(Length);
        using var h = new EngineHarness(content, EngineHarness.FastOptions with { MaxRetries = 2 });
        var paused = await h.RunAndPauseAsync(await h.CreateAsync(), afterBytes: Length / 4);
        long downloadedAtPause = paused.DownloadedBytes;

        h.Server.FailProbes(int.MaxValue, new Fault.Status(System.Net.HttpStatusCode.ServiceUnavailable));
        var failed = await h.CreateEngine().RunAsync(paused);

        Assert.Equal(DownloadStatus.Failed, failed.Status);
        Assert.Contains("Giving up after 2 retries", failed.Error);
        var saved = await h.OpenStore().LoadAsync(paused.Id);
        Assert.Equal(DownloadStatus.Failed, saved!.Status);
        Assert.Equal(downloadedAtPause, saved.DownloadedBytes);
        Assert.True(File.Exists(saved.TempFilePath));

        // Once the server is back, the download continues from where it was paused.
        h.Server.Faults = null;
        long servedBeforeRetry = h.Server.BytesServed;
        var result = await h.CreateEngine().RunAsync(saved);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
        Assert.True(h.Server.BytesServed - servedBeforeRetry < Length);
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
