using FileDownloadr.Core.Files;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Files;

public sealed class FilePathsTests : IDisposable
{
    private readonly TestDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void UnusedName_IsReturnedAsIs()
    {
        Assert.Equal(_dir.Combine("file.zip"), FilePaths.GetAvailablePath(_dir.FullPath, "file.zip"));
    }

    [Fact]
    public void ExistingFile_GetsANumberedName()
    {
        File.WriteAllText(_dir.Combine("file.zip"), "x");

        Assert.Equal(_dir.Combine("file (1).zip"), FilePaths.GetAvailablePath(_dir.FullPath, "file.zip"));
    }

    [Fact]
    public void NumberedNamesAlreadyTaken_AreSkipped()
    {
        File.WriteAllText(_dir.Combine("file.zip"), "x");
        File.WriteAllText(_dir.Combine("file (1).zip"), "x");
        File.WriteAllText(_dir.Combine("file (2).zip"), "x");

        Assert.Equal(_dir.Combine("file (3).zip"), FilePaths.GetAvailablePath(_dir.FullPath, "file.zip"));
    }

    [Fact]
    public void FolderWithTheSameName_CountsAsTaken()
    {
        Directory.CreateDirectory(_dir.Combine("file.zip"));

        Assert.Equal(_dir.Combine("file (1).zip"), FilePaths.GetAvailablePath(_dir.FullPath, "file.zip"));
    }

    [Fact]
    public void NameWithoutExtension_GetsANumberedName()
    {
        File.WriteAllText(_dir.Combine("README"), "x");

        Assert.Equal(_dir.Combine("README (1)"), FilePaths.GetAvailablePath(_dir.FullPath, "README"));
    }
}
