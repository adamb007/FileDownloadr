using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Downloads;

/// <summary>What happens when a download's file name is already taken in its folder.</summary>
public class FileExistsTests
{
    [Fact]
    public async Task ReplacingTheFileAlreadyThere_HappensOnceTheDownloadHasFinished()
    {
        var content = TestData.RandomBytes(300_000);
        using var h = new EngineHarness(content);
        string existing = WriteExisting(h, "file.bin");
        var asked = new List<string>();

        var state = await h.Engine.CreateAsync(h.Request() with { WhenFileExists = Answer(FileExistsAction.Replace, asked) });
        Assert.Equal([existing], asked);
        Assert.Equal("keep me?", await File.ReadAllTextAsync(existing)); // Untouched while downloading.

        var result = await h.Engine.RunAsync(state);

        Assert.Equal(existing, result.FinalPath);
        Assert.Equal(content, await File.ReadAllBytesAsync(existing));
        Assert.Single(h.DownloadedFiles());
    }

    [Fact]
    public async Task KeepingTheFileAlreadyThere_GivesTheDownloadANewName()
    {
        var content = TestData.RandomBytes(50_000);
        using var h = new EngineHarness(content);
        string existing = WriteExisting(h, "file.bin");

        var result = await h.Engine.RunAsync(
            await h.Engine.CreateAsync(h.Request() with { WhenFileExists = Answer(FileExistsAction.Rename) }));

        Assert.Equal(Path.Combine(h.DownloadDirectory, "file (1).bin"), result.FinalPath);
        Assert.Equal("keep me?", await File.ReadAllTextAsync(existing));
    }

    [Fact]
    public async Task NobodyIsAsked_WhenTheNameIsFree()
    {
        using var h = new EngineHarness(TestData.RandomBytes(10_000));
        var asked = new List<string>();
        WriteExisting(h, "other.bin");

        var state = await h.Engine.CreateAsync(h.Request() with { WhenFileExists = Answer(FileExistsAction.Replace, asked) });

        Assert.Empty(asked);
        Assert.False(state.ReplaceExisting);
    }

    [Fact]
    public async Task TheServersName_IsWhatsChecked()
    {
        using var h = new EngineHarness(TestData.RandomBytes(10_000));
        h.Server.ContentDisposition = "attachment; filename=\"report.pdf\"";
        string existing = WriteExisting(h, "report.pdf");
        var asked = new List<string>();

        await h.Engine.CreateAsync(h.Request("get?id=1") with { WhenFileExists = Answer(FileExistsAction.Rename, asked) });

        Assert.Equal([existing], asked);
    }

    [Fact]
    public async Task Cancelling_AddsNothing()
    {
        using var h = new EngineHarness(TestData.RandomBytes(10_000));
        WriteExisting(h, "file.bin");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Engine.CreateAsync(h.Request() with
        {
            WhenFileExists = (_, _) => throw new OperationCanceledException(),
        }));

        Assert.Empty(await h.OpenStore().LoadAllAsync());
    }

    [Fact]
    public async Task TheChoice_IsRememberedWhenTheDownloadIsPausedAndResumed()
    {
        var content = TestData.RandomBytes(2_000_000);
        using var h = new EngineHarness(content);
        string existing = WriteExisting(h, "file.bin");
        var state = await h.Engine.CreateAsync(h.Request() with { WhenFileExists = Answer(FileExistsAction.Replace) });

        var saved = await h.RunAndPauseAsync(state, afterBytes: 200_000);
        Assert.True(saved.ReplaceExisting);
        var result = await h.CreateEngine().RunAsync(saved);

        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(existing, result.FinalPath);
        Assert.Equal(content, await File.ReadAllBytesAsync(existing));
    }

    [Fact]
    public async Task AFileThatCantBeReplaced_IsKept_AndTheDownloadGetsANewName()
    {
        var content = TestData.RandomBytes(50_000);
        using var h = new EngineHarness(content);
        string existing = WriteExisting(h, "file.bin");
        var state = await h.Engine.CreateAsync(h.Request() with { WhenFileExists = Answer(FileExistsAction.Replace) });
        File.SetAttributes(existing, FileAttributes.ReadOnly);
        try
        {
            var result = await h.Engine.RunAsync(state);

            Assert.Equal(DownloadStatus.Completed, result.Status);
            if (OperatingSystem.IsWindows()) // Elsewhere a read-only file can still be replaced by moving over it.
            {
                Assert.Equal(Path.Combine(h.DownloadDirectory, "file (1).bin"), result.FinalPath);
                Assert.Equal("keep me?", await File.ReadAllTextAsync(existing));
            }

            Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
        }
        finally
        {
            File.SetAttributes(existing, FileAttributes.Normal);
        }
    }

    private static string WriteExisting(EngineHarness h, string name)
    {
        Directory.CreateDirectory(h.DownloadDirectory);
        string path = Path.Combine(h.DownloadDirectory, name);
        File.WriteAllText(path, "keep me?");
        return path;
    }

    private static Func<string, CancellationToken, Task<FileExistsAction>> Answer(FileExistsAction answer, List<string>? asked = null) =>
        (path, _) =>
        {
            asked?.Add(path);
            return Task.FromResult(answer);
        };
}
