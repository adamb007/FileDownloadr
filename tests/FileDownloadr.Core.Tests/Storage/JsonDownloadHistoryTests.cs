using FileDownloadr.Core.Storage;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Storage;

public sealed class JsonDownloadHistoryTests : IDisposable
{
    private readonly TestDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private string HistoryPath => _dir.Combine("data", "history.json");

    [Fact]
    public async Task WithNoFile_TheHistoryIsEmpty()
    {
        Assert.Empty(await new JsonDownloadHistory(HistoryPath).LoadAsync());
    }

    [Fact]
    public async Task AddedDownloads_AreKept_OldestFirst()
    {
        var start = new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);
        var history = new JsonDownloadHistory(HistoryPath);
        var later = Sample("b.zip", start.AddMinutes(5));
        var earlier = Sample("a.zip", start);

        await history.AddAsync(later);
        await history.AddAsync(earlier);
        var loaded = await new JsonDownloadHistory(HistoryPath).LoadAsync();

        Assert.Equal([earlier, later], loaded);
    }

    [Fact]
    public async Task AddingTheSameDownloadAgain_ReplacesIt()
    {
        var history = new JsonDownloadHistory(HistoryPath);
        var first = Sample("a.zip", DateTimeOffset.UtcNow);

        await history.AddAsync(first);
        await history.AddAsync(first with { Size = 99 });

        Assert.Equal(99, Assert.Single(await new JsonDownloadHistory(HistoryPath).LoadAsync()).Size);
    }

    [Fact]
    public async Task RemovedDownloads_AreForgotten()
    {
        var history = new JsonDownloadHistory(HistoryPath);
        var a = Sample("a.zip", DateTimeOffset.UtcNow);
        var b = Sample("b.zip", DateTimeOffset.UtcNow.AddSeconds(1));
        var c = Sample("c.zip", DateTimeOffset.UtcNow.AddSeconds(2));
        foreach (var download in new[] { a, b, c })
            await history.AddAsync(download);

        await history.RemoveAsync([a.Id, c.Id]);

        Assert.Equal([b], await new JsonDownloadHistory(HistoryPath).LoadAsync());
    }

    [Fact]
    public async Task ADamagedFile_IsKeptAside_AndTheHistoryStartsAgain()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath)!);
        await File.WriteAllTextAsync(HistoryPath, "[{ not json");
        var history = new JsonDownloadHistory(HistoryPath);

        Assert.Empty(await history.LoadAsync());
        Assert.Equal("[{ not json", await File.ReadAllTextAsync(HistoryPath + ".damaged"));

        var download = Sample("a.zip", DateTimeOffset.UtcNow);
        await history.AddAsync(download);
        Assert.Equal([download], await new JsonDownloadHistory(HistoryPath).LoadAsync());
    }

    private static CompletedDownload Sample(string name, DateTimeOffset completedAt) => new()
    {
        Id = Guid.NewGuid(),
        Url = new Uri("https://example.com/files/" + name),
        FileName = name,
        DestinationDirectory = Path.Combine(Path.GetTempPath(), "downloads"),
        FinalPath = Path.Combine(Path.GetTempPath(), "downloads", name),
        Size = 1234,
        CreatedAt = completedAt.AddMinutes(-1),
        CompletedAt = completedAt,
    };
}
