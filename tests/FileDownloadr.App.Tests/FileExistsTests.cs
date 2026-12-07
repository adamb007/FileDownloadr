using FileDownloadr.App.Services;
using FileDownloadr.App.Tests.Infrastructure;
using FileDownloadr.App.ViewModels;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.App.Tests;

/// <summary>Adding a download whose name is already taken in its folder, as the user prefers.</summary>
public class FileExistsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Usually_TheFileThereIsKept_AndTheDownloadGetsANumber()
    {
        var content = TestData.RandomBytes(20_000);
        using var h = WithExistingFile(content, null, out string existing);
        var vm = await h.LoadViewModelAsync();
        h.AnswerAddDialog("a.bin");

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        Assert.Equal(Path.Combine(h.Engine.DownloadDirectory, "a (1).bin"), vm.CompletedDownloads[0].Item.FinalPath);
        Assert.Equal("already here", await File.ReadAllTextAsync(existing, Ct));
        Assert.Empty(h.Dialogs.Questions);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task SetToReplace_TheFileIsReplacedWithoutAsking()
    {
        var content = TestData.RandomBytes(20_000);
        using var h = WithExistingFile(content, FileExistsPreference.Replace, out string existing);
        var vm = await h.LoadViewModelAsync();
        h.AnswerAddDialog("a.bin");

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        Assert.Equal(existing, vm.CompletedDownloads[0].Item.FinalPath);
        Assert.Equal(content, await File.ReadAllBytesAsync(existing, Ct));
        Assert.Empty(h.Dialogs.Questions);
        await vm.ShutdownAsync();
    }

    [Theory]
    [InlineData("Replace", "a.bin")]
    [InlineData("Keep both", "a (1).bin")]
    public async Task SetToAsk_TheUserChooses(string answer, string savedAs)
    {
        var content = TestData.RandomBytes(20_000);
        using var h = WithExistingFile(content, FileExistsPreference.Ask, out _);
        h.Dialogs.ChooseAnswer = answer;
        var vm = await h.LoadViewModelAsync();
        h.AnswerAddDialog("a.bin");

        await vm.AddCommand.ExecuteAsync(null);
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);

        var (message, answers) = Assert.Single(h.Dialogs.Questions);
        Assert.Equal(
            $"“a.bin” is already in {h.Engine.DownloadDirectory}.\n\n" +
            "Replace it with this download, or keep both and save this one as “a (1).bin”?",
            message);
        Assert.Equal(["Replace", "Keep both"], answers);
        string path = Path.Combine(h.Engine.DownloadDirectory, savedAs);
        Assert.Equal(path, vm.CompletedDownloads[0].Item.FinalPath);
        Assert.Equal(content, await File.ReadAllBytesAsync(path, Ct));
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task SetToAsk_CancellingLeavesTheDialogOpen_ToPickAnotherName()
    {
        var content = TestData.RandomBytes(20_000);
        using var h = WithExistingFile(content, FileExistsPreference.Ask, out string existing);
        AddDownloadViewModel? add = null;
        bool closed = false;
        h.Dialogs.OnAddDownload = async dialog =>
        {
            add = dialog;
            dialog.CloseRequested += (_, _) => closed = true;
            dialog.Url = EngineHarness.BaseUrl + "a.bin";
            await dialog.AddCommand.ExecuteAsync(null);
        };
        var vm = await h.LoadViewModelAsync();

        await vm.AddCommand.ExecuteAsync(null); // The question is cancelled (no answer set).

        Assert.NotNull(add);
        Assert.False(closed);
        Assert.Equal("Not added, so the file already there is kept. Change the file name to add it alongside.", add.Error);
        Assert.Empty(vm.CurrentDownloads);
        Assert.Equal("already here", await File.ReadAllTextAsync(existing, Ct));

        add.FileName = "b.bin";
        await add.AddCommand.ExecuteAsync(null);
        Assert.True(closed);
        Assert.Null(add.Error);
        Assert.Single(h.Dialogs.Questions); // The new name was free.
        await h.Ui.UntilAsync(() => vm.CompletedDownloads.Count == 1);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task TheChoice_IsSavedInSettings_ByName()
    {
        using var h = new AppHarness([]);
        h.Dialogs.OnSettings = settings =>
        {
            Assert.True(settings.RenameIfFileExists);
            settings.AskIfFileExists = true;
            Assert.False(settings.RenameIfFileExists);
            settings.ReplaceIfFileExists = false; // Unticking a radio button on its own changes nothing.
            Assert.Equal(FileExistsPreference.Ask, settings.IfFileExists);
            return settings.Validate();
        };
        var vm = await h.LoadViewModelAsync();

        await vm.SettingsCommand.ExecuteAsync(null);

        Assert.Equal(FileExistsPreference.Ask, new SettingsStore(h.SettingsPath).Load().IfFileExists);
        Assert.Contains("\"ifFileExists\": \"ask\"", await File.ReadAllTextAsync(h.SettingsPath, Ct));
        await vm.ShutdownAsync();
    }

    [Theory]
    [InlineData("\"replace\"", FileExistsPreference.Replace)]
    [InlineData("1", FileExistsPreference.Replace)]
    [InlineData("7", FileExistsPreference.Rename)]
    public void AHandEditedChoice_IsReadOrIgnored(string value, FileExistsPreference expected)
    {
        using var folder = new TestDirectory();
        string path = folder.Combine("settings.json");
        File.WriteAllText(path, $$"""{ "ifFileExists": {{value}} }""");
        Assert.Equal(expected, new SettingsStore(path).Load().IfFileExists);
    }

    private static AppHarness WithExistingFile(byte[] content, FileExistsPreference? preference, out string existing)
    {
        var h = new AppHarness(content);
        if (preference is { } choice)
        {
            var store = new SettingsStore(h.SettingsPath);
            store.Save(store.Load() with { IfFileExists = choice });
        }

        Directory.CreateDirectory(h.Engine.DownloadDirectory);
        existing = Path.Combine(h.Engine.DownloadDirectory, "a.bin");
        File.WriteAllText(existing, "already here");
        return h;
    }
}
