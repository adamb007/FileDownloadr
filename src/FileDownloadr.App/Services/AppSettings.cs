using System.Text.Json;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Queue;
using FileDownloadr.Core.Storage;

namespace FileDownloadr.App.Services;

/// <summary>The user's preferences.</summary>
public sealed record AppSettings
{
    public string DownloadFolder { get; init; } = AppFolders.DefaultDownloads;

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
    };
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
