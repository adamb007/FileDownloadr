namespace FileDownloadr.Core.Storage;

/// <summary>
/// Where FileDownloadr keeps its own data (per user, not roaming). The app and the command-line tool share it,
/// so a download started in one shows up in the other.
/// </summary>
public static class AppFolders
{
    public static string Root { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileDownloadr");

    /// <summary>Saved progress of unfinished downloads.</summary>
    public static string State => Path.Combine(Root, "State");

    /// <summary>Finished downloads shown in the app's Completed list.</summary>
    public static string History => Path.Combine(Root, "history.json");

    /// <summary>Partial (<c>.part</c>) files.</summary>
    public static string Temp => Path.Combine(Root, "Temp");

    /// <summary>The user's Downloads folder, the default place to save files.</summary>
    public static string DefaultDownloads =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
}
