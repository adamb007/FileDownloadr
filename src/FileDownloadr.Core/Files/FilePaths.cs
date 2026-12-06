namespace FileDownloadr.Core.Files;

public static class FilePaths
{
    /// <summary>Returns a path in <paramref name="directory"/> that doesn't exist yet, adding " (1)", " (2)"... if needed.</summary>
    public static string GetAvailablePath(string directory, string fileName)
    {
        string path = Path.Combine(directory, fileName);
        if (!Exists(path))
            return path;

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string extension = Path.GetExtension(fileName);
        for (int i = 1; ; i++)
        {
            string candidate = Path.Combine(directory, $"{stem} ({i}){extension}");
            if (!Exists(candidate))
                return candidate;
        }
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
}
