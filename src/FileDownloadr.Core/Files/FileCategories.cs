namespace FileDownloadr.Core.Files;

/// <summary>A rule for sorting downloads by type: files with these extensions are saved in this subfolder.</summary>
public sealed record FileCategory
{
    /// <summary>The subfolder of the download folder, such as "Video"; also the category's name.</summary>
    public required string Folder { get; init; }

    /// <summary>The file extensions, separated by spaces, such as "mp4 mkv webm".</summary>
    public required string Extensions { get; init; }
}

/// <summary>Sorting downloads into subfolders by file type.</summary>
public static class FileCategories
{
    public static IReadOnlyList<FileCategory> Defaults { get; } =
    [
        new() { Folder = "Compressed", Extensions = "zip rar 7z gz tgz bz2 tbz2 xz txz zst tar cab arj lz lzma" },
        new() { Folder = "Documents", Extensions = "pdf doc docx odt rtf txt md xls xlsx ods csv ppt pptx odp epub mobi" },
        new() { Folder = "Music", Extensions = "mp3 aac m4a flac wav ogg opus wma aif aiff mid midi" },
        new() { Folder = "Pictures", Extensions = "jpg jpeg png gif webp bmp tif tiff svg heic avif ico" },
        new() { Folder = "Programs", Extensions = "exe msi msix msixbundle appx appxbundle dmg pkg deb rpm appimage apk iso img" },
        new() { Folder = "Video", Extensions = "mp4 m4v mkv webm avi mov wmv flv mpg mpeg ts 3gp" },
    ];

    /// <summary>The first category whose extensions include the file's, or null if none do.</summary>
    public static FileCategory? Match(IEnumerable<FileCategory> categories, string fileName)
    {
        ArgumentNullException.ThrowIfNull(categories);
        string extension = Path.GetExtension(fileName).TrimStart('.');
        if (extension.Length == 0)
            return null;
        return categories.FirstOrDefault(c => ParseExtensions(c.Extensions).Contains(extension, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Reads extensions as a person might type them, such as ".ZIP, rar;7z", into "zip", "rar", "7z".</summary>
    public static IReadOnlyList<string> ParseExtensions(string? text) =>
    [
        .. (text ?? "").Split([' ', ',', ';', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(e => e.TrimStart('*').TrimStart('.').ToLowerInvariant())
            .Where(e => e.Length > 0)
            .Distinct(),
    ];

    /// <summary>The extensions tidied up for showing and saving: "zip rar 7z".</summary>
    public static string FormatExtensions(string? text) => string.Join(' ', ParseExtensions(text));

    /// <summary>
    /// Why a category's folder name can't be used, or null if it can. It must be a single folder name that is safe on
    /// Windows (and so elsewhere), so a download is always saved inside the download folder.
    /// </summary>
    public static string? CheckFolderName(string? folder)
    {
        folder = folder?.Trim();
        if (string.IsNullOrEmpty(folder))
            return "Enter a folder name for each category.";
        if (FileNameResolver.Sanitize(folder) != folder)
            return $"\"{folder}\" can't be used as a folder name.";
        return null;
    }
}
