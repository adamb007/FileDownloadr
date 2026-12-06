using System.Diagnostics;
using System.Net;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Queue;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Queue;

public class DownloadManagerTests
{
    [Fact]
    public async Task RunsAtMostMaxConcurrentDownloads_InTheOrderTheyWereAdded()
    {
        var content = TestData.RandomBytes(200_000);
        using var h = new EngineHarness(content);
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(2);
        await using var manager = await DownloadManager.LoadAsync(h.Engine);
        manager.MaxConcurrentDownloads = 2;
        var watcher = new QueueWatcher(manager);

        var ids = new List<Guid>();
        foreach (string name in new[] { "a.bin", "b.bin", "c.bin", "d.bin", "e.bin" })
            ids.Add((await manager.AddAsync(h.Request(name))).Id);
        manager.Start();
        await WaitForAllAsync(manager, DownloadStatus.Completed);

        Assert.Equal(2, watcher.PeakDownloading);
        Assert.Equal(ids, watcher.StartOrder);
        Assert.Equal(ids, watcher.Added);
        foreach (var item in manager.Downloads)
        {
            Assert.Equal(content, await File.ReadAllBytesAsync(item.FinalPath!));
            Assert.Equal(content.Length, item.DownloadedBytes);
            Assert.Equal(content.Length, item.TotalBytes);
        }
    }

    [Fact]
    public async Task NothingStarts_UntilStartIsCalled()
    {
        using var h = new EngineHarness(TestData.RandomBytes(10_000));
        await using var manager = await DownloadManager.LoadAsync(h.Engine);

        var item = await manager.AddAsync(h.Request());
        await Task.Delay(100);

        Assert.Equal(DownloadStatus.Queued, manager.Find(item.Id)!.Status);
        Assert.Empty(h.Server.DownloadRequests);

        manager.Start();
        await WaitForAsync(manager, item.Id, DownloadStatus.Completed);
    }

    [Fact]
    public async Task PausingARunningDownload_FreesItsSlot_AndResumingCarriesOnWhereItLeftOff()
    {
        var content = TestData.RandomBytes(1_000_000);
        using var h = new EngineHarness(content);
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(5);
        await using var manager = await DownloadManager.LoadAsync(h.Engine);
        manager.MaxConcurrentDownloads = 1;
        var a = await manager.AddAsync(h.Request("a.bin"));
        var b = await manager.AddAsync(h.Request("b.bin"));
        manager.Start();

        await Wait.UntilAsync(() => manager.Find(a.Id)!.DownloadedBytes > 100_000);
        await manager.PauseAsync(a.Id);

        Assert.Equal(DownloadStatus.Paused, manager.Find(a.Id)!.Status);
        Assert.Equal(DownloadStatus.Paused, (await h.OpenStore().LoadAsync(a.Id))!.Status);
        await WaitForAsync(manager, b.Id, DownloadStatus.Downloading);

        h.Server.ReadDelay = TimeSpan.Zero;
        await WaitForAsync(manager, b.Id, DownloadStatus.Completed);
        await manager.ResumeAsync(a.Id);
        await WaitForAsync(manager, a.Id, DownloadStatus.Completed);

        Assert.Equal(content, await File.ReadAllBytesAsync(manager.Find(a.Id)!.FinalPath!));
        // A carried on rather than starting again.
        Assert.InRange(h.Server.BytesServed, 2 * content.Length, 2 * content.Length + 50_000);
    }

    [Fact]
    public async Task PausedDownloads_AreSkippedByTheQueue()
    {
        using var h = new EngineHarness(TestData.RandomBytes(50_000));
        await using var manager = await DownloadManager.LoadAsync(h.Engine);
        manager.MaxConcurrentDownloads = 1;
        var a = await manager.AddAsync(h.Request("a.bin"));
        var b = await manager.AddAsync(h.Request("b.bin"));
        var c = await manager.AddAsync(h.Request("c.bin"), start: false);

        await manager.PauseAsync(b.Id);
        manager.Start();
        await WaitForAsync(manager, a.Id, DownloadStatus.Completed);
        await Task.Delay(100);

        Assert.Equal(DownloadStatus.Paused, manager.Find(b.Id)!.Status);
        Assert.Equal(DownloadStatus.Paused, manager.Find(c.Id)!.Status);
        Assert.DoesNotContain(h.Server.DownloadRequests, r => !r.Url.AbsolutePath.EndsWith("a.bin", StringComparison.Ordinal));

        await manager.ResumeAllAsync();
        await WaitForAllAsync(manager, DownloadStatus.Completed);
    }

