using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Downloads;

public class DownloadEngineTests
{
    [Theory]
    [InlineData(1, 100_000)]
    [InlineData(4, 1_000_003)]
    [InlineData(8, 1_048_576)]
    [InlineData(32, 3_000_017)]
    public async Task MultiConnectionDownload_IsByteIdentical(int connections, int length)
    {
        var content = TestData.RandomBytes(length);
        using var h = new EngineHarness(content);

        var state = await h.CreateAsync(connections: connections);
        Assert.True(state.SupportsRanges);
        Assert.Equal(length, state.TotalLength);
        Assert.Equal(Math.Min(connections, length / h.Options.MinSegmentSize), state.Segments.Count);

        var result = await h.Engine.RunAsync(state);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Null(result.Error);
        Assert.Equal(length, result.BytesDownloaded);
        Assert.Equal(Path.Combine(h.DownloadDirectory, "file.bin"), result.FinalPath);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));

        // Every planned segment was fetched with its own range request.
        Assert.All(h.Server.DownloadRequests, r => Assert.True(r.HasIfRange));
        Assert.True(h.Server.DownloadRequests.Select(r => r.RangeFrom).Distinct().Count() >= state.Segments.Count - 1);

        // Nothing was downloaded twice (bar part of one buffer per split segment).
        Assert.InRange(h.Server.BytesServed, length, length + (long)state.Segments.Count * h.Options.BufferSize);

        // The temporary file is gone and the finished download is no longer stored.
        Assert.False(File.Exists(state.TempFilePath));
        Assert.Null(await h.OpenStore().LoadAsync(state.Id));
        Assert.Single(h.DownloadedFiles());
    }

    [Fact]
    public async Task IdleConnectionsTakeOverPartOfASlowSegment()
    {
        var content = TestData.RandomBytes(1024 * 1024);
        using var h = new EngineHarness(content);
        // The connection for the first segment is very slow; the others are fast.
        h.Server.Faults = r => !r.IsProbe && r.RangeFrom == 0 ? new Fault.Slow(TimeSpan.FromMilliseconds(20)) : null;

        var state = await h.CreateAsync(connections: 4);
        long firstSegmentEnd = state.Segments[0].End;
        var result = await h.Engine.RunAsync(state);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
        Assert.True(state.Segments.Count > 4, $"Expected the slow segment to be split, got {state.Segments.Count} segments.");
        Assert.Contains(h.Server.DownloadRequests, r => r.RangeFrom > 0 && r.RangeFrom <= firstSegmentEnd);
    }

    [Fact]
    public async Task ServerWithoutRangeSupport_FallsBackToOneConnection()
    {
        var content = TestData.RandomBytes(300_000);
        using var h = new EngineHarness(content);
        h.Server.SupportsRanges = false;

        var state = await h.CreateAsync(connections: 8);
        Assert.False(state.SupportsRanges);
        Assert.Equal(300_000, state.TotalLength);
        Assert.Single(state.Segments);

        var result = await h.Engine.RunAsync(state);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
        var download = Assert.Single(h.Server.DownloadRequests);
        Assert.Null(download.RangeFrom);
        Assert.Equal(300_000, h.Server.BytesServed);
    }

    [Fact]
    public async Task UnknownLength_DownloadsUntilTheServerClosesTheStream()
    {
        var content = TestData.RandomBytes(250_001);
        using var h = new EngineHarness(content);
        h.Server.SupportsRanges = false;
        h.Server.SendContentLength = false;

        var state = await h.CreateAsync();
        Assert.Null(state.TotalLength);

        var result = await h.Engine.RunAsync(state);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
        Assert.Equal(250_001, state.TotalLength);
    }

    [Fact]
    public async Task EmptyFile_IsSavedAsAnEmptyFile()
    {
        using var h = new EngineHarness([]);

        var state = await h.CreateAsync();
        Assert.Equal(0, state.TotalLength);

        var result = await h.Engine.RunAsync(state);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.True(File.Exists(result.FinalPath));
        Assert.Equal(0, new FileInfo(result.FinalPath!).Length);
    }

    [Fact]
    public async Task ContentDispositionName_IsUsed_AndClashesGetNumberedNames()
    {
        var first = TestData.RandomBytes(100_000, seed: 1);
        var second = TestData.RandomBytes(100_000, seed: 2);
        using var h = new EngineHarness(first);
        h.Server.ContentDisposition = "attachment; filename=\"report.pdf\"";

        var result1 = await h.Engine.RunAsync(await h.CreateAsync("get?id=42"));
        h.Server.Replace(second, "\"v2\"");
        var result2 = await h.Engine.RunAsync(await h.CreateAsync("get?id=42"));

        Assert.Equal(Path.Combine(h.DownloadDirectory, "report.pdf"), result1.FinalPath);
        Assert.Equal(Path.Combine(h.DownloadDirectory, "report (1).pdf"), result2.FinalPath);
        Assert.Equal(first, await File.ReadAllBytesAsync(result1.FinalPath!)); // Never overwritten.
        Assert.Equal(second, await File.ReadAllBytesAsync(result2.FinalPath!));
    }

    [Fact]
    public async Task ExistingFileInTheDestination_IsNeverOverwritten()
    {
        var content = TestData.RandomBytes(50_000);
        using var h = new EngineHarness(content);
        Directory.CreateDirectory(h.DownloadDirectory);
        string existing = Path.Combine(h.DownloadDirectory, "file.bin");
        await File.WriteAllTextAsync(existing, "keep me");

        var result = await h.Engine.RunAsync(await h.CreateAsync());

        Assert.Equal(Path.Combine(h.DownloadDirectory, "file (1).bin"), result.FinalPath);
        Assert.Equal("keep me", await File.ReadAllTextAsync(existing));
    }

    [Theory]
    [InlineData("attachment; filename*=UTF-8''r%C3%A9sum%C3%A9.pdf", "résumé.pdf")]
    [InlineData("attachment; filename=\"..\\..\\evil.exe\"", "evil.exe")]
    [InlineData("attachment; filename=\"../../evil.exe\"", "evil.exe")]
    [InlineData("attachment; filename=\"CON.txt\"", "_CON.txt")]
    public async Task ContentDispositionName_IsDecodedAndSanitised(string header, string expectedName)
    {
        using var h = new EngineHarness(TestData.RandomBytes(10_000));
        h.Server.ContentDisposition = header;

        var result = await h.Engine.RunAsync(await h.CreateAsync());

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(Path.Combine(h.DownloadDirectory, expectedName), result.FinalPath);
    }

    [Fact]
    public async Task ExplicitFileName_Wins()
    {
        using var h = new EngineHarness(TestData.RandomBytes(10_000));
        h.Server.ContentDisposition = "attachment; filename=\"server.zip\"";

        var result = await h.Engine.RunAsync(await h.CreateAsync(fileName: "mine.zip"));

        Assert.Equal(Path.Combine(h.DownloadDirectory, "mine.zip"), result.FinalPath);
    }

    [Fact]
    public async Task CallerHeaders_AreSentWithEveryRequest_AndCompressionIsNeverRequested()
    {
        using var h = new EngineHarness(TestData.RandomBytes(200_000));
        var headers = new Dictionary<string, string>
        {
            ["Cookie"] = "session=abc",
            ["Referer"] = "https://example.com/page",
            ["Accept-Encoding"] = "gzip, br",
        };

        var state = await h.CreateAsync(connections: 4, headers: headers);
        await h.Engine.RunAsync(state);

        Assert.True(h.Server.Requests.Count > 2);
        Assert.All(h.Server.Requests, r =>
        {
            Assert.Equal("session=abc", r.Headers["Cookie"]);
            Assert.Equal("https://example.com/page", r.Headers["Referer"]);
            Assert.Equal("identity", r.Headers["Accept-Encoding"]);
        });
    }

    [Fact]
    public async Task Progress_IsReported_EndingWithTheFullSize()
    {
        var content = TestData.RandomBytes(500_000);
        using var h = new EngineHarness(content);
        h.Server.ReadDelay = TimeSpan.FromMilliseconds(2);
        var log = new ProgressLog();

        var state = await h.CreateAsync();
        await h.Engine.RunAsync(state, log);

        var reports = log.Reports;
        Assert.True(reports.Count >= 2, $"Expected periodic reports, got {reports.Count}.");
        Assert.All(reports, r => Assert.Equal(state.Id, r.DownloadId));
        Assert.Equal(500_000, reports[^1].DownloadedBytes);
        Assert.Equal(500_000, reports[^1].TotalBytes);
        for (int i = 1; i < reports.Count; i++)
            Assert.True(reports[i].DownloadedBytes >= reports[i - 1].DownloadedBytes);
    }

    [Fact]
    public async Task RunningACompletedDownloadAgain_DoesNothing()
    {
        using var h = new EngineHarness(TestData.RandomBytes(10_000));
        var state = await h.CreateAsync();
        var first = await h.Engine.RunAsync(state);
        int requests = h.Server.Requests.Count;

        var second = await h.Engine.RunAsync(state);

        Assert.Equal(DownloadStatus.Completed, second.Status);
        Assert.Equal(first.FinalPath, second.FinalPath);
        Assert.Equal(requests, h.Server.Requests.Count);
        Assert.Single(h.DownloadedFiles());
    }

    [Theory]
    [InlineData("ftp://example.com/file.bin")]
    [InlineData("file:///C:/file.bin")]
    public async Task NonHttpUrls_AreRejected(string url)
    {
        using var h = new EngineHarness([]);

        await Assert.ThrowsAsync<ArgumentException>(() => h.Engine.CreateAsync(new DownloadRequest
        {
            Url = new Uri(url),
            DestinationDirectory = h.DownloadDirectory,
        }));
    }
}
