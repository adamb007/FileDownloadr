using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Files;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Files;

public class FileCategoriesTests
{
    [Theory]
    [InlineData("ubuntu-24.04.iso", "Programs")]
    [InlineData("setup.EXE", "Programs")]
    [InlineData("backup.tar.gz", "Compressed")]
    [InlineData("talk.mp4", "Video")]
    [InlineData("song.flac", "Music")]
    [InlineData("report.pdf", "Documents")]
    [InlineData("photo.JPEG", "Pictures")]
    public void TheUsualFileTypes_HaveACategory(string fileName, string folder) =>
        Assert.Equal(folder, FileCategories.Match(FileCategories.Defaults, fileName)?.Folder);

    [Theory]
    [InlineData("data.bin")]
    [InlineData("README")]
    [InlineData("archive.")]
    public void OtherFiles_HaveNone(string fileName) => Assert.Null(FileCategories.Match(FileCategories.Defaults, fileName));

    [Fact]
    public void TheFirstMatchingCategoryWins()
    {
        FileCategory[] categories =
        [
            new() { Folder = "Disc images", Extensions = "iso img" },
            .. FileCategories.Defaults,
        ];
        Assert.Equal("Disc images", FileCategories.Match(categories, "os.iso")?.Folder);
    }

    [Fact]
    public void Extensions_AreReadAsTyped()
    {
        Assert.Equal(["zip", "rar", "7z", "tar"], FileCategories.ParseExtensions(" .ZIP, rar;7z\t*.tar zip "));
        Assert.Equal("mp4 mkv", FileCategories.FormatExtensions(".mp4,.MKV"));
        Assert.Empty(FileCategories.ParseExtensions(null));
        Assert.Equal("Notes", FileCategories.Match([new() { Folder = "Notes", Extensions = ".TXT, md" }], "a.md")?.Folder);
    }

    [Theory]
    [InlineData("Video", null)]
    [InlineData("  Disc images ", null)]
    [InlineData("", "Enter a folder name for each category.")]
    [InlineData("Video/Films", "\"Video/Films\" can't be used as a folder name.")]
    [InlineData(@"..\Elsewhere", "\"..\\Elsewhere\" can't be used as a folder name.")]
    [InlineData("..", "\"..\" can't be used as a folder name.")]
    [InlineData("C:", "\"C:\" can't be used as a folder name.")]
    [InlineData("CON", "\"CON\" can't be used as a folder name.")]
    [InlineData("Video.", "\"Video.\" can't be used as a folder name.")]
    [InlineData("What?", "\"What?\" can't be used as a folder name.")]
    public void FolderNames_MustBeASingleSafeFolder(string folder, string? problem) =>
        Assert.Equal(problem, FileCategories.CheckFolderName(folder));

    [Fact]
    public async Task TheEngine_SavesInTheSubfolderChosenForTheServersFileName()
    {
        var content = TestData.RandomBytes(20_000);
        using var h = new EngineHarness(content);
        h.Server.ContentDisposition = "attachment; filename=\"setup-4.2.msi\""; // The link says nothing about the type.
        string? askedAbout = null;
        var request = h.Request("get?id=7") with
        {
            ChooseSubfolder = name =>
            {
                askedAbout = name;
                return FileCategories.Match(FileCategories.Defaults, name)?.Folder;
            },
        };

        var state = await h.Engine.CreateAsync(request);
        var result = await h.Engine.RunAsync(state);

        Assert.Equal("setup-4.2.msi", askedAbout);
        Assert.Equal(Path.Combine(h.DownloadDirectory, "Programs"), state.DestinationDirectory);
        Assert.Equal(Path.Combine(h.DownloadDirectory, "Programs", "setup-4.2.msi"), result.FinalPath);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.FinalPath!));
    }

    [Fact]
    public async Task TheEngine_SavesInTheFolderItselfWhenNoSubfolderIsChosen()
    {
        using var h = new EngineHarness(TestData.RandomBytes(5_000));
        var state = await h.Engine.CreateAsync(h.Request() with { ChooseSubfolder = _ => null });
        Assert.Equal(Path.GetFullPath(h.DownloadDirectory), state.DestinationDirectory);
    }

    [Theory]
    [InlineData("..")]
    [InlineData(@"..\..\Windows")]
    [InlineData("../elsewhere")]
    [InlineData("sub/dir")]
    public async Task TheEngine_NeverSavesOutsideTheFolder_WhateverTheRuleSays(string subfolder)
    {
        using var h = new EngineHarness(TestData.RandomBytes(5_000));
        await Assert.ThrowsAsync<ArgumentException>(() => h.Engine.CreateAsync(h.Request() with { ChooseSubfolder = _ => subfolder }));
        Assert.Empty(await h.OpenStore().LoadAllAsync()); // Nothing was added.
        Assert.False(Directory.Exists(h.DownloadDirectory));
    }
}
