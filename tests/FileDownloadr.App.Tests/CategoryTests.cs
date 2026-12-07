using FileDownloadr.App.Services;
using FileDownloadr.App.Tests.Infrastructure;
using FileDownloadr.App.ViewModels;
using FileDownloadr.Core.Files;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.App.Tests;

/// <summary>Sorting downloads into subfolders by file type.</summary>
public class CategoryTests
{
    [Fact]
    public async Task ADownloadToTheDownloadFolder_GoesInTheSubfolderForItsType_AsTheServerNamesIt()
    {
        var content = TestData.RandomBytes(30_000);
        using var h = Sorting(content);
        h.Server.ContentDisposition = "attachment; filename=\"setup-4.2.msi\"";
        var vm = await h.LoadViewModelAsync();
        h.AnswerAddDialog("get?id=7");

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        string expected = Path.Combine(h.Engine.DownloadDirectory, "Programs", "setup-4.2.msi");
        Assert.Equal(expected, vm.CompletedDownloads[0].Item.FinalPath);
        Assert.Equal(content, await File.ReadAllBytesAsync(expected, TestContext.Current.CancellationToken));
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task OtherFileTypes_StayInTheDownloadFolder()
    {
        using var h = Sorting(TestData.RandomBytes(5_000));
        var vm = await h.LoadViewModelAsync();
        h.AnswerAddDialog("data.bin");

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        Assert.Equal(Path.Combine(h.Engine.DownloadDirectory, "data.bin"), vm.CompletedDownloads[0].Item.FinalPath);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task ADownloadSavedSomewhereElse_IsntSorted()
    {
        using var h = Sorting(TestData.RandomBytes(5_000));
        string elsewhere = Path.Combine(Path.GetDirectoryName(h.Engine.DownloadDirectory)!, "elsewhere");
        h.Dialogs.FolderAnswer = elsewhere;
        h.Dialogs.OnAddDownload = async add =>
        {
            add.Url = EngineHarness.BaseUrl + "photos.zip";
            await add.BrowseCommand.ExecuteAsync(null);
            Assert.Equal("", add.FolderHint);
            await add.AddCommand.ExecuteAsync(null);
        };
        var vm = await h.LoadViewModelAsync();

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        Assert.Equal(Path.Combine(elsewhere, "photos.zip"), vm.CompletedDownloads[0].Item.FinalPath);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task WithSortingSwitchedOff_EverythingGoesInTheDownloadFolder()
    {
        using var h = new AppHarness(TestData.RandomBytes(5_000)); // Off, as the harness saves it.
        var vm = await h.LoadViewModelAsync();
        h.AnswerAddDialog("photos.zip");

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        Assert.Equal(Path.Combine(h.Engine.DownloadDirectory, "photos.zip"), vm.CompletedDownloads[0].Item.FinalPath);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task TheAddDialog_SaysWhichSubfolderTheFileLooksLikelyToGoIn()
    {
        using var h = Sorting([]);
        AddDownloadViewModel? add = null;
        h.Dialogs.OnAddDownload = dialog =>
        {
            add = dialog;
            return Task.CompletedTask;
        };
        var vm = await h.LoadViewModelAsync();
        await vm.AddCommand.ExecuteAsync(null);
        Assert.NotNull(add);

        Assert.Equal("Sorted into a subfolder by type, if it has one", add.FolderHint); // No link yet.
        var changes = new List<string?>();
        add.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        add.Url = "https://example.com/files/Big%20Archive.ZIP";
        Assert.Contains(nameof(AddDownloadViewModel.FolderHint), changes);
        Assert.Equal("Goes in the Compressed subfolder (sorted by type)", add.FolderHint);

        add.FileName = "notes.txt"; // A name typed in wins over the link.
        Assert.Equal("Goes in the Documents subfolder (sorted by type)", add.FolderHint);

        add.FileName = "";
        add.Url = "https://example.com/download?id=3";
        Assert.Equal("Sorted into a subfolder by type, if it has one", add.FolderHint);

        add.Folder = h.Engine.DownloadDirectory + Path.DirectorySeparatorChar; // The same folder, typed differently.
        Assert.NotEqual("", add.FolderHint);
        add.Folder = Path.GetTempPath();
        Assert.Equal("", add.FolderHint);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task Categories_CanBeEditedInSettings()
    {
        using var h = Sorting([]);
        h.Dialogs.OnSettings = settings =>
        {
            Assert.True(settings.SortIntoFolders);
            Assert.Equal(FileCategories.Defaults.Select(c => c.Folder), settings.Categories.Select(c => c.Folder));

            settings.Categories.Single(c => c.Folder == "Pictures").RemoveCommand.Execute(null);
            settings.Categories.Single(c => c.Folder == "Video").Folder = "Films ";
            settings.AddCategoryCommand.Execute(null);
            settings.Categories[^1].Folder = "Disc images";
            settings.Categories[^1].Extensions = ".ISO, img";
            settings.AddCategoryCommand.Execute(null); // Left blank.
            return settings.Validate();
        };
        var vm = await h.LoadViewModelAsync();

        await vm.SettingsCommand.ExecuteAsync(null);

        var saved = new SettingsStore(h.SettingsPath).Load();
        Assert.Equal(["Compressed", "Documents", "Music", "Programs", "Films", "Disc images"], saved.Categories.Select(c => c.Folder));
        Assert.Equal("iso img", saved.Categories[^1].Extensions);
        Assert.Equal("Programs", FileCategories.Match(saved.Categories, "os.iso")?.Folder); // The first match wins.
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task UnusableCategories_ArentSaved_AndSayWhy()
    {
        using var h = Sorting([]);
        string? error = null;
        h.Dialogs.OnSettings = settings =>
        {
            settings.Categories[0].Folder = @"..\Elsewhere";
            Assert.False(settings.Validate());
            error = settings.Error;

            settings.Categories[0].Folder = "Archives";
            settings.Categories[0].Extensions = " , ";
            Assert.False(settings.Validate());
            Assert.Equal("Enter the file types that go in Archives, such as \"zip rar\".", settings.Error);

            settings.Categories[0].Extensions = "zip";
            settings.Categories[1].Folder = "";
            Assert.False(settings.Validate());
            Assert.Equal("Enter a folder name for each category.", settings.Error);

            settings.RestoreDefaultCategoriesCommand.Execute(null);
            Assert.Null(settings.Error);
            settings.SortIntoFolders = false;
            return settings.Validate();
        };
        var vm = await h.LoadViewModelAsync();

        await vm.SettingsCommand.ExecuteAsync(null);

        Assert.Equal("\"..\\Elsewhere\" can't be used as a folder name.", error);
        var saved = new SettingsStore(h.SettingsPath).Load();
        Assert.False(saved.SortIntoFolders);
        Assert.Equal(FileCategories.Defaults, saved.Categories);
        await vm.ShutdownAsync();
    }

    [Fact]
    public void AHandEditedSettingsFile_LosesOnlyTheCategoriesItCantUse()
    {
        using var folder = new TestDirectory();
        string path = folder.Combine("settings.json");
        File.WriteAllText(path, """
            {
              "categories": [
                { "folder": "Archives", "extensions": "ZIP, .rar" },
                { "folder": "../../Windows", "extensions": "exe" },
                { "folder": null, "extensions": "mp3" },
                { "folder": "Notes", "extensions": null },
                null
              ]
            }
            """);

        var settings = new SettingsStore(path).Load();

        Assert.True(settings.SortIntoFolders);
        Assert.Equal([new FileCategory { Folder = "Archives", Extensions = "zip rar" }], settings.Categories);
        Assert.Equal(FileCategories.Defaults, new SettingsStore(folder.Combine("missing.json")).Load().Categories);
    }

    private static AppHarness Sorting(byte[] content)
    {
        var h = new AppHarness(content);
        new SettingsStore(h.SettingsPath).Save(new AppSettings { DownloadFolder = h.Engine.DownloadDirectory });
        return h;
    }
}
