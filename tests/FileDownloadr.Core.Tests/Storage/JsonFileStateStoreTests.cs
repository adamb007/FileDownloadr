using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Storage;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Storage;

public sealed class JsonFileStateStoreTests : IDisposable
{
    private readonly TestDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task SaveThenLoad_RoundTripsEveryField()
    {
        var store = new JsonFileStateStore(_dir.FullPath);
        var state = Sample(DateTimeOffset.UtcNow);

        await store.SaveAsync(state);
        var loaded = await new JsonFileStateStore(_dir.FullPath).LoadAsync(state.Id);

        Assert.NotNull(loaded);
        Assert.Equal(state.Id, loaded.Id);
        Assert.Equal(state.Url, loaded.Url);
        Assert.Equal(state.Headers, loaded.Headers);
        Assert.Equal(state.DestinationDirectory, loaded.DestinationDirectory);
        Assert.Equal(state.FileName, loaded.FileName);
        Assert.Equal(state.TempFilePath, loaded.TempFilePath);
        Assert.Equal(state.MaxConnections, loaded.MaxConnections);
        Assert.Equal(state.TotalLength, loaded.TotalLength);
        Assert.Equal(state.SupportsRanges, loaded.SupportsRanges);
        Assert.Equal(state.ETag, loaded.ETag);
        Assert.Equal(state.LastModified, loaded.LastModified);
        Assert.Equal(state.ContentType, loaded.ContentType);
        Assert.Equal(state.Status, loaded.Status);
        Assert.Equal(state.Error, loaded.Error);
        Assert.Equal(state.CreatedAt, loaded.CreatedAt);
        Assert.Equal(
            state.Segments.Select(s => (s.Start, s.End, s.Downloaded)),
            loaded.Segments.Select(s => (s.Start, s.End, s.Downloaded)));
        Assert.Equal(state.DownloadedBytes, loaded.DownloadedBytes);
    }

    [Fact]
    public async Task Save_OverwritesThePreviousVersion()
    {
        var store = new JsonFileStateStore(_dir.FullPath);
        var state = Sample(DateTimeOffset.UtcNow);
        await store.SaveAsync(state);

        state.Status = DownloadStatus.Failed;
        state.Segments[0].Downloaded = 100;
        await store.SaveAsync(state);

        var loaded = await store.LoadAsync(state.Id);
        Assert.Equal(DownloadStatus.Failed, loaded!.Status);
        Assert.Equal(100, loaded.Segments[0].Downloaded);
        Assert.Single(Directory.GetFiles(_dir.FullPath));
    }

    [Fact]
    public async Task Load_UnknownId_ReturnsNull()
    {
        var store = new JsonFileStateStore(_dir.FullPath);

        Assert.Null(await store.LoadAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Delete_RemovesTheDownload()
    {
        var store = new JsonFileStateStore(_dir.FullPath);
        var state = Sample(DateTimeOffset.UtcNow);
        await store.SaveAsync(state);

        await store.DeleteAsync(state.Id);

        Assert.Null(await store.LoadAsync(state.Id));
        Assert.Empty(await store.LoadAllAsync());
    }

    [Fact]
    public async Task LoadAll_ReturnsOldestFirstAndSkipsCorruptFiles()
    {
        var store = new JsonFileStateStore(_dir.FullPath);
        var now = DateTimeOffset.UtcNow;
        var newer = Sample(now);
        var older = Sample(now.AddMinutes(-5));
        await store.SaveAsync(newer);
        await store.SaveAsync(older);
        await File.WriteAllTextAsync(Path.Combine(_dir.FullPath, $"{Guid.NewGuid():N}.json"), "{ not json");

        var all = await store.LoadAllAsync();

        Assert.Equal([older.Id, newer.Id], all.Select(s => s.Id));
    }

    private DownloadState Sample(DateTimeOffset createdAt) => new()
    {
        Url = new Uri("https://example.com/files/a.zip?x=1"),
        Headers = new() { ["Cookie"] = "session=abc", ["Referer"] = "https://example.com/" },
        DestinationDirectory = _dir.Combine("downloads"),
        FileName = "a.zip",
        TempFilePath = _dir.Combine("temp", "a.part"),
        MaxConnections = 4,
        TotalLength = 3000,
        SupportsRanges = true,
        ETag = "\"abc123\"",
        LastModified = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero),
        ContentType = "application/zip",
        Status = DownloadStatus.Paused,
        Error = "Something went wrong",
        CreatedAt = createdAt,
        Segments =
        [
            new SegmentState { Start = 0, End = 999, Downloaded = 500 },
            new SegmentState { Start = 1000, End = 2999, Downloaded = 1200 },
        ],
    };
}
