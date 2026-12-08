using FileDownloadr.Core.Files;

namespace FileDownloadr.Core.Browser;

/// <summary>Keys held when a download was started in the browser.</summary>
[Flags]
public enum BrowserKeys
{
    None = 0,
    Alt = 1,
    Ctrl = 2,
    Shift = 4,
}

/// <summary>
/// Which of the browser's downloads the app takes over (as Internet Download Manager does): only files of the listed
/// types and at least the minimum size, not from ignored sites, and not while the bypass key is held. A link or video
/// the user asked FileDownloadr for (<see cref="BrowserDownloadSource.Link"/>, <see cref="BrowserDownloadSource.Media"/>)
/// is always taken. YouTube never is.
/// </summary>
public sealed record BrowserRules
{
    /// <summary>The usual file types: archives, programs and disc images, audio and video, documents people download.</summary>
    public const string DefaultFileTypes =
        "7z apk avi bin bz2 cab deb dmg epub exe flac gz img iso m4a m4v mkv mov mp3 mp4 mpeg mpg msi msix msixbundle " +
        "ogg opus pdf pkg rar rpm tar tgz wav webm wma wmv xz zip zst";

    /// <summary>
    /// Sites FileDownloadr never downloads from, whatever the settings: the stores' rules, and YouTube's scrambled
    /// video links are too close to getting round a protection measure (CLAUDE.md, rule 1).
    /// </summary>
    public static IReadOnlyList<string> NeverHandled { get; } =
        ["youtube.com", "youtu.be", "youtube-nocookie.com", "youtubekids.com", "googlevideo.com", "ytimg.com"];

    /// <summary>Take over the browser's downloads at all.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>File types (extensions) to take over, as in <see cref="FileCategories.ParseExtensions"/>.</summary>
    public string FileTypes { get; init; } = DefaultFileTypes;

    /// <summary>In bytes; smaller files are left to the browser. Files of unknown size are taken.</summary>
    public long MinimumSize { get; init; }

    /// <summary>Sites (such as <c>example.com</c>, which includes its subdomains) whose downloads are left to the browser.</summary>
    public IReadOnlyList<string> IgnoredSites { get; init; } = [];

    /// <summary>Held while starting a download, it's left to the browser. None: there's no such key.</summary>
    public BrowserKeys BypassKey { get; init; } = BrowserKeys.Alt;

    /// <summary>Null if the app should take the download, otherwise why it's left to the browser.</summary>
    public string? Check(BrowserDownload download)
    {
        if (IsNeverHandled(download.Url) || (download.Page is { } page && IsNeverHandled(page)))
            return "FileDownloadr doesn't download from YouTube.";

        if (download.Source != BrowserDownloadSource.Download)
            return null;

        if (!Enabled)
            return "Taking over the browser's downloads is switched off in FileDownloadr.";
        if (BypassKey != BrowserKeys.None && (download.Keys & BypassKey) == BypassKey)
            return "The key for leaving downloads to the browser was held.";
        if (IgnoredSite(download) is { } site)
            return $"Downloads from {site} are left to the browser.";

        string name = download.FileName ?? Uri.UnescapeDataString(download.Url.Segments[^1]);
        string extension = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        if (extension.Length == 0 || !FileCategories.ParseExtensions(FileTypes).Contains(extension))
            return "FileDownloadr isn't set to take this type of file.";

        if (download.Size is { } size && size < MinimumSize)
            return "The file is smaller than FileDownloadr is set to take.";
        return null;
    }

    /// <summary>The ignored site the download comes from (its own address, its page or its referrer), if any.</summary>
    private string? IgnoredSite(BrowserDownload download)
    {
        Uri? referrer = download.Headers.TryGetValue("Referer", out string? text) && Uri.TryCreate(text, UriKind.Absolute, out var parsed)
            ? parsed
            : null;
        foreach (string site in IgnoredSites.Select(SiteName).OfType<string>())
        {
            if (IsOn(download.Url, site) || (download.Page is { } page && IsOn(page, site)) || (referrer is not null && IsOn(referrer, site)))
                return site;
        }

        return null;
    }

    /// <summary>The site an entry names: a host such as <c>example.com</c>, from <c>*.example.com</c> or a whole link too.</summary>
    public static string? SiteName(string? entry)
    {
        entry = entry?.Trim();
        if (string.IsNullOrEmpty(entry))
            return null;
        if (entry.Contains("://", StringComparison.Ordinal))
            return Uri.TryCreate(entry, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.IdnHost.ToLowerInvariant() : null;

        string host = entry.Split('/', 2)[0].Split(':')[0].TrimStart('*').Trim('.');
        try
        {
            host = new System.Globalization.IdnMapping().GetAscii(host).ToLowerInvariant(); // As the addresses compared.
        }
        catch (ArgumentException)
        {
            return null;
        }

        return Uri.CheckHostName(host) == UriHostNameType.Unknown ? null : host;
    }

    private static bool IsNeverHandled(Uri uri) => NeverHandled.Any(site => IsOn(uri, site));

    /// <summary>The address is on the site or one of its subdomains.</summary>
    private static bool IsOn(Uri uri, string site)
    {
        string host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        return host == site || host.EndsWith("." + site, StringComparison.Ordinal);
    }
}
