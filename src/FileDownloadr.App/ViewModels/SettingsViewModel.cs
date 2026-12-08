using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileDownloadr.App.Platform;
using FileDownloadr.App.Services;
using System.Collections.ObjectModel;
using FileDownloadr.Core.Browser;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Files;
using FileDownloadr.Core.Streams.Subtitles;

namespace FileDownloadr.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly IDialogs _dialogs;

    public SettingsViewModel(AppSettings settings, IDialogs dialogs, PlatformServices platform)
    {
        _dialogs = dialogs;
        DownloadFolder = settings.DownloadFolder;
        SortIntoFolders = settings.SortIntoFolders;
        IfFileExists = settings.IfFileExists;
        StreamOutput = settings.StreamOutput;
        Subtitles = settings.Subtitles;
        TakeOverBrowserDownloads = settings.TakeOverBrowserDownloads;
        ConfirmBrowserDownloads = settings.ConfirmBrowserDownloads;
        BrowserFileTypes = settings.BrowserFileTypes;
        BrowserMinimumSizeKb = settings.BrowserMinimumSizeKb;
        IgnoredSites = string.Join(Environment.NewLine, settings.IgnoredSites);
        BrowserBypassKey = BypassKeys.FirstOrDefault(k => k.Key == settings.BrowserBypassKey) ?? BypassKeys[0];
        Categories = [.. settings.Categories.Select(c => new CategoryEditor(this, c.Folder, c.Extensions))];
        Connections = settings.Connections;
        MaxConcurrentDownloads = settings.MaxConcurrentDownloads;
        CloseToTray = settings.CloseToTray;
        ShowNotifications = settings.ShowNotifications;
        CanShowNotifications = platform.Notifications.IsSupported;
        CanStartWithSystem = platform.StartWithSystem.IsSupported;
        StartedWithSystem = CanStartWithSystem && IsStartingWithSystem(platform.StartWithSystem);
        StartWithSystem = StartedWithSystem;
    }

    [ObservableProperty]
    public partial string DownloadFolder { get; set; }

    /// <summary>Save each download in a subfolder of the download folder chosen by its type.</summary>
    [ObservableProperty]
    public partial bool SortIntoFolders { get; set; }

    /// <summary>The subfolders and their file types, editable; blank rows are left out when saving.</summary>
    public ObservableCollection<CategoryEditor> Categories { get; }

    /// <summary>What to do when a new download's name is already taken; shown as three radio buttons.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RenameIfFileExists), nameof(ReplaceIfFileExists), nameof(AskIfFileExists))]
    public partial FileExistsPreference IfFileExists { get; set; }

    public bool RenameIfFileExists
    {
        get => IfFileExists == FileExistsPreference.Rename;
        set
        {
            if (value)
                IfFileExists = FileExistsPreference.Rename;
        }
    }

    public bool ReplaceIfFileExists
    {
        get => IfFileExists == FileExistsPreference.Replace;
        set
        {
            if (value)
                IfFileExists = FileExistsPreference.Replace;
        }
    }

    public bool AskIfFileExists
    {
        get => IfFileExists == FileExistsPreference.Ask;
        set
        {
            if (value)
                IfFileExists = FileExistsPreference.Ask;
        }
    }

    /// <summary>How streams are saved; shown as two radio buttons.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemuxStreams), nameof(KeepStreamFormat))]
    public partial StreamOutput StreamOutput { get; set; }

    /// <summary>Streams are saved as one MP4 (or WebM) file: the usual choice.</summary>
    public bool RemuxStreams
    {
        get => StreamOutput == StreamOutput.Remux;
        set
        {
            if (value)
                StreamOutput = StreamOutput.Remux;
        }
    }

    /// <summary>Streams are saved in their own format, their pieces joined as they were sent.</summary>
    public bool KeepStreamFormat
    {
        get => StreamOutput == StreamOutput.Original;
        set
        {
            if (value)
                StreamOutput = StreamOutput.Original;
        }
    }

    /// <summary>Whether and how a stream's subtitles are saved; shown as three radio buttons.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoSubtitles), nameof(SubtitlesAsSent), nameof(SubtitlesAsSrt))]
    public partial SubtitleOutput Subtitles { get; set; }

    /// <summary>Subtitles aren't saved: the default.</summary>
    public bool NoSubtitles
    {
        get => Subtitles == SubtitleOutput.None;
        set
        {
            if (value)
                Subtitles = SubtitleOutput.None;
        }
    }

    /// <summary>Subtitles are saved beside the video as they were sent (.vtt, .ttml).</summary>
    public bool SubtitlesAsSent
    {
        get => Subtitles == SubtitleOutput.AsSent;
        set
        {
            if (value)
                Subtitles = SubtitleOutput.AsSent;
        }
    }

    /// <summary>Subtitles are saved beside the video as SubRip (.srt).</summary>
    public bool SubtitlesAsSrt
    {
        get => Subtitles == SubtitleOutput.Srt;
        set
        {
            if (value)
                Subtitles = SubtitleOutput.Srt;
        }
    }

    /// <summary>Take over the browser's downloads by the rules below (the rest of the Browser tab).</summary>
    [ObservableProperty]
    public partial bool TakeOverBrowserDownloads { get; set; }

    /// <summary>Show the Add Download dialog for downloads from the browser; otherwise they start at once.</summary>
    [ObservableProperty]
    public partial bool ConfirmBrowserDownloads { get; set; }

    [ObservableProperty]
    public partial string BrowserFileTypes { get; set; }

    [ObservableProperty]
    public partial long BrowserMinimumSizeKb { get; set; }

    /// <summary>One site a line.</summary>
    [ObservableProperty]
    public partial string IgnoredSites { get; set; }

    [ObservableProperty]
    public partial BypassKeyChoice BrowserBypassKey { get; set; }

    /// <summary>The keys that can leave a download to the browser, Alt (as Internet Download Manager has it) first.</summary>
    public static IReadOnlyList<BypassKeyChoice> BypassKeys { get; } =
    [
        new("Alt", BrowserKeys.Alt),
        new("Ctrl", BrowserKeys.Ctrl),
        new("Shift", BrowserKeys.Shift),
        new("No key", BrowserKeys.None),
    ];

    public static long MaxBrowserMinimumSizeKb => AppSettings.MaxBrowserMinimumSizeKb;

    /// <summary>Why the settings can't be saved yet, such as a folder name that can't be used.</summary>
    [ObservableProperty]
    public partial string? Error { get; private set; }

    [ObservableProperty]
    public partial int Connections { get; set; }

    [ObservableProperty]
    public partial int MaxConcurrentDownloads { get; set; }

    [ObservableProperty]
    public partial bool CloseToTray { get; set; }

    [ObservableProperty]
    public partial bool ShowNotifications { get; set; }

    [ObservableProperty]
    public partial bool StartWithSystem { get; set; }

    /// <summary>Whether the app started with the system when the dialog opened.</summary>
    public bool StartedWithSystem { get; }

    public bool CanShowNotifications { get; }

    public bool CanStartWithSystem { get; }

    public static int MaxConnections => DownloadRequest.MaxAllowedConnections;

    public static int MaxSimultaneous => SettingsLimits.MaxConcurrentDownloads;

    public AppSettings ToSettings(AppSettings current) => (current with
    {
        DownloadFolder = DownloadFolder.Trim(),
        SortIntoFolders = SortIntoFolders,
        IfFileExists = IfFileExists,
        StreamOutput = StreamOutput,
        Subtitles = Subtitles,
        TakeOverBrowserDownloads = TakeOverBrowserDownloads,
        ConfirmBrowserDownloads = ConfirmBrowserDownloads,
        BrowserFileTypes = BrowserFileTypes,
        BrowserMinimumSizeKb = BrowserMinimumSizeKb,
        IgnoredSites = [.. SiteLines()],
        BrowserBypassKey = BrowserBypassKey.Key,
        Categories = [.. Categories.Where(c => !c.IsBlank).Select(c => new FileCategory { Folder = c.Folder.Trim(), Extensions = c.Extensions })],
        Connections = Connections,
        MaxConcurrentDownloads = MaxConcurrentDownloads,
        CloseToTray = CloseToTray,
        ShowNotifications = ShowNotifications,
    }).Normalised();

    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (await _dialogs.PickFolderAsync("Default download folder", DownloadFolder) is { } folder)
            DownloadFolder = folder;
    }

    /// <summary>Checks the settings before they're saved; false, with <see cref="Error"/> saying why, if they can't be.</summary>
    public bool Validate()
    {
        if (string.IsNullOrWhiteSpace(DownloadFolder))
        {
            Error = "Choose a folder to save downloads to.";
            return false;
        }

        foreach (var category in Categories.Where(c => !c.IsBlank))
        {
            if (FileCategories.CheckFolderName(category.Folder) is { } problem)
            {
                Error = problem;
                return false;
            }

            if (FileCategories.ParseExtensions(category.Extensions).Count == 0)
            {
                Error = $"Enter the file types that go in {category.Folder.Trim()}, such as \"zip rar\".";
                return false;
            }
        }

        if (TakeOverBrowserDownloads && FileCategories.ParseExtensions(BrowserFileTypes).Count == 0)
        {
            Error = "Enter the file types to take from the browser, such as \"zip exe\".";
            return false;
        }

        if (SiteLines().FirstOrDefault(line => BrowserRules.SiteName(line) is null) is { } notASite)
        {
            Error = $"\"{notASite}\" isn't a site. Enter one a line, such as example.com.";
            return false;
        }

        Error = null;
        return true;
    }

    /// <summary>The ignored sites as typed, one a line, blank lines left out.</summary>
    private IEnumerable<string> SiteLines() =>
        (IgnoredSites ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    [RelayCommand]
    private void AddCategory() => Categories.Add(new CategoryEditor(this, "", ""));

    [RelayCommand]
    private void RestoreDefaultCategories()
    {
        Categories.Clear();
        foreach (var category in FileCategories.Defaults)
            Categories.Add(new CategoryEditor(this, category.Folder, category.Extensions));
        Error = null;
    }

    internal void Remove(CategoryEditor category) => Categories.Remove(category);

    private static bool IsStartingWithSystem(IStartWithSystem startWithSystem)
    {
        try
        {
            return startWithSystem.IsEnabled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }
}

/// <summary>A row of the category list in Settings: a subfolder and the file types that go in it.</summary>
public sealed partial class CategoryEditor(SettingsViewModel owner, string folder, string extensions) : ObservableObject
{
    [ObservableProperty]
    public partial string Folder { get; set; } = folder;

    [ObservableProperty]
    public partial string Extensions { get; set; } = extensions;

    /// <summary>Neither box has anything in it, as when added and not filled in; left out when saving.</summary>
    public bool IsBlank => string.IsNullOrWhiteSpace(Folder) && string.IsNullOrWhiteSpace(Extensions);

    [RelayCommand]
    private void Remove() => owner.Remove(this);
}

/// <summary>A key that can be chosen to leave a download to the browser.</summary>
public sealed record BypassKeyChoice(string Label, BrowserKeys Key);
