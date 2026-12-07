using System.Text;
using FileDownloadr.Core.Http;

namespace FileDownloadr.Core.Files;

public static class FileNameResolver
{
    private const int MaxLength = 200;
    private const string Fallback = "download";

    // Windows rules are applied on every platform so files stay valid if moved between machines.
    private static readonly HashSet<char> InvalidChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly Dictionary<string, string> ExtensionsByContentType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/pdf"] = ".pdf",
        ["application/zip"] = ".zip",
        ["application/x-7z-compressed"] = ".7z",
        ["application/vnd.rar"] = ".rar",
        ["application/x-rar-compressed"] = ".rar",
        ["application/gzip"] = ".gz",
        ["application/x-msdownload"] = ".exe",
        ["application/x-msi"] = ".msi",
        ["application/json"] = ".json",
        ["text/plain"] = ".txt",
        ["text/html"] = ".html",
        ["text/csv"] = ".csv",
        ["image/jpeg"] = ".jpg",
        ["image/png"] = ".png",
        ["image/gif"] = ".gif",
        ["image/webp"] = ".webp",
        ["audio/mpeg"] = ".mp3",
        ["audio/mp4"] = ".m4a",
        ["audio/ogg"] = ".ogg",
        ["video/mp4"] = ".mp4",
        ["video/webm"] = ".webm",
        ["video/x-matroska"] = ".mkv",
    };

    /// <summary>Picks a safe file name: explicit override, then Content-Disposition, then the URL.</summary>
    public static string Resolve(ResourceInfo info, string? overrideName = null)
    {
        string name = FirstNonEmpty(
            Sanitize(overrideName),
            Sanitize(info.ContentDispositionFileName),
            Sanitize(FromUrl(info.FinalUrl))) ?? Fallback;

        if (Path.GetExtension(name).Length == 0
            && info.ContentType is not null
            && ExtensionsByContentType.TryGetValue(info.ContentType, out var extension))
        {
            name += extension;
        }

        return name;
    }

    /// <summary>
    /// The name to save a stream as: the one asked for, or else the link's last part (the folder above, when that is a
    /// generic name such as "index" or "master"), with <paramref name="extension"/> added unless the name already ends so.
    /// </summary>
    public static string ForStream(Uri url, string? overrideName, string extension)
    {
        ArgumentNullException.ThrowIfNull(url);
        string name = FirstNonEmpty(Sanitize(overrideName), Sanitize(StreamNameFromUrl(url))) ?? "stream";
        return name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? name : Sanitize(name + extension);
    }

    private static readonly string[] GenericStreamNames = ["index", "master", "playlist", "prog_index", "main", "manifest", "stream", "video", "dash", "mpd", "out", "playlist_dash", "stream_dash", "dash_manifest"];

    private static string? StreamNameFromUrl(Uri url)
    {
        var parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToList();
        for (int i = parts.Count - 1; i >= 0; i--)
        {
            string part = Path.GetFileNameWithoutExtension(parts[i]);
            if (part.Length > 0 && !GenericStreamNames.Contains(part, StringComparer.OrdinalIgnoreCase))
                return part;
        }

        return null;
    }

    /// <summary>Makes a name safe to use as a file name on Windows (and therefore elsewhere).</summary>
    public static string Sanitize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "";

        // Drop any directory portion, so names like "..\..\evil.exe" cannot escape the target folder.
        name = name.Trim().Trim('"').Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];

        var builder = new StringBuilder(name.Length);
        foreach (char c in name)
            builder.Append(c < 32 || InvalidChars.Contains(c) ? '_' : c);

        name = builder.ToString().Trim().TrimEnd('.', ' ');
        if (name.Length == 0)
            return "";

        if (ReservedNames.Contains(name.Split('.')[0]))
            name = "_" + name;

        if (name.Length > MaxLength)
        {
            string extension = Path.GetExtension(name);
            if (extension.Length > 20)
                extension = "";
            name = name[..(MaxLength - extension.Length)] + extension;
        }

        return name;
    }

    private static string? FromUrl(Uri url)
    {
        string last = url.Segments.LastOrDefault()?.TrimEnd('/') ?? "";
        return last.Length == 0 ? null : Uri.UnescapeDataString(last);
    }

    private static string? FirstNonEmpty(params string[] values) => values.FirstOrDefault(v => v.Length > 0);
}
