using System.Text.Json;
using System.Text.Json.Serialization;
using FileDownloadr.Core.Browser;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Files;
using FileDownloadr.Core.Streams.Subtitles;
using FileDownloadr.Core.Queue;
using FileDownloadr.Core.Storage;

namespace FileDownloadr.App.Services;

/// <summary>The user's preferences.</summary>
public sealed record AppSettings
{
    public string DownloadFolder { get; init; } = AppFolders.DefaultDownloads;

    /// <summary>Save each download in a subfolder of the download folder chosen by its type (<see cref="Categories"/>).</summary>
    public bool SortIntoFolders { get; init; } = true;

    /// <summary>The subfolders and the file types that go in them; the first match wins. Other files stay in the download folder.</summary>
    public IReadOnlyList<FileCategory> Categories { get; init; } = FileCategories.Defaults;

    /// <summary>What to do when a new download's name is already taken in its folder.</summary>
    public FileExistsPreference IfFileExists { get; init; } = FileExistsPreference.Rename;

    /// <summary>How streams are saved: remuxed into one MP4 (or WebM) file, or in their own format as they were sent.</summary>
    public StreamOutput StreamOutput { get; init; } = StreamOutput.Remux;

    /// <summary>Whether a stream's subtitles are saved beside it, and how: not at all (the default), as sent, or as SubRip.</summary>
    public SubtitleOutput Subtitles { get; init; } = SubtitleOutput.None;

    /// <summary>Take over the browser's downloads (with the FileDownloadr extension) by the rules below.</summary>
    public bool TakeOverBrowserDownloads { get; init; } = true;

    /// <summary>Show the Add Download dialog for a download from the browser, as Internet Download Manager does; otherwise it starts at once.</summary>
    public bool ConfirmBrowserDownloads { get; init; } = true;

    /// <summary>The file types taken over from the browser, such as "zip exe iso".</summary>
    public string BrowserFileTypes { get; init; } = BrowserRules.DefaultFileTypes;

    /// <summary>Smaller files (in KB) are left to the browser; 0 takes them whatever their size.</summary>
    public long BrowserMinimumSizeKb { get; init; }

    /// <summary>Sites whose downloads are left to the browser, such as "example.com".</summary>
    public IReadOnlyList<string> IgnoredSites { get; init; } = [];

    /// <summary>Held while starting a download in the browser, it's left to the browser.</summary>
    public BrowserKeys BrowserBypassKey { get; init; } = BrowserKeys.Alt;

    /// <summary>Connections for each new download.</summary>
    public int Connections { get; init; } = DownloadRequest.DefaultConnections;

    public int MaxConcurrentDownloads { get; init; } = DownloadManager.DefaultMaxConcurrentDownloads;

    /// <summary>Overall speed limit in bytes per second; 0 means unlimited.</summary>
    public long SpeedLimit { get; init; }

    /// <summary>Closing the window hides it; the app keeps running in the notification area.</summary>
    public bool CloseToTray { get; init; } = true;

    /// <summary>Tell the user when a download finishes or fails while the app isn't in front.</summary>
    public bool ShowNotifications { get; init; } = true;

    /// <summary>The user has been told, once, that closing the window leaves the app running.</summary>
    public bool TrayHintShown { get; init; }

    /// <summary>How each tab's list is sorted, such as "size descending"; null for the usual order.</summary>
    public string? CurrentSort { get; init; }

    public string? CompletedSort { get; init; }

    /// <summary>Each tab's column widths, such as "size=170;speed=120".</summary>
    public string? CurrentColumnWidths { get; init; }

    public string? CompletedColumnWidths { get; init; }

