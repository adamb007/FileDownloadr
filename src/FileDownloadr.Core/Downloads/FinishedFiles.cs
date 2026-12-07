using FileDownloadr.Core.Files;

namespace FileDownloadr.Core.Downloads;

/// <summary>Moves a finished download from its temporary file to where it is saved.</summary>
internal static class FinishedFiles
{
    /// <summary>
    /// Moves <see cref="DownloadState.TempFilePath"/> into the destination folder: over a file with the same name if
    /// the user chose to replace it (and it can be), otherwise under a name nothing else has, such as "report (1).pdf".
    /// Returns where it went.
    /// </summary>
    public static string MoveIntoPlace(DownloadState state)
    {
        Directory.CreateDirectory(state.DestinationDirectory);
        if (state.ReplaceExisting)
        {
            string path = Path.Combine(state.DestinationDirectory, state.FileName);
            try
            {
                if (!Directory.Exists(path))
                {
                    File.Move(state.TempFilePath, path, overwrite: true);
                    return path;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use or read-only: keep it, and save the download under a new name instead.
            }
        }

        for (int attempt = 0; ; attempt++)
        {
            string target = FilePaths.GetAvailablePath(state.DestinationDirectory, state.FileName);
            try
            {
                File.Move(state.TempFilePath, target, overwrite: false);
                return target;
            }
            catch (IOException) when (attempt < 5 && File.Exists(target))
            {
                // Another file took this name in the meantime; pick the next one.
            }
        }
    }
}