    [Fact]
    public async Task ResumingWhileStillStopping_StartsAgainOnceStopped()
    {
        var content = TestData.RandomBytes(500_000);
        using var h = new EngineHarness(content);
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(5);
        await using var manager = await DownloadManager.LoadAsync(h.Engine);
        var item = await manager.AddAsync(h.Request());
        manager.Start();
        await Wait.UntilAsync(() => manager.Find(item.Id)!.DownloadedBytes > 50_000);

        var pausing = manager.PauseAsync(item.Id);
        await manager.ResumeAsync(item.Id);
        h.Server.ReadDelay = TimeSpan.Zero;
        await pausing;

        await WaitForAsync(manager, item.Id, DownloadStatus.Completed);
        Assert.Equal(content, await File.ReadAllBytesAsync(manager.Find(item.Id)!.FinalPath!));
    }

    [Fact]
    public async Task RemovingARunningDownload_DeletesItsPartialFileAndProgress_AndStartsTheNext()
    {
        using var h = new EngineHarness(TestData.RandomBytes(1_000_000));
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(5);
        await using var manager = await DownloadManager.LoadAsync(h.Engine);
        manager.MaxConcurrentDownloads = 1;
        var watcher = new QueueWatcher(manager);
        var a = await manager.AddAsync(h.Request("a.bin"));
        var b = await manager.AddAsync(h.Request("b.bin"));
        manager.Start();
        await Wait.UntilAsync(() => manager.Find(a.Id)!.DownloadedBytes > 50_000);

        await manager.RemoveAsync(a.Id);

        Assert.Null(manager.Find(a.Id));
        Assert.Equal([a.Id], watcher.Removed);
        Assert.False(File.Exists(Path.Combine(h.TempDirectory, $"{a.Id:N}.part")));
        Assert.Null(await h.OpenStore().LoadAsync(a.Id));
        h.Server.ReadDelay = TimeSpan.Zero;
        await WaitForAsync(manager, b.Id, DownloadStatus.Completed);
        Assert.Equal(b.Id, Assert.Single(manager.Downloads).Id);
    }