    /// <summary>Corrects values a hand-edited or older settings file may have got wrong.</summary>
    public AppSettings Normalised() => this with
    {
        DownloadFolder = string.IsNullOrWhiteSpace(DownloadFolder) ? AppFolders.DefaultDownloads : DownloadFolder,
        Connections = Math.Clamp(Connections, 1, DownloadRequest.MaxAllowedConnections),
        MaxConcurrentDownloads = Math.Clamp(MaxConcurrentDownloads, 1, SettingsLimits.MaxConcurrentDownloads),
        SpeedLimit = Math.Max(0, SpeedLimit),
        IfFileExists = Enum.IsDefined(IfFileExists) ? IfFileExists : FileExistsPreference.Rename,
        StreamOutput = Enum.IsDefined(StreamOutput) ? StreamOutput : StreamOutput.Remux,
        Subtitles = Enum.IsDefined(Subtitles) ? Subtitles : SubtitleOutput.None,
        BrowserFileTypes = BrowserFileTypes is null ? BrowserRules.DefaultFileTypes : FileCategories.FormatExtensions(BrowserFileTypes),
        BrowserMinimumSizeKb = Math.Clamp(BrowserMinimumSizeKb, 0, MaxBrowserMinimumSizeKb),
        IgnoredSites = IgnoredSites is null ? [] : [.. IgnoredSites.Select(BrowserRules.SiteName).OfType<string>().Distinct()],
        BrowserBypassKey = BrowserBypassKey is BrowserKeys.None or BrowserKeys.Alt or BrowserKeys.Ctrl or BrowserKeys.Shift
            ? BrowserBypassKey
            : BrowserKeys.Alt,
        Categories = Categories is null
            ? FileCategories.Defaults
            : [.. Categories.Where(c => c is not null && FileCategories.CheckFolderName(c.Folder) is null
                && FileCategories.ParseExtensions(c.Extensions).Count > 0)
                .Select(c => new FileCategory { Folder = c.Folder.Trim(), Extensions = FileCategories.FormatExtensions(c.Extensions) })],
    };

    /// <summary>The largest minimum size for browser downloads, in KB (1 TB): more is surely a typing mistake.</summary>
    public const long MaxBrowserMinimumSizeKb = 1L << 30;

    /// <summary>The rules for taking over the browser's downloads.</summary>
    public BrowserRules ToBrowserRules() => new()
    {
        Enabled = TakeOverBrowserDownloads,
        FileTypes = BrowserFileTypes,
        MinimumSize = BrowserMinimumSizeKb * 1024,
        IgnoredSites = IgnoredSites,
        BypassKey = BrowserBypassKey,
    };

    /// <summary>For a new download saved in <paramref name="folder"/>: picks the subfolder for its type, if sorting is on.</summary>
    public Func<string, string?>? SubfolderChooser(string folder) =>
        SortIntoFolders && PathsMatch(folder, DownloadFolder)
            ? fileName => FileCategories.Match(Categories, fileName)?.Folder
            : null;

    /// <summary>Whether two folder paths are the same folder, as typed by a person (case, trailing separators).</summary>
    public static bool PathsMatch(string a, string b)
    {
        static string Tidy(string path)
        {
            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return path.Trim();
            }
        }

        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(Tidy(a), Tidy(b), comparison);
    }
}

/// <summary>What to do when a new download's name is already taken in its folder.</summary>
public enum FileExistsPreference
{
    /// <summary>Keep the file that's there; save the download as "report (1).pdf".</summary>
    Rename,

    /// <summary>Replace the file that's there once the download has finished.</summary>
    Replace,

    /// <summary>Ask when adding the download.</summary>
    Ask,
}

public static class SettingsLimits
{
    public const int MaxConcurrentDownloads = 10;
}

/// <summary>Reads and writes <see cref="AppSettings"/> as a JSON file.</summary>
public sealed class SettingsStore(string path)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static SettingsStore Default { get; } = new(Path.Combine(AppFolders.Root, "settings.json"));

    /// <summary>Loads the settings, or the defaults if there's no usable file.</summary>
    public AppSettings Load()
    {
        try
        {
            if (File.Exists(path))
            {
                using var stream = File.OpenRead(path);
                if (JsonSerializer.Deserialize<AppSettings>(stream, JsonOptions) is { } settings)
                    return settings.Normalised();
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Fall back to the defaults rather than failing to start.
        }

        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }
}
