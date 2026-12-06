namespace FileDownloadr.Core.Storage;

/// <summary>
/// Where FileDownloadr keeps its own data (per user, not roaming). The app and the command-line tool share it,
/// so a download started in one shows up in the other.
/// </summary>
public static class AppFolders
{
    public static string Root { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileDownloadr");

    /// <summary>Unfinished downloads and the finished ones listed in the app.</summary>
    public static string Database => Path.Combine(Root, "downloads.db");

    /// <summary>Partial (<c>.part</c>) files.</summary>
    public static string Temp => Path.Combine(Root, "Temp");

    /// <summary>The user's Downloads folder, the default place to save files.</summary>
    public static string DefaultDownloads =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>The download database, bringing in the JSON files of earlier versions the first time.</summary>
    public static DownloadDatabase OpenDatabase() =>
        new(Database, new LegacyFiles(Path.Combine(Root, "State"), Path.Combine(Root, "history.json")));
}