    [Fact]
    public async Task RemovingAFinishedDownload_KeepsTheFile()
    {
        using var h = new EngineHarness(TestData.RandomBytes(10_000));
        await using var manager = await DownloadManager.LoadAsync(h.Engine);
        var item = await manager.AddAsync(h.Request());
        manager.Start();
        await WaitForAsync(manager, item.Id, DownloadStatus.Completed);
        string file = manager.Find(item.Id)!.FinalPath!;

        await manager.RemoveAsync(item.Id);

        Assert.Empty(manager.Downloads);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task FinishedDownloads_StayInTheListAfterARestart_UntilRemoved()
    {
        var content = TestData.RandomBytes(10_000);
        using var h = new EngineHarness(content);
        Guid aId, bId;
        string aFile;
        var before = DateTimeOffset.UtcNow;
        await using (var manager = await DownloadManager.LoadAsync(h.Engine, h.OpenHistory()))
        {
            aId = (await manager.AddAsync(h.Request("a.bin"))).Id;
            bId = (await manager.AddAsync(h.Request("b.bin"))).Id;
            manager.Start();
            await WaitForAllAsync(manager, DownloadStatus.Completed);
            aFile = manager.Find(aId)!.FinalPath!;
            Assert.InRange(manager.Find(aId)!.CompletedAt!.Value, before, DateTimeOffset.UtcNow);
        }

        await using var restarted = await DownloadManager.LoadAsync(h.CreateEngine(), h.OpenHistory());
        restarted.Start();
        var a = restarted.Find(aId)!;
        Assert.Equal(DownloadStatus.Completed, a.Status);
        Assert.Equal(aFile, a.FinalPath);
        Assert.Equal(content.Length, a.TotalBytes);
        Assert.Equal(content.Length, a.DownloadedBytes);
        Assert.Equal(EngineHarness.BaseUrl + "a.bin", a.Url.ToString());
        Assert.NotNull(a.CompletedAt);
        Assert.Equal(DownloadStatus.Completed, restarted.Find(bId)!.Status);
        await Task.Delay(50);
        Assert.Equal(2, h.Server.DownloadRequests.Count); // Nothing was downloaded again.

        await restarted.RemoveAsync(aId);

        Assert.True(File.Exists(aFile));
        await using var again = await DownloadManager.LoadAsync(h.CreateEngine(), h.OpenHistory());
        Assert.Equal(bId, Assert.Single(again.Downloads).Id);
    }

    [Fact]
    public async Task ClearingFinishedDownloads_LeavesTheRestAndKeepsTheFiles()
    {
        using var h = new EngineHarness(TestData.RandomBytes(10_000));
        await using var manager = await DownloadManager.LoadAsync(h.Engine, h.OpenHistory());
        var watcher = new QueueWatcher(manager);
        var a = await manager.AddAsync(h.Request("a.bin"));
        var b = await manager.AddAsync(h.Request("b.bin"));
        var paused = await manager.AddAsync(h.Request("c.bin"), start: false);
        manager.Start();
        await WaitForAsync(manager, a.Id, DownloadStatus.Completed);
        await WaitForAsync(manager, b.Id, DownloadStatus.Completed);
        var files = manager.Downloads.Where(d => d.FinalPath is not null).Select(d => d.FinalPath!).ToList();

        await manager.ClearCompletedAsync();

        Assert.Equal(paused.Id, Assert.Single(manager.Downloads).Id);
        Assert.Equal(new[] { a.Id, b.Id }.Order(), watcher.Removed.Order());
        Assert.All(files, f => Assert.True(File.Exists(f)));
        Assert.Empty(await h.OpenHistory().LoadAsync());
    }

    [Fact]
    public async Task ClosingTheManager_SavesRunningAndWaitingDownloads_AndTheyCarryOnNextTime()
    {
        var content = TestData.RandomBytes(500_000);
        using var h = new EngineHarness(content);
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(5);
        var ids = new List<Guid>();

        await using (var manager = await DownloadManager.LoadAsync(h.Engine))
        {
            manager.MaxConcurrentDownloads = 2;
            foreach (string name in new[] { "a.bin", "b.bin", "c.bin" })
                ids.Add((await manager.AddAsync(h.Request(name))).Id);
            manager.Start();
            await Wait.UntilAsync(() => manager.Downloads.Count(d => d.DownloadedBytes > 50_000) == 2);
        }

        foreach (var id in ids)
            Assert.Equal(DownloadStatus.Queued, (await h.OpenStore().LoadAsync(id))!.Status);

        h.Server.ReadDelay = TimeSpan.Zero;
        await using var restarted = await DownloadManager.LoadAsync(h.CreateEngine());
        Assert.Equal(ids, restarted.Downloads.Select(d => d.Id));
        Assert.All(restarted.Downloads, d => Assert.Equal(DownloadStatus.Queued, d.Status));
        Assert.All(restarted.Downloads, d => Assert.False(d.WasInterrupted));

        restarted.Start();
        await WaitForAllAsync(restarted, DownloadStatus.Completed);

        foreach (var item in restarted.Downloads)
            Assert.Equal(content, await File.ReadAllBytesAsync(item.FinalPath!));
        Assert.InRange(h.Server.BytesServed, 3 * content.Length, 3 * content.Length + 100_000);
    }

    [Fact]
    public async Task DownloadsRunningWhenTheAppCrashed_ArePausedAndMarkedInterrupted()
    {
        var content = TestData.RandomBytes(100_000);
        using var h = new EngineHarness(content);
        var state = await h.CreateAsync();
        state.Status = DownloadStatus.Downloading; // As left behind by a crash.
        await h.OpenStore().SaveAsync(state);

        await using var manager = await DownloadManager.LoadAsync(h.CreateEngine());
        manager.Start();
        await Task.Delay(100);

        var item = Assert.Single(manager.Downloads);
        Assert.Equal(DownloadStatus.Paused, item.Status);
        Assert.True(item.WasInterrupted);
        Assert.Empty(h.Server.DownloadRequests);
        Assert.Equal(DownloadStatus.Paused, (await h.OpenStore().LoadAsync(state.Id))!.Status);

        await manager.ResumeAsync(item.Id);
        await WaitForAsync(manager, item.Id, DownloadStatus.Completed);

        Assert.False(manager.Find(item.Id)!.WasInterrupted);
        Assert.Equal(content, await File.ReadAllBytesAsync(manager.Find(item.Id)!.FinalPath!));
    }

    [Fact]
    public async Task AFailedDownload_FreesItsSlot_AndCanBeRetried()
    {
        var content = TestData.RandomBytes(50_000);
        using var h = new EngineHarness(content);
        h.Server.Faults = r => !r.IsProbe && r.Url.AbsolutePath.EndsWith("a.bin", StringComparison.Ordinal)
            ? new Fault.Status(HttpStatusCode.Forbidden)
            : null;
        await using var manager = await DownloadManager.LoadAsync(h.Engine);
        manager.MaxConcurrentDownloads = 1;
        var a = await manager.AddAsync(h.Request("a.bin"));
        var b = await manager.AddAsync(h.Request("b.bin"));
        manager.Start();

        await WaitForAsync(manager, a.Id, DownloadStatus.Failed);
        await WaitForAsync(manager, b.Id, DownloadStatus.Completed);
        Assert.Contains("403", manager.Find(a.Id)!.Error, StringComparison.Ordinal);

        h.Server.Faults = null;
        await manager.ResumeAsync(a.Id);
        await WaitForAsync(manager, a.Id, DownloadStatus.Completed);
        Assert.Null(manager.Find(a.Id)!.Error);
        Assert.Equal(content, await File.ReadAllBytesAsync(manager.Find(a.Id)!.FinalPath!));
    }

    [Fact]
    public async Task RaisingTheLimit_StartsMoreDownloadsStraightAway()
    {
        using var h = new EngineHarness(TestData.RandomBytes(1_000_000));
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(5);
        await using var manager = await DownloadManager.LoadAsync(h.Engine);
        manager.MaxConcurrentDownloads = 1;
        for (int i = 0; i < 3; i++)
            await manager.AddAsync(h.Request($"{i}.bin"));
        manager.Start();
        await Wait.UntilAsync(() => manager.Downloads.Any(d => d.Status == DownloadStatus.Downloading));
        Assert.Equal(2, manager.Downloads.Count(d => d.Status == DownloadStatus.Queued));

        manager.MaxConcurrentDownloads = 3;

        await Wait.UntilAsync(() => manager.Downloads.All(d => d.Status == DownloadStatus.Downloading));
        await manager.PauseAllAsync();
        Assert.All(manager.Downloads, d => Assert.Equal(DownloadStatus.Paused, d.Status));
    }

    [Fact]
    public async Task OverallSpeedLimit_IsSharedByAllRunningDownloads()
    {
        var content = TestData.RandomBytes(150_000);
        using var h = new EngineHarness(content);
        await using var manager = await DownloadManager.LoadAsync(h.Engine);
        manager.SpeedLimit = 200_000;
        await manager.AddAsync(h.Request("a.bin"));
        await manager.AddAsync(h.Request("b.bin"));

        var clock = Stopwatch.StartNew();
        manager.Start();
        await WaitForAllAsync(manager, DownloadStatus.Completed);

        // 300 KB in total at 200 KB/s takes at least 1.4 s.
        Assert.True(clock.Elapsed > TimeSpan.FromSeconds(1.2), $"Took only {clock.Elapsed}.");
    }

    [Fact]
    public async Task ADownloadsOwnSpeedLimit_IsKeptAcrossRestarts()
    {
        using var h = new EngineHarness(TestData.RandomBytes(10_000));
        Guid id;
        await using (var manager = await DownloadManager.LoadAsync(h.Engine))
        {
            id = (await manager.AddAsync(h.Request(), start: false)).Id;
            await manager.SetSpeedLimitAsync(id, 50_000);
            Assert.Equal(50_000, manager.Find(id)!.SpeedLimit);
        }

        await using var restarted = await DownloadManager.LoadAsync(h.CreateEngine());
        Assert.Equal(50_000, restarted.Find(id)!.SpeedLimit);
        Assert.Equal(DownloadStatus.Paused, restarted.Find(id)!.Status);
    }

    [Fact]
    public async Task AddingAFileTheServerRefuses_Throws_AndAddsNothing()
    {
        using var h = new EngineHarness(TestData.RandomBytes(10_000));
        h.Server.FailProbes(1, new Fault.Status(HttpStatusCode.NotFound));
        await using var manager = await DownloadManager.LoadAsync(h.Engine);
        var watcher = new QueueWatcher(manager);

        await Assert.ThrowsAsync<DownloadException>(() => manager.AddAsync(h.Request()));

        Assert.Empty(manager.Downloads);
        Assert.Empty(watcher.Added);
        Assert.Empty(await h.OpenStore().LoadAllAsync());
    }

    [Fact]
    public async Task ProgressIsReported_WhileDownloading()
    {
        using var h = new EngineHarness(TestData.RandomBytes(500_000));
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(2);
        await using var manager = await DownloadManager.LoadAsync(h.Engine);
        var watcher = new QueueWatcher(manager);
        var item = await manager.AddAsync(h.Request());
        manager.Start();
        // The event follows the status change.
        await Wait.UntilAsync(() => watcher.Changes is [.., { Status: DownloadStatus.Completed }]);

        var changes = watcher.Changes;
        var downloading = changes.Where(c => c.Status == DownloadStatus.Downloading).ToList();
        Assert.True(downloading.Count >= 3, $"Expected several progress updates, got {downloading.Count}.");
        Assert.Contains(downloading, c => c.BytesPerSecond > 0 && c.DownloadedBytes > 0);
        for (int i = 1; i < downloading.Count; i++)
            Assert.True(downloading[i].DownloadedBytes >= downloading[i - 1].DownloadedBytes);
        Assert.Equal(DownloadStatus.Completed, changes[^1].Status);
        Assert.Equal(0, changes[^1].BytesPerSecond);
    }

    private static Task WaitForAsync(DownloadManager manager, Guid id, DownloadStatus status) =>
        Wait.UntilAsync(() => manager.Find(id)?.Status == status);

    private static Task WaitForAllAsync(DownloadManager manager, DownloadStatus status) =>
        Wait.UntilAsync(() => manager.Downloads.All(d => d.Status == status));

    /// <summary>Records the manager's events.</summary>
    private sealed class QueueWatcher
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<Guid, DownloadStatus> _statuses = [];
        private readonly List<Guid> _added = [];
        private readonly List<Guid> _removed = [];
        private readonly List<Guid> _startOrder = [];
        private readonly List<DownloadItem> _changes = [];
        private int _peakDownloading;

        public QueueWatcher(DownloadManager manager)
        {
            manager.DownloadAdded += (_, item) =>
            {
                lock (_lock)
                    _added.Add(item.Id);
            };
            manager.DownloadRemoved += (_, id) =>
            {
                lock (_lock)
                    _removed.Add(id);
            };
            manager.DownloadChanged += (_, item) =>
            {
                lock (_lock)
                {
                    _changes.Add(item);
                    if (item.Status == DownloadStatus.Downloading && !_startOrder.Contains(item.Id))
                        _startOrder.Add(item.Id);
                    _statuses[item.Id] = item.Status;
                    _peakDownloading = Math.Max(_peakDownloading, _statuses.Values.Count(s => s == DownloadStatus.Downloading));
                }
            };
        }

        public int PeakDownloading
        {
            get
            {
                lock (_lock)
                    return _peakDownloading;
            }
        }

        public List<Guid> Added => Read(_added);

        public List<Guid> Removed => Read(_removed);

        public List<Guid> StartOrder => Read(_startOrder);

        public List<DownloadItem> Changes => Read(_changes);

        private List<T> Read<T>(List<T> list)
        {
            lock (_lock)
                return [.. list];
        }
    }
}
